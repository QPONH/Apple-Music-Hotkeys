using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay.Views;

public sealed partial class LyricsWindow : Window
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly LyricsService _service;
    private readonly OverlaySettings _settings;
    private readonly OverlaySettingsService _settingsService = new();
    // Line changes must feel immediate: a 350 ms poll on top of SMTC's one-second timeline
    // granularity made the lyrics visibly late. The timeline is now read at ~8 Hz (the position is
    // interpolated in SmtcMediaSessionService) and the tick runs at render priority so a busy UI
    // thread cannot delay it.
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(120) };
    // Topmost is only a one-shot z-order flag: another topmost window that appears later (or the
    // player itself) ends up above the overlay. Re-asserting it while visible keeps it on top.
    private readonly DispatcherTimer _topmostTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _boundsSaveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private IReadOnlyList<LyricLine> _lines = Array.Empty<LyricLine>();

    /// <summary>Source that produced the lyrics on screen, so "wrong lyrics" can drop exactly that one.</summary>
    private string? CurrentSource { get; set; }
    public string? SourceFor(PlaybackSnapshot playback) =>
        _titleKey == playback.Title.Trim() && _artistKey == playback.Artist.Trim() ? CurrentSource : null;
    internal event Action<string>? SourceChanged;
    private CancellationTokenSource? _supplement;
    private TimeSpan _knownDuration;
    private string _album = "";
    private string _trackKey = string.Empty;
    private string _titleKey = string.Empty;
    private string _artistKey = string.Empty;
    private DateTime _trackSeenUtc = DateTime.MinValue;
    private (string, string, string, string, TimeSpan?, TimeSpan?) _renderSignature;
    private LyricsLookupStatus? _lookupStatus;
    private bool _lookupRunning;
    private PlaybackSnapshot? _lastPlayback;
    private DateTime _lastPlaybackUtc = DateTime.MinValue;
    private int _generation;
    private IntPtr _hwnd;
    private bool _menuOpen;
    private bool _updating;
    private bool _forceRefresh;
    private CancellationTokenSource? _lookupCancellation;
    // The artist changed after lyrics were already shown: re-check in the background.
    private bool _correctionPending;
    // Watermark used to keep the displayed line from stepping backwards for one tick.
    private int _lastLineIndex = -1;
    private TimeSpan _lastLinePosition;
    // "无法连接歌词服务器" retries itself; the manual button only makes it immediate.
    // Cap individual attempts and limit when retries can start.
    private const int MaxAutomaticRetries = 3;
    // A lookup can legitimately take longer than the lyric search alone: for a localized title the
    // storefront probe (up to 4 s) runs first and the translated title is then searched again. With
    // 4.5 s that second search was cut off and the track showed "no lyrics" while it was found a
    // moment later, so the attempt budget now covers the probe plus the retry.
    private static readonly TimeSpan LookupAttemptTimeout = TimeSpan.FromMilliseconds(12000);
    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(20);
    private int _retryAttempt;
    private DateTime _nextRetryUtc = DateTime.MaxValue;
    private DateTime _retryDeadlineUtc = DateTime.MaxValue;

    public LyricsWindow(LyricsService service, OverlaySettings settings, Action? openSettings = null, Action? exitApplication = null)
    {
        _service = service; _settings = settings;
        Width = Math.Max(180, _settings.LyricsWindowWidth); Height = Math.Max(70, _settings.LyricsWindowHeight);
        MinWidth = 180; MinHeight = 70; Topmost = true; ShowInTaskbar = false; AllowsTransparency = true;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResize; Background = Brushes.Transparent; ShowActivated = false;
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(8), GlassFrameThickness = new Thickness(0) });
        // Restore the saved position only when it would still be visible. A saved position from a
        // different monitor layout used to put the overlay completely off-screen.
        bool restoreBounds = _settings.LyricsWindowLeft.HasValue && _settings.LyricsWindowTop.HasValue
            && IsOnScreen(_settings.LyricsWindowLeft.Value, _settings.LyricsWindowTop.Value, Width, Height);
        WindowStartupLocation = restoreBounds ? WindowStartupLocation.Manual : WindowStartupLocation.CenterScreen;
        if (restoreBounds)
        {
            Left = _settings.LyricsWindowLeft!.Value;
            Top = _settings.LyricsWindowTop!.Value;
        }
        SourceInitialized += (_, _) => OnSourceInitialized();
        PreviewMouseLeftButtonDown += DragAnywhere;
        Loaded += async (_, _) => { _timer.Start(); _topmostTimer.Start(); ApplyClickThrough(); EnsureTopmost(); await UpdateAsync(); };
        _boundsSaveTimer.Tick += (_, _) =>
        {
            _boundsSaveTimer.Stop();
            SaveBoundsCore();
        };
        // Flush the pending bounds while the window is still loaded: after Closed the layout is
        // gone and the position of the last drag would be lost.
        Closing += (_, _) => SaveBoundsCore();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _topmostTimer.Stop();
            _boundsSaveTimer.Stop();
            _supplement?.Cancel();
            _lifetimeCancellation.Cancel();
            CancelCurrentLookup();
        };
        IsVisibleChanged += (_, _) => EnsureTopmost();
        Activated += (_, _) => EnsureTopmost();
        Deactivated += (_, _) => EnsureTopmost();
        SizeChanged += (_, _) => SaveBounds();
        LocationChanged += (_, _) => SaveBounds();
        _timer.Tick += async (_, _) => await UpdateAsync();
        _topmostTimer.Tick += (_, _) => EnsureTopmost(forceRaise: true);
        // The overlay's own context menu is a popup window; raising the overlay while it is open
        // would draw over it, so the topmost keeper pauses for the menu's lifetime.
        ContextMenuOpening += (_, _) => _menuOpen = true;
        // The lyrics overlay is often the only visible window (the settings window can be
        // hidden at startup), so give it its own entry point in case the tray icon is missing.
        BuildContextMenu(openSettings, exitApplication);
        Render("正在读取同步歌词……", "");
    }

    private void BuildContextMenu(Action? openSettings, Action? exitApplication)
    {
        var menu = new ContextMenu();
        if (openSettings is not null)
            menu.Items.Add(new MenuItem { Header = "打开设置", Command = new RelayCommand(openSettings) });
        menu.Items.Add(new MenuItem { Header = "重新查找歌词", Command = new RelayCommand(ForceReload) });
        if (exitApplication is not null)
            menu.Items.Add(new MenuItem { Header = "退出 MusicFloat", Command = new RelayCommand(exitApplication) });
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; EnsureTopmost(); };
        ContextMenu = menu;
    }

    private sealed class RelayCommand : ICommand
    {
        private readonly Action _action;
        public RelayCommand(Action action) => _action = action;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _action();
    }

    private async Task UpdateAsync()
    {
        // A slow SMTC call can outlive the 120 ms timer; never run two updates at once.
        if (_updating) return;
        _updating = true;
        try
        {
            var playback = await _service.GetCurrentPlaybackAsync(_lifetimeCancellation.Token);
            var interval = TimeSpan.FromMilliseconds(playback == null ? 600 : playback.IsPlaying ? 120 : 360);
            if (_timer.Interval != interval) _timer.Interval = interval;
            if (playback is null)
            {
                // SMTC drops the Apple Music session for a moment during track changes and RPC
                // hiccups. Wiping the lyric immediately made a playing song look unrecognized.
                if (_lastPlayback is not null && DateTime.UtcNow - _lastPlaybackUtc < TimeSpan.FromSeconds(6))
                {
                    TimeSpan age = DateTime.UtcNow - _lastPlaybackUtc;
                    TimeSpan position = _lastPlayback.IsPlaying ? _lastPlayback.Position + age : _lastPlayback.Position;
                    if (_lastPlayback.Duration > TimeSpan.Zero && position > _lastPlayback.Duration) position = _lastPlayback.Duration;
                    playback = _lastPlayback with { Position = position };
                }
                else
                {
                    Render("未识别到正在播放的 Apple Music 歌曲", "");
                    return;
                }
            }
            else
            {
                _lastPlayback = playback;
                _lastPlaybackUtc = DateTime.UtcNow;
            }

            string title = playback.Title.Trim();
            string artist = playback.Artist.Trim();
            if (title != _titleKey || _album != playback.Album)
            {
                _titleKey = title;
                _album = playback.Album;
                _knownDuration = playback.Duration;
                _artistKey = artist;
                _trackSeenUtc = DateTime.UtcNow;
                _trackKey = title + "\n" + artist;
                ResetLookupState();
            }
            else if (!string.Equals(artist, _artistKey, StringComparison.Ordinal))
            {
                // Apple Music often reports the new title one tick before the new artist. A lookup
                // started with the previous artist finds a different song's lyrics, so any artist
                // change re-runs the lookup once: immediately when nothing is on screen yet, and in
                // the background (keeping the current text visible) when lyrics are already shown.
                _artistKey = artist;
                _supplement?.Cancel();
                CurrentSource = null;
                _trackKey = title + "\n" + artist;
                _lookupRunning = false;
                _generation++;
                if (_lines.Count == 0)
                {
                    _lookupStatus = null;
                    _forceRefresh = true;
                }
                else
                {
                    _correctionPending = true;
                }
            }

            if (_knownDuration == TimeSpan.Zero && playback.Duration > TimeSpan.Zero)
            {
                if (_lookupStatus == LyricsLookupStatus.NotFound) _lookupStatus = null;
            }
            _knownDuration = playback.Duration;

            // When a song is nearly over and its lyrics are already available, opportunistically
            // warm the cache for the next track in the same album's catalog order. This cannot see
            // Apple Music's actual Up Next queue; random playlists simply fall back to normal lookup.
            MaybePrefetchNextAlbumTrack(playback, title, artist);

            if (_lines.Count == 0)
            {
                bool waitingForArtist = (string.IsNullOrWhiteSpace(artist) || playback.Duration <= TimeSpan.Zero)
                    && _lookupStatus is null
                    && DateTime.UtcNow - _trackSeenUtc < TimeSpan.FromMilliseconds(1500);
                // A missing lyric stays settled for this track. Network failures get up to three
                // automatic retries after the initial attempt, within the retry window.
                // The overlay keeps the neutral placeholder and never exposes transient connection errors.
                DateTime now = DateTime.UtcNow;
                bool retryWindowExpired = _lookupStatus == LyricsLookupStatus.Unavailable
                    && now >= _retryDeadlineUtc;
                if (retryWindowExpired)
                {
                    _lookupStatus = LyricsLookupStatus.NotFound;
                    _nextRetryUtc = DateTime.MaxValue;
                }
                bool retryDue = _lookupStatus == LyricsLookupStatus.Unavailable && now >= _nextRetryUtc;
                if (!waitingForArtist && !_lookupRunning && (_lookupStatus is null || retryDue))
                    BeginLookup(playback, _trackKey);
                // A lookup that hits the on-disk cache finishes in a few milliseconds, so the
                // "正在查找歌词" text is suppressed for a short grace period instead of flashing.
                Render(waitingForArtist ? string.Empty : StatusMessage(), "");
                return;
            }

            if (_correctionPending && !_lookupRunning)
                BeginLookup(playback, _trackKey);

            // Positive offset means lyrics should appear later, so evaluate the timeline earlier.
            TimeSpan adjustedPosition = playback.Position - TimeSpan.FromMilliseconds(_settings.LyricsOffsetMilliseconds);
            int index = FindLineIndex(adjustedPosition);
            index = StableLineIndex(index, adjustedPosition);
            var active = _lines[index];
            var upcoming = index + 1 < _lines.Count ? _lines[index + 1] : null;
            Render(active.Text, upcoming?.Text ?? "", active.Translation ?? "", upcoming?.Translation ?? "",
                active, adjustedPosition, upcoming?.Start ?? playback.Duration);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "LyricsWindow");
            if (!_lifetimeCancellation.IsCancellationRequested) Render("歌词读取异常；详情已写入日志", "");
        }
        finally { _updating = false; }
    }


    /// <summary>
    /// Index of the last line that has started at <paramref name="position"/>. Binary search: this
    /// runs on every tick and the previous linear scan walked the whole list each time.
    /// </summary>
    private int FindLineIndex(TimeSpan position)
    {
        if (_lines.Count == 0) return 0;
        int low = 0;
        int high = _lines.Count - 1;
        int found = 0;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (_lines[mid].Start <= position)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        return found;
    }

    private void MaybePrefetchNextAlbumTrack(PlaybackSnapshot playback, string title, string artist)
    {
        if (_lines.Count == 0 || !playback.IsPlaying
            || string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)
            || string.IsNullOrWhiteSpace(playback.Album)
            || playback.Duration < TimeSpan.FromSeconds(60)) return;

        double leadSeconds = Math.Clamp(playback.Duration.TotalSeconds * 0.25, 20, 60);
        if (playback.Duration - playback.Position > TimeSpan.FromSeconds(leadSeconds)) return;

        // The service remembers which tracks it already prefetched, so no local guard is needed.
        _ = _service.PrefetchNextAlbumTrackLyricsAsync(playback, _lifetimeCancellation.Token);
    }

    private void CancelCurrentLookup()
    {
        CancellationTokenSource? current = _lookupCancellation;
        _lookupCancellation = null;
        if (current is null) return;
        try { current.Cancel(); }
        catch (ObjectDisposedException) { }
        current.Dispose();
    }

    private void ResetLookupState()
    {
        CancelCurrentLookup();
        _supplement?.Cancel();
        _lines = Array.Empty<LyricLine>();
        SourceChanged?.Invoke("正在查找歌词…");
        CurrentSource = null;
        _lookupStatus = null;
        _lookupRunning = false;
        _correctionPending = false;
        _retryAttempt = 0;
        _nextRetryUtc = DateTime.MaxValue;
        _retryDeadlineUtc = DateTime.MaxValue;
        _lastLineIndex = -1;
        _lastLinePosition = TimeSpan.Zero;
        // Invalidate any lookup that is still in flight for the previous track.
        _generation++;
    }

    /// <summary>Short retry spacing; the total attempt budget is bounded by RetryWindow.</summary>
    private static readonly TimeSpan UnavailableRetryDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The extrapolated SMTC position can dip by a few hundred milliseconds when a fresh sample
    /// arrives, which made the overlay flash the previous line for one tick and then jump back.
    /// A line only steps backwards after a real seek (more than two seconds).
    /// </summary>
    private int StableLineIndex(int index, TimeSpan position)
    {
        if (_lastLineIndex >= 0 && index < _lastLineIndex && position > _lastLinePosition - TimeSpan.FromSeconds(2))
            index = _lastLineIndex;

        if (index != _lastLineIndex)
        {
            _lastLineIndex = index;
            _lastLinePosition = position;
        }
        else if (position > _lastLinePosition)
        {
            _lastLinePosition = position;
        }
        return index;
    }

    /// <summary>Settings button and the lyric context menu both land here.</summary>
    public void RequestManualReload()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RequestManualReload);
            return;
        }
        ForceReload();
    }

    /// <summary>Re-runs the lookup for the current track.</summary>
    private void ForceReload()
    {
        _titleKey = string.Empty;
        _artistKey = string.Empty;
        ResetLookupState();
        _forceRefresh = true;
        Render("正在重新查找歌词……", "");
    }

    private void ApplyLyrics(PlaybackSnapshot song, LyricsResult result)
    {
        _renderSignature = default;
        _lines = result.Lines;
        CurrentSource = result.Source;
        _lookupStatus = LyricsLookupStatus.Found;
        _retryAttempt = 0;
        _nextRetryUtc = DateTime.MaxValue;
        _lastLineIndex = -1;
        _lastLinePosition = TimeSpan.Zero;
        ReportSource(result);
        _supplement?.Cancel();
        if (_settings.LyricsTranslationEnabled && LyricsService.NeedsTranslations(result))
            _ = SupplementAsync(song, result, _generation);
    }

    private void ReportSource(LyricsResult result)
    {
        var extra = result.TranslationSource == null ? "" : $"  ·  译文来自 {LyricsService.DisplayName(result.TranslationSource)}";
        string summary = $"当前来源  {LyricsService.DisplayName(CurrentSource)} · {_lines.Count} 行 · " +
            $"{_lines.Count(line => !string.IsNullOrEmpty(line.Translation))} 行翻译{extra}";
        SourceChanged?.Invoke(summary);
    }

    private async Task SupplementAsync(PlaybackSnapshot song, LyricsResult result, int generation)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _supplement = cancel;
        try
        {
            var merged = await _service.SupplementAsync(song, result, _settings.LyricsPriority, cancel.Token);
            if (generation != _generation || cancel.IsCancellationRequested || merged == result ||
                !ReferenceEquals(_lines, result.Lines)) return;
            _lines = merged.Lines;
            _renderSignature = default;
            ReportSource(merged);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { CrashLog.Write(ex, "Lyrics translation"); }
        finally { if (_supplement == cancel) _supplement = null; }
    }

    private void BeginLookup(PlaybackSnapshot playback, string key)
    {
        if (_retryDeadlineUtc == DateTime.MaxValue)
            _retryDeadlineUtc = DateTime.UtcNow + RetryWindow;
        CancelCurrentLookup();
        _lookupRunning = true;
        _correctionPending = false;
        int generation = _generation;
        bool forceRefresh = _forceRefresh;
        _forceRefresh = false;
        var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _lookupCancellation = lookupCancellation;
        _ = LookupAsync(playback, key, generation, forceRefresh, lookupCancellation.Token, lookupCancellation);
    }

    private async Task LookupAsync(PlaybackSnapshot playback, string key, int generation, bool forceRefresh,
        CancellationToken lookupToken, CancellationTokenSource lookupSource)
    {
        try
        {
            LyricsLookupResult result;
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(lookupToken);
            attemptTimeout.CancelAfter(LookupAttemptTimeout);
            try
            {
                result = await _service.GetLyricsAsync(playback.Title, playback.Artist, playback.Album, playback.Duration,
                    forceRefresh, _settings.LyricsTranslationEnabled, attemptTimeout.Token, _settings.LyricsPriority);
            }
            catch (OperationCanceledException) when (lookupToken.IsCancellationRequested)
            {
                // The track changed or the overlay closed; do not count cancellation as a network failure.
                return;
            }
            catch (OperationCanceledException) when (attemptTimeout.IsCancellationRequested)
            {
                // A single attempt must not consume the entire retry window.
                result = LyricsLookupResult.Unavailable;
            }
            catch (Exception ex)
            {
                CrashLog.Write(ex, "LyricsWindow:Lookup");
                result = LyricsLookupResult.Unavailable;
            }

            // The user skipped to another track while the request was running: drop the result.
            if (lookupToken.IsCancellationRequested || generation != _generation
                || !string.Equals(key, _trackKey, StringComparison.Ordinal)) return;

            _lookupRunning = false;
            CrashLog.WriteNote("LyricsResult",
                $"{playback.Title} | {playback.Artist} | {result.Status} | {result.Lyrics?.Lines.Count ?? 0} lines" +
                (forceRefresh ? " | forced" : string.Empty));
            if (result.Lyrics is not null)
            {
                ApplyLyrics(playback, result.Lyrics);
                return;
            }

            SourceChanged?.Invoke(result.Instrumental || LyricsService.Instrumental(playback.Title)
                ? "已识别为纯音乐，跳过备用歌词。" : "暂无匹配的歌词。");
            _lookupStatus = result.Status;
            if (result.Status == LyricsLookupStatus.Unavailable)
            {
                _retryAttempt++;
                if (_retryAttempt > MaxAutomaticRetries)
                {
                    // Initial lookup plus three retries have failed. Stop polling this track.
                    _lookupStatus = LyricsLookupStatus.NotFound;
                    _nextRetryUtc = DateTime.MaxValue;
                }
                else
                {
                    _nextRetryUtc = DateTime.UtcNow + UnavailableRetryDelay;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_lookupCancellation, lookupSource))
            {
                _lookupCancellation = null;
                lookupSource.Dispose();
            }
        }
    }

    private string StatusMessage()
    {
        // A cache hit finishes within a few milliseconds, so the "正在查找歌词" placeholder only
        // appears when a real network lookup is still running after the grace period.
        if (_lookupStatus is null && DateTime.UtcNow - _trackSeenUtc < TimeSpan.FromMilliseconds(500))
            return string.Empty;

        if (_lookupRunning && _lookupStatus is null) return "正在查找歌词……";
        return _lookupStatus switch
        {
            LyricsLookupStatus.Unavailable => "正在查找歌词……",
            LyricsLookupStatus.NotFound => "未找到歌词",
            LyricsLookupStatus.Found => "正在读取同步歌词……",
            _ => _lookupRunning ? "正在查找歌词……" : "正在读取同步歌词……"
        };
    }

    /// <summary>True when the rectangle still overlaps the current desktop by a usable amount.</summary>
    private static bool IsOnScreen(double left, double top, double width, double height)
    {
        var window = new Rect(left, top, Math.Max(1, width), Math.Max(1, height));
        var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        Rect visible = Rect.Intersect(window, desktop);
        return !visible.IsEmpty && visible.Width >= 40 && visible.Height >= 40;
    }

    private static bool IsMostlyWordBased(string text)
    {
        int wordCharacters = 0;
        int cjkCharacters = 0;
        foreach (char c in text)
        {
            if (IsCjk(c)) cjkCharacters++;
            else if (char.IsLetterOrDigit(c)) wordCharacters++;
        }
        return wordCharacters > 0 && wordCharacters > cjkCharacters;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u3040' && c <= '\u30ff') || (c >= '\u3400' && c <= '\u9fff') || (c >= '\uf900' && c <= '\ufaff')
        || (c >= '\uff66' && c <= '\uff9d') || (c >= '\uac00' && c <= '\ud7af');

    private static bool IsWordCharacter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
        || (c >= '\u00C0' && c <= '\u00D6') || (c >= '\u00D8' && c <= '\u00F6') || (c >= '\u00F8' && c <= '\u024F')
        || (c >= '\u0370' && c <= '\u03FF') || (c >= '\u0400' && c <= '\u04FF')
        || c == '&' || c == '\'' || c == '\u2019';

    private void DragAnywhere(object sender, MouseButtonEventArgs e)
    {
        if (_settings.LyricsBackgroundEnabled && e.ButtonState == MouseButtonState.Pressed) { DragMove(); e.Handled = true; }
    }

    private void SaveBounds()
    {
        // Rebuild width-dependent layouts immediately, but persist the final bounds only after
        // the drag/resize settles. Saving settings.json for every pointer movement caused needless
        // I/O and made a partial file much more likely if the process was interrupted.
        _renderSignature = default;
        if (!IsLoaded || !double.IsFinite(Left) || !double.IsFinite(Top)) return;
        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Start();
    }

    private void SaveBoundsCore()
    {
        if (!IsLoaded || !double.IsFinite(Left) || !double.IsFinite(Top)
            || !double.IsFinite(ActualWidth) || !double.IsFinite(ActualHeight)
            || ActualWidth < 1 || ActualHeight < 1) return;

        _settings.LyricsWindowWidth = ActualWidth;
        _settings.LyricsWindowHeight = ActualHeight;
        _settings.LyricsWindowLeft = Left;
        _settings.LyricsWindowTop = Top;
        try { _settingsService.Save(_settings); }
        catch (Exception ex) { CrashLog.Write(ex, "LyricsWindow:SaveBounds"); }
    }

    private void OnSourceInitialized()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        HideFromAltTab();
        ApplyClickThrough();
        HwndSource.FromHwnd(_hwnd)?.AddHook(WindowMessageHook);
        EnsureTopmost();
    }

    private const int WmNcHitTest = 0x0084;
    private static readonly IntPtr HtTransparent = new(-1);

    /// <summary>
    /// Second safety net for the click-through mode: WS_EX_TRANSPARENT already keeps the window out
    /// of hit testing, and HTTRANSPARENT covers shells where the style alone is not enough.
    /// </summary>
    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmNcHitTest && !_settings.LyricsBackgroundEnabled)
        {
            handled = true;
            return HtTransparent;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// With the dark plate switched off the overlay is just floating text: WS_EX_TRANSPARENT makes
    /// the whole window invisible to the mouse so clicks reach the app underneath (even on a
    /// glyph). With the plate on it stays interactive for dragging and the context menu.
    /// </summary>
    private void ApplyClickThrough()
    {
        if (_hwnd == IntPtr.Zero) return;

        long style = GetWindowLongPtr(_hwnd, GwlExstyle).ToInt64();
        style = _settings.LyricsBackgroundEnabled ? style & ~WsExTransparent : style | WsExTransparent;
        SetWindowLongPtr(_hwnd, GwlExstyle, new IntPtr(style));
    }

    /// <summary>
    /// Raises the overlay back to the top of the topmost band when another topmost window ended
    /// up above it (the plain Topmost flag is applied only once, so it is not enough). Moving,
    /// resizing and activating are suppressed: the overlay must never steal focus.
    /// The shell (Start menu, Alt-Tab, taskbar flyouts) is deliberately above topmost windows
    /// and is left alone, and the overlay's own context menu keeps its place while open.
    /// </summary>
    private void EnsureTopmost(bool forceRaise = false)
    {
        if (!IsVisible || _menuOpen) return;
        IntPtr handle = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        if (!forceRaise && !NeedsTopmostRaise(handle)) return;
        // Even the periodic forced raise must not cover Start menu / Alt-Tab: the shell is
        // deliberately above topmost windows.
        if (forceRaise && IsShellForeground()) return;
        SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private static bool NeedsTopmostRaise(IntPtr handle)
    {
        // Losing the topmost ex-style (for example after a shell transition) always needs a fix.
        if ((GetWindowLongPtr(handle, GwlExstyle).ToInt64() & WsExTopmost) == 0) return true;

        // GetWindow(GW_HWNDPREV) is the window directly above ours in z-order. No window above
        // means the overlay already owns the top of the band.
        IntPtr above = GetWindow(handle, GwHwndPrev);
        if (above == IntPtr.Zero) return false;
        if ((GetWindowLongPtr(above, GwlExstyle).ToInt64() & WsExTopmost) == 0) return false;

        // Start menu / Alt-Tab / shell flyouts are topmost on purpose; do not cover them.
        return !IsShellForeground();
    }

    private static bool IsShellForeground()
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        GetWindowThreadProcessId(foreground, out uint processId);
        if (processId == 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            return ShellProcessNames.Contains(process.ProcessName);
        }
        catch
        {
            // The foreground process may exit or be protected; assume it is not the shell.
            return false;
        }
    }

    private static readonly HashSet<string> ShellProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "StartMenuExperienceHost", "ShellExperienceHost", "SearchHost", "TextInputHost", "LockApp"
    };

    private const int GwlExstyle = -20;
    private const int WsExTopmost = 0x8;
    private const long WsExTransparent = 0x20;
    private const uint GwHwndPrev = 3;

    private void HideFromAltTab()
    {
        var helper = new WindowInteropHelper(this); const int WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
        IntPtr style = GetWindowLongPtr(helper.Handle, GwlExstyle);
        SetWindowLongPtr(helper.Handle, GwlExstyle, new IntPtr((style.ToInt64() | WsExToolWindow) & ~WsExAppWindow));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
