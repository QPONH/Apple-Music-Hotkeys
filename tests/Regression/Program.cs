using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;
using AppleMusicOverlay.Views;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

int passed = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine($"OK {++passed}: {label}");
}

try
{
    Exception? layoutError = null;
    var layoutThread = new Thread(() =>
    {
        try
        {
            const string sentence = "月光落在安静的湖面上微风轻轻吹过远处的山";
            var column = VerticalLyrics.SplitColumn(sentence, 24, 120, false);
            Check(column.Parts.Count > 1 && string.Concat(column.Parts.Select(p => p.Text.Replace("\n",""))) == sentence,
                "vertical segments retain the complete line");
            Check(column.IndexAt(0) == 0 && column.IndexAt(column.Parts[1].Start) == 1 &&
                column.IndexAt(1) == column.Parts.Count - 1 && column.IndexAt(-1) == 0, "vertical segment timing and seek");
            var preview = VerticalLyrics.SplitColumn(sentence, 24, 120, false, true);
            Check(preview.HasMore && preview.Parts.Single() == column.Parts[0], "next line preview uses first segment");
            Check(VerticalLyrics.SplitColumn(sentence, 24, 5000, false).Parts.Count == 1, "tall single column");
            var emoji = VerticalLyrics.SplitColumn("月👩‍🎤e\u0301云", 28, 1, false);
            Check(emoji.Parts.Select(p=>p.Text).SequenceEqual(new[]{"月","👩‍🎤","e\u0301","云"}), "tiny height preserves emoji and combining marks");
            var words = VerticalLyrics.SplitColumn("Every morning breaks", 24, 1, false);
            Check(words.Parts.Select(p=>p.Text).SequenceEqual(new[]{"Every","morning","breaks"}), "upright word boundaries");
            var rotated = VerticalLyrics.SplitColumn("Summer sunshine in the morning", 18, 107, true);
            Check(rotated.Rotated && rotated.Parts.Count > 1 && string.Join(" ",rotated.Parts.Select(p=>p.Text)) == "Summer sunshine in the morning",
                "rotated phrase splits on words");
            Check(column.Parts.All(p => {
                var block = VerticalLyrics.ColumnText(p.Text, 24, false);
                block.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                return block.DesiredSize.Height <= 120.01 && block.TextWrapping == System.Windows.TextWrapping.NoWrap;
            }), "measured single-column fit");
            var marker = Path.Combine(AppPaths.SettingsDirectory, "render-startup");
            var normal = new RenderRecovery();
            normal.Begin(false);
            Check(RenderOptions.ProcessRenderMode == RenderMode.Default && File.Exists(marker), "WPF selects rendering by default");
            Check(!normal.TryRecover(new InvalidOperationException()), "unrelated exceptions keep the selected renderer");
            normal.Complete();
            Check(!File.Exists(marker), "successful startup clears the marker");
            normal.Begin(false);
            var recovery = new RenderRecovery();
            recovery.Begin(false);
            recovery.Complete();
            Check(RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly && File.Exists(marker), "interrupted startup uses software fallback");
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            var retry = new RenderRecovery();
            retry.Begin(false);
            Check(RenderOptions.ProcessRenderMode == RenderMode.Default, "a single interruption does not permanently disable acceleration");
            new RenderRecovery().Begin(false);
            Check(RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly, "interrupted retry retains software rendering");
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            new RenderRecovery().Begin(false);
            Check(RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly, "avoid repeated startup failures");
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            File.WriteAllText(marker, "software 14.94.0.0");
            normal.Begin(false);
            normal.Complete();
            Check(RenderOptions.ProcessRenderMode == RenderMode.Default && !File.Exists(marker), "new versions retry WPF default");
            var failure = new Exception("wrapped", new System.Runtime.InteropServices.COMException("render", unchecked((int)0x88980406)));
            Check(normal.TryRecover(failure) && !normal.TryRecover(failure) && RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly,
                "render failure switches once without a retry loop");
            normal.Complete();
            Check(File.Exists(marker), "render failure persists after startup");
            File.Delete(marker);
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            var legacy = JsonSerializer.Deserialize<OverlaySettings>("""{"SoftwareRendering":true,"StartWithWindows":true}""")!;
            new RenderRecovery().Begin(legacy.LegacySoftwareRendering);
            legacy.LegacySoftwareRendering = false;
            Check(RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly && legacy.StartWithWindows &&
                !JsonSerializer.Serialize(legacy).Contains("SoftwareRendering"), "legacy software preference migrates without changing login startup");
            RenderOptions.ProcessRenderMode = RenderMode.Default;
        }
        catch(Exception ex) { layoutError = ex; }
    });
    layoutThread.SetApartmentState(ApartmentState.STA);
    layoutThread.Start();
    layoutThread.Join();
    if (layoutError != null) throw layoutError;
    Check(LyricStyle.Normalize("ffc012") == "#FFC012" && LyricStyle.Normalize("#f0a") == "#FF00AA", "hex normalization");
    Check(!LyricStyle.TryParseColor("#G12345", out _) && !LyricStyle.TryParseColor("#12345", out _), "invalid hex");
    Check(LyricStyle.ToHsv(System.Windows.Media.Colors.White, .6) == (.6, 0, 1), "retain hue on white");
    Check(LyricStyle.ToHex(LyricStyle.FromHsv(1, 1, 1)) == "#FF0000", "red at hue boundary");
    Check(LyricStyle.ToHex(LyricStyle.FromHsv(.5, 1, 1)) == "#00FFFF", "cyan at midpoint");
    for (int r = 0; r <= 255; r += 17)
    for (int g = 0; g <= 255; g += 17)
    for (int b = 0; b <= 255; b += 17)
    {
        var rgb = System.Windows.Media.Color.FromRgb((byte)r, (byte)g, (byte)b);
        var (hue, saturation, value) = LyricStyle.ToHsv(rgb);
        if (LyricStyle.FromHsv(hue, saturation, value) != rgb) throw new InvalidOperationException($"HSV roundtrip {rgb}");
    }
    Check(true, "4096 colors roundtrip");
    Check(AppleMusicControls.Step(.99,true)==1 && AppleMusicControls.Step(.01,false)==0, "volume limits");
    const int classNotRegistered = unchecked((int)0x80040154);
    Check(AppleMusicAgent.ConnectionHint(classNotRegistered, true).Contains("管理员"), "elevated class activation hint");
    Check(AppleMusicAgent.ConnectionHint(classNotRegistered, false).Contains("同一 Windows 用户"), "normal activation hint");
    Check(AppleMusicAgent.ConnectionHint(unchecked((int)0x80070005), true).Contains("管理员"), "access denied hint");
    Check(AppleMusicAgent.ConnectionHint(unchecked((int)0x80004005), true) == "", "no unrelated permission hint");
    Check(Math.Abs(AppleMusicControls.Step(.5,false)-.45)<1e-8, "volume step");
    var storage = new OverlaySettingsService();
    File.WriteAllText(AppPaths.SettingsFilePath, """{"RecoveryWaitSeconds":17,"RecoverySongMethod":"Keyboard","OldKey":true}""");
    var settings = storage.Load();
    Check(settings.QueueTimeoutSeconds == 30 && settings.PlaylistTimeoutSeconds == 4, "legacy timeout defaults");
    storage.Save(settings with { QueueTimeoutSeconds = 85, PlaylistTimeoutSeconds = 19 });
    Check(storage.Load() is { QueueTimeoutSeconds: 85, PlaylistTimeoutSeconds: 19 }, "independent timeout settings round trip");
    Check((settings with { QueueTimeoutSeconds = 0, PlaylistTimeoutSeconds = 900 }) is
        { QueueTimeoutSeconds: 1, PlaylistTimeoutSeconds: 600 }, "timeout bounds");
    using (var response = new StringReader("READY\nExample\tArtist\tAlbum\t2:10"))
    {
        await AppleMusicWindowService.WaitForListAsync(response, TimeSpan.FromSeconds(1), default);
        Check(AppleMusicWindowService.ParseOutput(response.ReadToEnd()).Single().Title == "Example",
            "recognition ends before scrolling and preserves the first song");
    }
    try
    {
        await AppleMusicWindowService.WaitForListAsync(new PendingReader(), TimeSpan.FromMilliseconds(25), default);
        Check(false, "unresponsive scan");
    }
    catch (TimeoutException) { Check(true, "scan timeout stops waiting for blocked UI automation"); }
    try
    {
        await AppleMusicWindowService.WaitForListAsync(new PendingReader(), TimeSpan.FromSeconds(1), new CancellationToken(true));
        Check(false, "cancel scan");
    }
    catch (OperationCanceledException) { Check(true, "user cancellation is not a scan timeout"); }
    Check(settings.AllowQueueFallback && !JsonSerializer.Serialize(settings).Contains("RecoveryWaitSeconds"), "ignore obsolete delay");
    Check(settings.LyricsTranslationFontSize == 16, "old settings default translation size");
    Check(OverlaySettings.NormalizeTranslationSize(7) == 8 && OverlaySettings.NormalizeTranslationSize(99) == 96,
        "translation size limits");
    Check(OverlaySettings.NormalizeTranslationSize(double.NaN) == 16 && OverlaySettings.NormalizeTranslationSize(double.PositiveInfinity) == 16,
        "invalid translation size fallback");
    var draft = settings with { AllowQueueFallback = false, LyricsTranslationFontSize = OverlaySettings.NormalizeTranslationSize(23.75) };
    Check(settings != draft && settings.AllowQueueFallback, "independent draft");
    storage.Save(draft);
    Check(storage.Load() == draft && !draft.AllowQueueFallback, "round trip");
    var spacing = draft with { LyricsSidePadding = -12, LyricsColumnGap = -8 };
    storage.Save(spacing);
    Check(storage.Load() == spacing && spacing.LyricsSidePadding == -12 && spacing.LyricsColumnGap == -8,
        "negative spacing survives save and reload");
    Check((spacing with { LyricsSidePadding = int.MinValue, LyricsColumnGap = int.MinValue })
        is { LyricsSidePadding: -36, LyricsColumnGap: -40 }, "negative spacing limits");
    Check((spacing with { LyricsSidePadding = int.MaxValue, LyricsColumnGap = int.MaxValue })
        is { LyricsSidePadding: 36, LyricsColumnGap: 40 }, "positive spacing limits");
    Check(new OverlaySettings() is { LyricsSidePadding: 6, LyricsColumnGap: 4 }, "spacing defaults unchanged");
    storage.Save(draft);
    var saved = storage.Load();
    Check(saved.LyricsTranslationFontSize == 23.75 && saved.LyricsFontSize == settings.LyricsFontSize &&
        settings.LyricsTranslationFontSize == 16, "fractional translation size independent of original and draft");
    // Synthetic binary plists without any user material. Verify the first logical item,
    // 64-bit identities, and the distinction between playback history and pending rows.
    var sample = Convert.FromBase64String("YnBsaXN0MDDSAQIDBFNlcnJccmVzcG9uc2VEaWN0EADRBQZYU2VjdGlvbnOkBw8UGdIICQoOVWl0ZW1zVGtpbmShC9EMDVVwcWlJRBBkV2hpc3RvcnnSCAkQE6ER0QwSEQkpVm1hbnVhbNIICRUYoRbRDBcRAU1UbWFpbtIICRodoRvRDBwTAAAABSXb0/tXY3VycmVudAgNER4gIywxNjxBQ0ZMTlZbXWBjam9xdHd8gYOGjwAAAAAAAAEBAAAAAAAAAB4AAAAAAAAAAAAAAAAAAACX");
    Check(new AppleQueueData(sample).Queue() == new AppleQueueState(22110000123, 2345), "queue identities");
    var history = Convert.FromBase64String("YnBsaXN0MDDSAQIDBFNlcnJccmVzcG9uc2VEaWN0EADRBQZYU2VjdGlvbnOiBw/SCAkKDlVpdGVtc1RraW5koQvRDA1VcHFpSUQRA3hXaGlzdG9yedIICRARoFRtYWluCA0RHiAjLC80Oj9BREpNVVpbAAAAAAAAAQEAAAAAAAAAEgAAAAAAAAAAAAAAAAAAAGA=");
    Check(new AppleQueueData(history).Queue() == default, "history excluded");
    var flags = Convert.FromBase64String("YnBsaXN0MDDSAQIDBFNlcnJccmVzcG9uc2VEaWN0EADTBQYHCAkJXxARQXV0b1BsYXlTdXBwb3J0ZWRfEA9BdXRvUGxheUVuYWJsZWReQXV0b1BsYXlBY3RpdmUJCAgNER4gJztNXF0AAAAAAAABAQAAAAAAAAAKAAAAAAAAAAAAAAAAAAAAXg==");
    Check(new AppleQueueData(flags).Queue() == default, "autoplay flags without sections = pending queue");
    flags[Array.IndexOf(flags, (byte)'A')] = (byte)'X';
    try { _ = new AppleQueueData(flags).Queue(); Check(false, "unknown reply accepted"); }
    catch (InvalidDataException) { Check(true, "unknown queue schema rejected"); }
    using (var self = System.Diagnostics.Process.GetCurrentProcess())
    {
        try { using var blocked = await AppleMusicAgent.ConnectAsync(self, self, default); Check(false, "connected before player"); }
        catch (InvalidOperationException e) { Check(e.Message.Contains("播放控件"), "unready player blocked before COM"); }
        try { using var cancelled = await AppleMusicAgent.ConnectAsync(self, self, new CancellationToken(true)); Check(false, "connected after cancel"); }
        catch (OperationCanceledException) { Check(true, "cancellation before library registration"); }
    }
    try { _ = new AppleQueueData(sample[..30]); Check(false,"truncated data"); }
    catch (InvalidDataException) { Check(true,"truncated data rejected"); }
    try { _ = new AppleQueueData(Convert.FromBase64String("YnBsaXN0MDDRAQJTZXJyESNPCAsPAAAAAAAAAQEAAAAAAAAAAwAAAAAAAAAAAAAAAAAAABI=")); }
    catch (InvalidOperationException e) { Check(e.Message.Contains("9039"),"agent error"); }

    Check(AppleMusicAgent.IsPlayerSource("AppleMusic.exe") &&
        AppleMusicAgent.IsPlayerSource("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App") &&
        !AppleMusicAgent.IsPlayerSource("Browser.AppleMusic.exe") && !AppleMusicAgent.IsPlayerSource(null),
        "only Apple Music sessions qualify for connection");
    var now = DateTimeOffset.Now;
    var started = now.AddSeconds(-10);
    var undated = DateTimeOffset.FromFileTime(0);
    Check(AppleMusicAgent.SessionReady(PlaybackStatus.Paused, true, undated, started, now),
        "paused AppleMusic.exe without timeline or visible buttons");
    Check(AppleMusicAgent.SessionReady(PlaybackStatus.Playing, true, now, started, now),
        "current playing session");
    Check(!AppleMusicAgent.SessionReady(PlaybackStatus.Paused, true, undated, now, now) &&
        !AppleMusicAgent.SessionReady(PlaybackStatus.Playing, true, started.AddSeconds(-1), started, now),
        "discard stale session when player restarts");
    Check(!AppleMusicAgent.SessionReady(PlaybackStatus.Closed, true, now, started, now) &&
        !AppleMusicAgent.SessionReady(PlaybackStatus.Opened, true, now, started, now) &&
        !AppleMusicAgent.SessionReady(PlaybackStatus.Paused, false, now, started, now),
        "do not open library during shell startup or shutdown");

    (nint Handle, int Pid, string Class)[] windows =
    [
        (2, 42, "ReunionWindowingCaptionControls"),
        (3, 99, "Microsoft.UI.Content.DesktopChildSiteBridge"),
        (4, 42, "Microsoft.UI.Content.DesktopChildSiteBridge"),
        (5, 42, "InputSiteWindowClass")
    ];
    var visited = new List<nint>();
    bool Probe(nint enabled)
    {
        visited.Clear();
        return AppleMusicAgent.ProbeControls(1, 42, windows, (hwnd, pid) =>
        {
            visited.Add(hwnd);
            return pid == 42 && hwnd == enabled;
        });
    }
    Check(Probe(1) && visited.Count == 1, "visible main window does not enumerate child controls");
    Check(Probe(4) && visited.SequenceEqual(new nint[] { 1, 4 }), "cross-desktop player is reachable through the WinUI bridge");
    Check(Probe(5) && visited.SequenceEqual(new nint[] { 1, 4, 5 }), "nested WinUI input site is reachable");
    Check(!Probe(3) && !Probe(2) && !Probe(0), "unrelated processes, caption and unready shell cannot open the library");

    int calls = 0, polls = 0;
    string? timeoutMessage = null;
    ulong target = 0;
    async Task<string> Recover(AppleQueueState[] states, bool allow = true, bool active = false,
        bool output = true, CancellationToken token = default, int unavailable = 0, bool failPlay = false,
        int seconds = OverlaySettings.DefaultQueueTimeout)
    {
        calls = polls = 0;
        target = 0;
        int read = 0;
        try
        {
            return (await StartupPlaybackRecoveryService.StartAsync(() => allow,
                _ => unavailable-- > 0 ? throw new InvalidOperationException("loading") :
                    Task.FromResult(states[Math.Min(read++, states.Length - 1)]),
                (item, _) => { calls++; target = item; if (failPlay) throw new InvalidOperationException(); return Task.CompletedTask; },
                () => active || (output && calls > 0),
                (ms, ct) => { if (calls == 0) polls++; return Task.Delay(0, ct); }, token, seconds)).ToString();
        }
        catch (InvalidOperationException) { return "blocked"; }
        catch (TimeoutException ex) { timeoutMessage = ex.Message; return "timeout"; }
        catch (OperationCanceledException) { return "cancelled"; }
    }
    AppleQueueState ready = new(28, 29), cold = new(0, 90);
    Check(await Recover([ready], active:true) == "AlreadyPlaying" && calls == 0, "skip when playing");
    Check(await Recover([ready]) == "Resumed" && calls == 1 && target == 0 && polls == 0, "resume immediately without skipping");
    Check(await Recover([ready], unavailable:3) == "Resumed" && calls == 1 && polls == 3, "library startup retries");
    Check(await Recover([default, cold], unavailable:4) == "QueueStarted" && calls == 1 && polls == 5, "wait for UI then empty then populated queue");
    Check(await Recover([ready], unavailable:100) == "timeout" && calls == 0 && polls == 60, "never issue play while startup remains blocked");
    Check(await Recover([ready], unavailable:5, seconds:1) == "timeout" && calls == 0 && polls == 2, "short queue timeout");
    Check(timeoutMessage?.Contains("loading") == true, "report last connection failure at deadline");
    Check(await Recover([default], unavailable:1, seconds:1) == "timeout" && calls == 0 &&
        timeoutMessage?.Contains("没有可播放的歌曲") == true, "empty queue after connection is distinct from inaccessible controls");
    Check(await Recover([cold], unavailable:2) == "QueueStarted" && calls == 1 && target == cold.Next,
        "cold start after delayed control discovery plays the first queued item once");
    Check(await Recover([ready], unavailable:65, seconds:40) == "Resumed" && calls == 1 && polls == 65, "queue timeout can exceed 30 seconds");
    Check(await Recover([..new AppleQueueState[16], cold]) == "QueueStarted" && polls == 16 && calls == 1, "slow queue loading");
    Check(await Recover([ready], failPlay:true) == "blocked" && calls == 1, "never retry failed play");
    Check(await Recover([default, ready], false) == "Resumed" && calls == 1 && target == 0, "resume only as soon as current loads");
    Check(await Recover([default, cold]) == "QueueStarted" && calls == 1 && target == 90, "cold start with delayed queue");
    Check(await Recover([cold], false) == "blocked" && calls == 0, "resume only");
    Check(await Recover([default]) == "timeout" && calls == 0, "empty queue");
    Check(await Recover([cold], output:false) == "timeout" && calls == 1, "no repeat when output missing");
    Check(await Recover([ready], token:new CancellationToken(true)) == "cancelled" && calls == 0, "cancel");
    var duplicate = KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Shift+Control+Left");
    Check(!duplicate.Success && draft.KeyboardNext == settings.KeyboardNext, "alias conflict preserves draft");
    Check(!KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Ctrl+BadKey").Success, "invalid binding");
    Check(KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Ctrl+0").Success, "digit binding");
    Check(KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "").Success, "clear binding");

    string cache = Path.Combine(AppPaths.SettingsDirectory, "lyrics-cache.json");
    string key = LyricsService.CacheKeyFor("First  \u200Bsong", "Artist");
    Check(key == LyricsService.CacheKeyFor("first song", "Artist"), "metadata normalization");
    File.WriteAllText(cache, JsonSerializer.Serialize(new[]
    {
        new { Schema = 5, Key = key, Title = "First song", Artist = "Artist", Source = "lrclib",
            Lines = new[] { new { Start = 12, Text = "Second line" }, new { Start = 2, Text = "First line" } } },
        new { Schema = 5, Key = "other\nartist", Title = "Other", Artist = "Artist", Source = "kuwo",
            Lines = new[] { new { Start = 1, Text = "Some other lyrics" } } }
    }));
    var lyrics = new LyricsService(new());
    int changes = 0;
    lyrics.CacheKeysChanged += () => changes++;
    var keys = new HashSet<string> { key };
    Check(lyrics.CacheCounts(keys) == (2,1) && changes == 0, "reading cache stats does not trigger refresh");
    var playlist = new PlaylistCacheService(lyrics);
    var songs = await playlist.ScanAsync("First song - Artist\nFIRST  SONG | Artist");
    Check(songs.Count == 1 && lyrics.GetCachedKeys().Count == 2, "playlist de-duplication and cache loading");
    Check(playlist.Prune(songs) == 1, "prune only entries outside playlist");
    Check(lyrics.CacheCounts(keys) == (1,1) && changes == 1 && playlist.Prune(songs)==0 && changes==1,
        "one notification per prune change");
    lyrics.FlushCache();
    var reloaded = new LyricsService(new());
    reloaded.CacheKeysChanged += () => changes++;
    Check(reloaded.GetCachedKeys().SequenceEqual(new[] { key }), "prune survives immediate restart");
    var hit = await reloaded.GetLyricsAsync("First song", "Artist", null, TimeSpan.Zero);
    Check(hit.Lyrics?.Source == "lrclib" && hit.Lyrics.Lines[0].Text == "First line", "source and ordering survive restart");
    Check(!reloaded.BlockSource("First song", "Artist", "lrclib") && reloaded.GetCachedKeys().Count == 0, "reject one provider");
    reloaded.ClearCache();
    Check(reloaded.CacheCounts(keys) == (0,0) && changes == 2, "reject updates stats and empty clear stays idle");
    await Task.Delay(650);
    Check(!File.Exists(cache), "pending writes cannot resurrect cache");
    var rows = AppleMusicWindowService.ParseOutput("Song\tArtist\tAlbum\t1:02:03\r\nMissing fields\n");
    Check(rows.Count == 1 && rows[0].Seconds == 3723, "window scan parser");
    Check(LyricsService.Billing("Artist — Record - Single","") == ("Artist","Record - Single"), "SMTC artist + album suffix");
    Check(!LyricsService.SameCandidate("Song","One","Song","Someone",0)
        && !LyricsService.SameCandidate("Song","One","Song Again","One",0), "same title wrong artist or title prefix");
    foreach (var version in new[] {"Live", "Acoustic", "DJ Remix", "Speed Up", "2024 Remaster", "伴奏"})
        Check(!LyricsService.SameCandidate("Song","One",$"Song ({version})","One",0)
            && !LyricsService.SameCandidate($"Song ({version})","One","Song","One",0), $"reject version {version}");
    Check(LyricsService.Instrumental("Song (Off Vocal)") && LyricsService.Instrumental("歌（伴奏）")
        && !LyricsService.Instrumental("Song (Live)"), "instrumental titles");
    Check(LyricsService.Order("kuwo|kuwo|bad").Length == 5 &&
        LyricsService.Order("kuwo")[0]=="kuwo" && LyricsService.Order("")[0]=="lrclib","priority rules");
    var texts = new[] {"First sentence","Second sentence","Third sentence","Last sentence"};
    var raw = texts.Select((t,i) => new LyricLine(TimeSpan.FromSeconds(1 + i*5),t)).ToArray();
    var translated = raw.Select((l,i) => l with { Start = l.Start+TimeSpan.FromMilliseconds(500),Translation=$"译文{i}" }).ToArray();
    translated[2] = translated[2] with { Text = "Not the same" };
    var originalLyrics = new LyricsResult("Test","Singer",raw,false,"lrclib");
    var translationLyrics = new LyricsResult("Test","Singer",translated,false,"netease");
    var merged=LyricsService.MergeTranslation(originalLyrics,translationLyrics);
    Check(merged.Lines[2].Translation==null && merged.Lines[1].Translation=="译文1" &&
        merged.Lines[1].Start==raw[1].Start && merged.Source=="lrclib" && merged.TranslationSource=="netease",
        "translation aligns text and preserves source timing");
    Check(LyricsService.MergeTranslation(originalLyrics,translationLyrics with
        { Lines=translated.Select(l=>l with{Start=l.Start+TimeSpan.FromSeconds(10)}).ToList() }) == originalLyrics,
        "reject mismatched timeline");
    Check(LyricsService.AlbumMatch("Record - Single", "Ｒｅｃｏｒｄ"), "full-width and release suffix");
    Check(LyricsService.ScoreCandidate("Song","One","Song","One",1.1,"Record","Record") <
        LyricsService.ScoreCandidate("Song","One","Song","One",0,"Record","Collection"), "same album ranks above compilation");
    Check(LyricsService.ScoreCandidate("Song","One","Song","One",0,"Record","Live in Paris")==null,
        "exclude album-only live variant");
    Check(LyricsService.SameCandidate("ＡＢＣ","One","ABC","One",0), "width normalization");
    Check(LyricsService.HeaderMatches("Song","One","[ti:Song]\n[ar:One]\n[00:01]a") &&
        !LyricsService.HeaderMatches("Song","One","[ti:Song (Live)]\n[00:01]a") &&
        !LyricsService.HeaderMatches("Song","One","[ar:Other]\n[00:01]a"), "LRC metadata conflicts");
    var third=originalLyrics with { Source="kuwo", Lines=raw.Select(l=>l with { Start=l.Start+TimeSpan.FromMilliseconds(300) }).ToList() };
    var outlier=originalLyrics with { Source="kugou", Lines=raw.Select(l=>l with { Text="replacement"+l.Text }).ToList() };
    Check(LyricsService.ChooseTranscript([(outlier,true),(originalLyrics,true),(third,true)])==originalLyrics,
        "two independent time-aligned sources outweigh one outlier");
    Check(LyricsService.ChooseTranscript([(outlier,true),(originalLyrics,true),(third,false)])==outlier,
        "synthetic timelines do not vote");
    Check(LyricsService.ChooseTranscript([(third,true),(originalLyrics,true)])==third, "tie uses configured priority");
    var chorus=originalLyrics with { Lines=raw.Select(l=>l with {Text="Same repeated chorus"}).ToList() };
    Check(LyricsService.ChooseTranscript([(outlier,true),(chorus,true),(chorus with { Source="kuwo" },true)])==outlier,
        "repeated chorus cannot outvote another source");
    Check(!LyricsService.SameCandidate("Song (feat. Alex)","Artist","Song (feat. Ben)","Artist",0) &&
        LyricsService.SameCandidate("Song (feat. Alex)","Artist","Song ft. Alex","Artist",0), "featured artist comparison");
    Check(!LyricsService.SameCandidate("Song","Artist","Song feat. Alex - Live","Artist",0),
        "guest credit cannot erase version suffix");
    var fake = new FixtureHandler();
    var demo = new LyricsService(new SmtcMediaSessionService(), fake);
    var demoSong = new PlaybackSnapshot("Example","Artist — Example - Single","",default,TimeSpan.FromSeconds(210),true);
    Task<LyricsLookupResult> Lookup(string priority) => demo.GetLyricsAsync(demoSong.Title,demoSong.Artist,
        demoSong.Album,demoSong.Duration, wantTranslation:true, priority:priority);
    var pref = await Lookup("netease|lrclib");
    Check(pref.Lyrics?.Source=="netease", "custom priority beats LRCLIB");
    var pref2 = await Lookup("lrclib");
    Check(pref2.Lyrics?.Source=="lrclib", "priority change invalidates prior match");
    var supplemented=await demo.SupplementAsync(demoSong,pref2.Lyrics!,"",default);
    Check(supplemented.Source=="lrclib" && supplemented.Lines[0].Translation=="中文一", "secondary provider translation lookup");
    var quiet=await demo.GetLyricsAsync("Quiet","Artist","",TimeSpan.FromSeconds(210),priority:"");
    Check(quiet.Instrumental && quiet.Lyrics==null,"explicit instrumental response overrides weak candidates");
    var albumHit=await demo.GetLyricsAsync("AlbumTest","Artist","Original",TimeSpan.FromSeconds(210),priority:"");
    Check(albumHit.Lyrics?.Lines[0].Text=="Album recording", "search replaces wrong album direct hit");
    Check(LyricsService.LooksRomanized("boku wa kimi no sora ni hana ga saku kono yoru wa kimi no tame ni") &&
        !LyricsService.LooksRomanized("You and I are standing by the river and the stars are shining in the sky"),"romanization vs English");
    var mixed = LyricsService.CollapseBilingual([new(default,"sora"),new(default,"そら"),new(default,"天空")]);
    Check(mixed.Count==1 && mixed[0].Text=="そら" && mixed[0].Translation=="天空","same-time phonetic line excluded");
    var split = originalLyrics with { Lines=[raw[0],raw[1],raw[2] with {Text="Third"},new(TimeSpan.FromSeconds(12),"sentence"),raw[3]] };
    var donor = translationLyrics with { Lines=raw.Select((l,i)=>l with {Translation=$"译文{i}"}).ToArray() };
    Check(LyricsService.MergeTranslation(split,donor).Lines[2].Translation=="译文2","split sentence between anchors");
    Check(LyricsService.NeedsTranslations(merged) && LyricsService.MergeTranslation(merged,donor).Lines[2].Translation=="译文2","partial translations filled");
    const string credits="重音テト/原口沙輔/nezunami";
    Check(LyricsService.SameCandidate("Medicine",credits,"Medicine","Sasuke Haraguchi, Kasane Teto",0.4)
        && !LyricsService.SameCandidate("Medicine",credits,"Medicine","Unrelated",0)
        && !LyricsService.SameCandidate("Medicine",credits,"Medicine (Live)",credits,0),"multi-artist credits and edition checks");
    var medicine = await demo.GetLyricsAsync("Medicine",credits+" — Medicine","",TimeSpan.FromSeconds(118),wantTranslation:true,priority:"netease");
    Check(medicine.Lyrics?.Source=="netease" && medicine.Lyrics.Lines[0].Translation=="中文一","second translated album candidate with catalog alias");
    demo.FlushCache();
    var restart = new LyricsService(new());
    var again = await restart.GetLyricsAsync("Medicine",credits+" — Medicine","",TimeSpan.FromSeconds(118),wantTranslation:true,priority:"netease");
    Check(again.Lyrics?.Lines[0].Translation=="中文一","translated lookup after restart");
    restart.CacheKeysChanged += () => changes++;
    restart.ClearCache();
    Check(changes == 3 && restart.CacheCounts(keys) == (0,0), "non-empty clear sends one update");
    Console.WriteLine($"Passed {passed} checks.");
}
finally
{
    Directory.Delete(AppPaths.SettingsDirectory, recursive: true);
}

namespace AppleMusicOverlay.Services
{
    internal sealed class PendingReader : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(new TaskCompletionSource<string?>().Task);
    }

    // Test-only client. No network requests or access to the real settings directory.
    public sealed partial class LyricsService
    {
        internal LyricsService(SmtcMediaSessionService media, HttpMessageHandler handler) : this(media)
        {
            _client = new HttpClient(handler);
        }
    }
    internal sealed class FixtureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var url = request.RequestUri!;
            const string lrc="[00:01.00]First sentence\n[00:20.00]Second sentence\n[01:30.00]Third sentence\n[03:10.00]Last sentence";
            string name=url.Query.Contains("Quiet")?"Quiet":"Example";
            if(url.Query.Contains("AlbumTest")) name="AlbumTest";
            object payload=url.Host switch
            {
                "lrclib.net" when name=="AlbumTest" && url.AbsolutePath.EndsWith("/search") => new[]{
                    new {trackName=name, artistName="Artist",albumName="Original",duration=211,syncedLyrics=lrc.Replace("First sentence","Album recording")}},
                "lrclib.net" when name=="AlbumTest" => new {trackName=name,artistName="Artist",albumName="Collection",duration=210,syncedLyrics=lrc},
                "lrclib.net" => new {trackName=name,artistName="Artist",duration=210, syncedLyrics=lrc,instrumental=name=="Quiet"},
                "music.163.com" when url.Query.Contains("Medicine") => new { code=200,result=new {songs=new[]{81,82}.Select(id=>new {
                    id,name="仮の曲名",tns=new[]{"Medicine"},dt=118000,al=new {name="Medicine"},ar=new[]{new {name="Sasuke Haraguchi"},new {name="Kasane Teto"}}})}},
                "music.163.com" when url.Query.Contains("id=81&") => new {lrc=new {lyric=lrc.Replace("03:10","01:55")}},
                "music.163.com" when url.Query.Contains("id=82&") => new {lrc=new {lyric=lrc.Replace("03:10","01:55")},tlyric=new {lyric="[00:01.00]中文一\n[00:20.00]中文二\n[01:30.00]中文三\n[01:55.00]中文四"}},
                "music.163.com" when url.AbsolutePath.Contains("lyric") => new {lrc=new {lyric=lrc},tlyric=new {lyric="[00:01.00]中文一\n[00:20.00]中文二\n[01:30.00]中文三\n[03:10.00]中文四"}},
                "music.163.com" => new {code=200,result=new {songs=new[]{new {id=5,name,dt=210000,ar=new[]{new {name="Artist"}}}}}},
                _ => new {}
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content= new StringContent(JsonSerializer.Serialize(payload),System.Text.Encoding.UTF8,"application/json") });
        }
    }

    internal static class AppPaths
    {
        public static string SettingsDirectory { get; } = Directory.CreateTempSubdirectory("MusicFloatTests-").FullName;
        public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");
    }
}



