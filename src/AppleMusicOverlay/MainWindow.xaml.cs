using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;
using Forms = System.Windows.Forms;

namespace AppleMusicOverlay;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly OverlaySettingsService _settingsService = new();
    private OverlaySettings _settings;
    private OverlaySettings _input;
    private readonly Views.LyricColors _colors = new();
    private Views.LyricColor? _sampling;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly SmtcMediaSessionService _mediaService = new();
    private readonly Lazy<LyricsService> _lyrics;
    private readonly Lazy<PlaylistCacheService> _playlist;
    private LyricsService _lyricsService => _lyrics.Value;
    private PlaylistCacheService _playlistCache => _playlist.Value;
    private readonly AppleMusicControls _controls = new();
    private readonly StartupPlaybackRecoveryService _startupPlaybackRecoveryService;
    private CancellationTokenSource? _recoveryCancellation;
<<<<<<< HEAD
    private CancellationTokenSource? _playlistScanCancellation;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
    private readonly TrayIconService _trayIconService;
    private Views.LyricsWindow? _lyricsWindow;
    private Views.ShortcutButton? _capturingBox;
    private bool _isExiting;
    private bool _isLoadingSettings;
    private bool _startupInitialized;
    private string _startupRegistrationWarning = string.Empty;
    private string _hotkeyRegistrationWarning = string.Empty;
    private string _statusText = "快捷键已加载。";

    public event PropertyChangedEventHandler? PropertyChanged;
    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; OnPropertyChanged(); }
    }

    public MainWindow(OverlaySettings? settings = null)
    {
        _settings = settings ?? _settingsService.Load();
        NormalizeSettings(_settings);
        _input = _settings with { };
        _lyrics = new(() =>
        {
            var service = new LyricsService(_mediaService);
            service.CacheKeysChanged += CacheKeysChanged;
            return service;
        });
        _playlist = new(() =>
        {
            var cache = new PlaylistCacheService(_lyricsService);
            cache.LoadLastScanned();
            return cache;
        });
        _startupPlaybackRecoveryService = new StartupPlaybackRecoveryService();
        // Initial XAML values raise events before the controls have loaded.
        _isLoadingSettings = true;
        try
        {
            DataContext = this;
            InitializeComponent();
            ColorChoices.ItemsSource = new[] { _colors.Current, _colors.Next, _colors.Translation };
            AttachComboBoxPlacementHandlers(this);
            LoadSettingsToUi();
            UpdateVersionText();
        }
        finally
        {
            _isLoadingSettings = false;
        }
        _hotkeyService = new GlobalHotkeyService(this);
        _hotkeyService.ActionRequested += HotkeyService_ActionRequested;
        _controls.Failed += message =>
        {
            if (!_isExiting) Dispatcher.BeginInvoke(new Action(() => StatusText = message));
        };
<<<<<<< HEAD
        _controls.Recovered += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isExiting && StatusText.StartsWith("快捷键执行失败：", StringComparison.Ordinal))
                StatusText = "快捷键已恢复。";
        }));
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        _trayIconService = new TrayIconService(this, ShowSettings, () => RequestApplicationExit());
        Loaded += MainWindow_Loaded;
        IsVisibleChanged += (_, _) => RefreshPlaylistCacheInfo();
        StateChanged += (_, _) => { UpdateMaximizeButtonGlyph(); RefreshPlaylistCacheInfo(); };
        UpdateMaximizeButtonGlyph();
    }

    /// <summary>Remove the text caret/selection when the user clicks an unused part of the settings window.</summary>
    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_sampling is { } target)
        {
            e.Handled = true;
            ReleaseMouseCapture();
            if (e.ChangedButton != MouseButton.Left) return;
            if (ScreenColor.Read() is not Color color)
            {
                StatusText = "无法读取该像素，请重新取色。";
                return;
            }
            target.Brush.Color = color;
            target.Store(_input);
            StatusText = $"{target.Label}已取色。";
            CommitSettings();
            return;
        }
        if (Keyboard.FocusedElement is not (TextBoxBase or Views.ShortcutButton)) return;

        DependencyObject? node = e.OriginalSource as DependencyObject;
        while (node is not null && node != this)
        {
            // Keep normal interaction with inputs and clickable controls unchanged. A click on
            // the blank card/page background should dismiss keyboard focus from the TextBox.
            if (node is TextBoxBase or ComboBox or ButtonBase or ScrollBar)
                return;
            node = GetParentForFocusDismissal(node);
        }
        Keyboard.ClearFocus();
    }

    private static DependencyObject? GetParentForFocusDismissal(DependencyObject child)
    {
        if (child is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(child);
        if (child is FrameworkContentElement frameworkContent)
            return frameworkContent.Parent;
        if (child is ContentElement content)
            return ContentOperations.GetParent(content);
        return LogicalTreeHelper.GetParent(child);
    }

    private void AttachComboBoxPlacementHandlers(DependencyObject root)
    {
        if (root is ComboBox comboBox)
        {
            // Configure placement before WPF opens the Popup. DropDownOpened alone is too late
            // on some DPI/scaling combinations: the popup is already clipped before it can move.
            comboBox.PreviewMouseDown += ComboBox_PreviewMouseDown;
            comboBox.PreviewKeyDown += ComboBox_PreviewKeyDown;
            comboBox.DropDownOpened += ComboBox_DropDownOpened;
        }

        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dependencyChild)
                AttachComboBoxPlacementHandlers(dependencyChild);
        }
    }

    private void ComboBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ComboBox comboBox && !comboBox.IsDropDownOpen)
            ConfigureComboBoxPopup(comboBox);
    }

    private void ComboBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ComboBox comboBox || comboBox.IsDropDownOpen) return;
        bool opensDropDown = e.Key is Key.F4 or Key.Space or Key.Enter
            || (e.Key == Key.Down && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
        if (opensDropDown) ConfigureComboBoxPopup(comboBox);
    }

    private void PageWheel(object sender, MouseWheelEventArgs e) => ScrollPage(sender, e);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ScrollViewer, WheelState> WheelStates = new();
    private sealed class WheelState
    {
        public double Pending;
        public bool Scheduled;
    }

    internal static void ScrollPage(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer page || e.Handled) return;
        ScrollViewer target = page;
        for (var node = e.OriginalSource as DependencyObject; node != null && node != page;
            node = GetParentForFocusDismissal(node))
        {
            if (node is ComboBox { IsDropDownOpen: true } or ComboBoxItem) return;
            if (node is ScrollViewer inner && inner.ScrollableHeight > 0 &&
                (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
            {
                target = inner;
                break;
            }
        }
        // Consume the preview so a closed ComboBox never changes selection on scroll.
        e.Handled = true;
        if (target.ScrollableHeight <= 0 || e.Delta == 0) return;
        var state = WheelStates.GetOrCreateValue(target);
        // Preserve fractional wheel deltas from precision touchpads. Apply at most one
        // offset per frame rather than one full WPF scroll step per input packet.
        double delta = -e.Delta * (24.0 / Mouse.MouseWheelDeltaForOneLine);
        if (delta * state.Pending < 0) state.Pending = 0;
        state.Pending = Math.Clamp(state.Pending + delta, -48, 48);
        if (state.Scheduled) return;
        state.Scheduled = true;
        target.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() => FlushWheel(target)));
    }

    internal static void FlushWheel(ScrollViewer target)
    {
        if (!WheelStates.TryGetValue(target, out var state) || !state.Scheduled) return;
        state.Scheduled = false;
        double offset = Math.Clamp(target.VerticalOffset + state.Pending, 0, target.ScrollableHeight);
        state.Pending = 0;
        target.ScrollToVerticalOffset(offset);
    }

    private void ComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        // PreviewMouseDown / PreviewKeyDown prepare placement before the native popup opens.
        // Only apply a fallback here if an unusual opening path skipped those preview events;
        // changing placement after the popup is visible can itself cause clipping.
        if (sender is ComboBox comboBox
            && comboBox.Template.FindName("PART_Popup", comboBox) is Popup popup
            && popup.Placement != PlacementMode.Custom)
        {
            ConfigureComboBoxPopup(comboBox);
        }
    }

    /// <summary>
    /// Positions the drop-down against the monitor work area before it opens. The menu height
    /// is constrained to the room on the chosen side, and the popup callback chooses above or
    /// below using the actual measured popup height. This avoids relying on a post-open move,
    /// which was too late when the Lyrics controls were near the bottom edge of the window.
    /// </summary>
    private void ConfigureComboBoxPopup(ComboBox comboBox)
    {
        if (comboBox.Template.FindName("PART_Popup", comboBox) is not Popup popup)
            return;

        const double gap = 6;
        const double maxMenuHeight = 230;
        const double borderAllowance = 4;

        var spaces = GetComboBoxPopupSpace(comboBox);
        // Estimate the natural menu height to avoid opening upward for small lists that fit below.
        double estimatedHeight = Math.Min(maxMenuHeight, Math.Max(44, comboBox.Items.Count * 37.0 + 14));
        bool placeAbove = spaces.Below < estimatedHeight + gap && spaces.Above > spaces.Below;
        if (spaces.Below >= estimatedHeight + gap)
            placeAbove = false;
        else if (spaces.Above >= estimatedHeight + gap)
            placeAbove = true;

        double available = Math.Max(18, (placeAbove ? spaces.Above : spaces.Below) - gap - borderAllowance);
        double maxHeight = Math.Min(maxMenuHeight, available);
        comboBox.MaxDropDownHeight = maxHeight;
        popup.PlacementTarget = comboBox;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;
        popup.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
        {
            var currentSpaces = GetComboBoxPopupSpace(comboBox);
            bool shouldPlaceAbove;
            if (currentSpaces.Below >= popupSize.Height + gap)
                shouldPlaceAbove = false;
            else if (currentSpaces.Above >= popupSize.Height + gap)
                shouldPlaceAbove = true;
            else
                shouldPlaceAbove = currentSpaces.Above > currentSpaces.Below;

            var position = shouldPlaceAbove
                ? new Point(0, -popupSize.Height - gap)
                : new Point(0, targetSize.Height + gap);
            return new[] { new CustomPopupPlacement(position, PopupPrimaryAxis.Vertical) };
        };
        popup.Placement = PlacementMode.Custom;

        if (popup.Child is FrameworkElement popupContent)
        {
            popupContent.MaxHeight = maxHeight;
            if (popupContent is Border border && border.Child is ScrollViewer scrollViewer)
            {
                scrollViewer.MaxHeight = Math.Max(12, maxHeight - border.Padding.Top - border.Padding.Bottom - 2);
                scrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            }
        }
    }

    /// <summary>Returns the DIP distance from a ComboBox to the monitor's top and bottom work-area edges.</summary>
    private static (double Above, double Below) GetComboBoxPopupSpace(ComboBox comboBox)
    {
        try
        {
            Point screenPoint = comboBox.PointToScreen(new Point(0, 0));
            var screen = Forms.Screen.FromPoint(new System.Drawing.Point(
                (int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y)));
            var workArea = screen.WorkingArea;
            double dpiScaleY = Math.Max(0.5, VisualTreeHelper.GetDpi(comboBox).DpiScaleY);
            double targetBottom = screenPoint.Y + comboBox.ActualHeight * dpiScaleY;
            double above = (screenPoint.Y - workArea.Top) / dpiScaleY;
            double below = (workArea.Bottom - targetBottom) / dpiScaleY;
            return (Math.Max(0, above), Math.Max(0, below));
        }
        catch
        {
            // Keep a usable default if the control is not connected to a presentation source yet.
            return (1000, 1000);
        }
    }

    /// <summary>Validate persisted values before either the UI or services use them.</summary>
    private static void NormalizeSettings(OverlaySettings settings)
    {
        settings.KeyboardPrevious ??= "Ctrl+Shift+Left";
        settings.KeyboardNext ??= "Ctrl+Shift+Right";
        settings.KeyboardToggle ??= "Ctrl+Shift+Space";
        settings.KeyboardVolumeUp ??= "Ctrl+Shift+Up";
        settings.KeyboardVolumeDown ??= "Ctrl+Shift+Down";

        settings.LyricsFontSize = !double.IsFinite(settings.LyricsFontSize) ? 26 : Math.Clamp(settings.LyricsFontSize, 10, 120);
        settings.LyricsTranslationFontSize = OverlaySettings.NormalizeTranslationSize(settings.LyricsTranslationFontSize);
        settings.LyricsOpacity = LyricStyle.ClampOpacity(settings.LyricsOpacity);
        settings.LyricsColor = LyricStyle.Normalize(settings.LyricsColor);
        settings.LyricsCurrentColor = LyricStyle.Normalize(settings.LyricsCurrentColor);
        settings.LyricsNextColor = LyricStyle.Normalize(settings.LyricsNextColor);
        settings.LyricsHorizontalTranslationLayout = settings.LyricsHorizontalTranslationLayout is "LeftLarge" or "RightLarge" or "Diagonal" ? settings.LyricsHorizontalTranslationLayout : "BottomRightSmall";
        settings.LyricsOffsetMilliseconds = Math.Clamp(settings.LyricsOffsetMilliseconds, -5000, 5000);
        settings.LyricsAlignment = settings.LyricsAlignment is "Left" or "Right" ? settings.LyricsAlignment : "Center";
        settings.LyricsOrientation = settings.LyricsOrientation == "Vertical" ? "Vertical" : "Horizontal";
        settings.LyricsVerticalAlignment = settings.LyricsVerticalAlignment is "Top" or "Bottom" ? settings.LyricsVerticalAlignment : "Center";
        settings.LyricsVerticalAnchor = settings.LyricsVerticalAnchor is "Left" or "Right" ? settings.LyricsVerticalAnchor : "Center";
        var order = LyricsService.Order(settings.LyricsPriority);
        settings.LyricsPriority = order.SequenceEqual(LyricsService.AllProviderNames) ? "" : string.Join('|', order);
        settings.LyricsWordVerticalLayout = settings.LyricsWordVerticalLayout is "Rotate90" or "Diagonal" or "RightAligned" ? settings.LyricsWordVerticalLayout : "RightStacked";
        settings.LyricsNonWordVerticalLayout = settings.LyricsNonWordVerticalLayout is "RightStacked" or "RightAligned" ? settings.LyricsNonWordVerticalLayout : "Diagonal";
        settings.LyricsNextLineMode = settings.LyricsNextLineMode is "Hidden" or "Translation" ? settings.LyricsNextLineMode : "NextLine";
        settings.LyricsVerticalTranslationLayout = settings.LyricsVerticalTranslationLayout is "LeftVertical" or "RightVertical" ? settings.LyricsVerticalTranslationLayout : "BottomSmall";
        settings.LyricsWindowWidth = double.IsFinite(settings.LyricsWindowWidth) ? Math.Clamp(settings.LyricsWindowWidth, 180, 3000) : 620;
        settings.LyricsWindowHeight = double.IsFinite(settings.LyricsWindowHeight) ? Math.Clamp(settings.LyricsWindowHeight, 70, 2000) : 180;
        if (settings.LyricsWindowLeft is double left && !double.IsFinite(left)) settings.LyricsWindowLeft = null;
        if (settings.LyricsWindowTop is double top && !double.IsFinite(top)) settings.LyricsWindowTop = null;
    }

    /// <summary>
    /// Runs the startup work and tells the caller whether the settings window should be shown.
    /// When the app has to start hidden the window is never shown, so it cannot flash first.
    /// </summary>
    public bool PrepareStartup()
    {
        RunStartupInitialization();
        bool startHidden = _settings.HideWindowOnStartup && _trayIconService.IsIconAvailable;
        if (!startHidden) return true;

        // Create the handle without showing the window: hotkeys, the tray icon and the lyric
        // window all need a live HWND, but nothing needs the window to be visible.
        try { new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle(); }
        catch (Exception ex) { CrashLog.Write(ex, "PrepareStartup:EnsureHandle"); return true; }
        return false;
    }

    private void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        // App decides up front whether to show the window (hidden starts never get here), so a
        // loaded window is always the one the user is looking at; never hide it again here or
        // the tray's "打开设置" would immediately disappear.
        RunStartupInitialization();

    }

    private void RunStartupInitialization()
    {
        if (_startupInitialized) return;
        _startupInitialized = true;

        // Keep the actual Windows startup registration in sync with the persisted setting. The
        // comparison skips the registry work (and keeps a manual Windows "disabled" state only as
        // long as it matches) unless the registration is missing, stale or out of sync.
        if (_settings.StartWithWindows != StartupService.IsEnabled)
        {
            bool startupRegistrationOk = StartupService.TrySetEnabled(_settings.StartWithWindows, out string? startupError);
            _startupRegistrationWarning = startupRegistrationOk
                ? startupError ?? string.Empty
                : $"开机启动同步失败：{startupError}";
            if (!startupRegistrationOk)
                CrashLog.Write(new InvalidOperationException(_startupRegistrationWarning), "Startup:SynchronizeOnLaunch");
        }

        RegisterHotkeys(_settings);
        if (_settings.LyricsEnabled) _ = StartLyricsAsync();
        if (_settings.HideWindowOnStartup && !_trayIconService.IsIconAvailable)
            StatusText = "托盘暂不可用，设置窗口将保持可见。";
        if (_settings.HideWindowOnStartup) ShowTrayHintIfNeeded();
        if (_settings.StartupPlaybackRecovery && !Environment.GetCommandLineArgs().Contains("--skip-autoplay"))
            _ = RunRecoveryAsync(manual: false);
        if (!string.IsNullOrWhiteSpace(_startupRegistrationWarning))
            StatusText = _startupRegistrationWarning;
    }

    private void LoadSettingsToUi()
    {
        PreviousBox.Text = _input.KeyboardPrevious;
        NextBox.Text = _input.KeyboardNext;
        ToggleBox.Text = _input.KeyboardToggle;
        VolumeUpBox.Text = _input.KeyboardVolumeUp;
        VolumeDownBox.Text = _input.KeyboardVolumeDown;
        CloseToTrayCheckBox.IsChecked = _input.CloseToTray;
        HideOnStartupCheckBox.IsChecked = _input.HideWindowOnStartup;
        StartWithWindowsCheckBox.IsChecked = _input.StartWithWindows;
        StartupPlaybackRecoveryCheckBox.IsChecked = _input.StartupPlaybackRecovery;
        AllowQueueFallbackCheckBox.IsChecked = _input.AllowQueueFallback;
<<<<<<< HEAD
        QueueTimeoutBox.Text = _input.QueueTimeoutSeconds.ToString();
        PlaylistTimeoutBox.Text = _input.PlaylistTimeoutSeconds.ToString();
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        LyricsEnabledCheckBox.IsChecked = _input.LyricsEnabled;
        LyricsBackgroundCheckBox.IsChecked = _input.LyricsBackgroundEnabled;
        RefreshOrder(string.IsNullOrEmpty(_input.LyricsPriority) ? 0 : 1);
        SidePaddingBox.Text = _input.LyricsSidePadding.ToString();
        ColumnGapBox.Text = _input.LyricsColumnGap.ToString();
        LyricsFontSizeBox.Text = _input.LyricsFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        LyricsTranslationFontSizeBox.Text = _input.LyricsTranslationFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        _colors.Load(_input);
        LyricsHorizontalTranslationLayoutBox.SelectedValue = _input.LyricsHorizontalTranslationLayout;
        LyricsAlignmentBox.SelectedValue = _input.LyricsAlignment;
        LyricsOrientationBox.SelectedValue = _input.LyricsOrientation;
        LyricsVerticalAlignmentBox.SelectedValue = _input.LyricsVerticalAlignment;
        LyricsOffsetBox.Text = _input.LyricsOffsetMilliseconds.ToString();
        LyricsVerticalAnchorBox.SelectedValue = _input.LyricsVerticalAnchor;
        LyricsWordVerticalLayoutBox.SelectedValue = _input.LyricsWordVerticalLayout;
        LyricsNonWordVerticalLayoutBox.SelectedValue = _input.LyricsNonWordVerticalLayout;
        LyricsNextLineModeBox.SelectedValue = _input.LyricsNextLineMode;
        LyricsVerticalTranslationLayoutBox.SelectedValue = _input.LyricsVerticalTranslationLayout;
        LyricsTranslationCheckBox.IsChecked = _input.LyricsTranslationEnabled;
        UpdateLyricsOptions();
    }

    private void RefreshOrder(int selected)
    {
        var names = LyricsService.Order(_input.LyricsPriority).Select(LyricsService.DisplayName).ToArray();
        PrioritySummary.Text = string.Join("  →  ", names);
        // The shared ComboBox template displays SelectedItem.Content.
        if (PrioritySource.Items.Count == 0)
        {
            PrioritySource.Items.Add(new ComboBoxItem { Content = "默认优先级" });
            foreach (var _ in names) PrioritySource.Items.Add(new ComboBoxItem());
        }
        for (int i = 0; i < names.Length; i++)
            ((ComboBoxItem)PrioritySource.Items[i + 1]).Content = $"{i + 1}.  {names[i]}";
        PrioritySource.SelectedIndex = selected;
        UpdatePriorityButtons();
    }

    private void UpdatePriorityButtons()
    {
        int index = PrioritySource.SelectedIndex;
        PriorityUp.IsEnabled = index > 1;
        PriorityDown.IsEnabled = index > 0 && index < PrioritySource.Items.Count - 1;
    }

    private void PrioritySourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingSettings) return;
        UpdatePriorityButtons();
        if (PrioritySource.SelectedIndex != 0 || string.IsNullOrEmpty(_input.LyricsPriority)) return;
        _input.LyricsPriority = "";
        RefreshOrder(0);
        CommitSettings(lyrics: true);
    }

    private void ChangePriority(object sender, RoutedEventArgs e)
    {
        int delta = int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
        string[] order = LyricsService.Order(_input.LyricsPriority);
        int i = PrioritySource.SelectedIndex - 1;
        if (i < 0 || i + delta < 0 || i + delta >= order.Length) return;
        (order[i], order[i + delta]) = (order[i + delta], order[i]);
        _input.LyricsPriority = order.SequenceEqual(LyricsService.AllProviderNames)
            ? "" : string.Join('|', order);
        RefreshOrder(i + delta + 1);
        CommitSettings(lyrics: true);
    }

    private void UpdateLyricsOptions()
    {
        bool enabled = _input.LyricsOrientation == "Vertical";
        HorizontalOptions.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        VerticalOptions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LyricsHorizontalTranslationLayoutBox.Visibility = HorizontalOptions.Visibility;
        LyricsVerticalTranslationLayoutBox.Visibility = VerticalOptions.Visibility;
        LyricsHorizontalTranslationLayoutBox.IsEnabled = _input.LyricsTranslationEnabled;
        LyricsVerticalTranslationLayoutBox.IsEnabled = _input.LyricsTranslationEnabled;
        bool diagonal = _input.LyricsWordVerticalLayout == "Diagonal" ||
                        _input.LyricsNonWordVerticalLayout == "Diagonal";
        ColumnGapBox.IsEnabled = (diagonal && _input.LyricsNextLineMode != "Hidden") ||
            (_input.LyricsTranslationEnabled && _input.LyricsVerticalTranslationLayout != "BottomSmall");
    }

    private void ResetTranslationSize_Click(object sender, RoutedEventArgs e) =>
        LyricsTranslationFontSizeBox.Text = OverlaySettings.DefaultTranslationSize.ToString(CultureInfo.CurrentCulture);

    private void BeginHotkeyCapture(object sender, RoutedEventArgs e)
    {
        if (sender is not Views.ShortcutButton box || _capturingBox == box) return;

        // Windows consumes registered global hotkey chords before WPF can capture them.
        // Temporarily unregister all shortcuts while recording a new binding.
        if (!box.IsKeyboardFocused && !box.Focus()) return;
        _hotkeyService.Clear();
        _capturingBox = box;
        box.Recording = true;
        StatusText = "按下组合键即可保存，按 Esc 取消录入。";
        e.Handled = true;
    }

    private void EndHotkeyCapture()
    {
        if (_capturingBox != null) _capturingBox.Recording = false;
        _capturingBox = null;
        if (!_isExiting) RegisterHotkeys(_settings);
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Views.ShortcutButton box || _capturingBox != box) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            box.Text = GetSettingValue((string)box.Tag);
            EndHotkeyCapture();
            StatusText = "已取消快捷键设置。";
            e.Handled = true;
            return;
        }

        // Modifier keys are only part of the chord; wait for the main key.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        ModifierKeys modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.None)
        {
            StatusText = "请先按住 Ctrl、Alt、Shift 或 Win，再按主按键。";
            e.Handled = true;
            return;
        }

        string mainKey = FormatKey(key);
        if (string.IsNullOrWhiteSpace(mainKey))
        {
            e.Handled = true;
            return;
        }

        string hotkey = FormatHotkey(modifiers, mainKey);
        SaveHotkey((string)box.Tag, hotkey);
        e.Handled = true;
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Views.ShortcutButton box || _capturingBox != box) return;

        box.Text = GetSettingValue((string)box.Tag);
        EndHotkeyCapture();
        StatusText = "快捷键设置已取消。";
    }

    private void NavigationTabs_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingBox != null || e.Key is not (Key.Up or Key.Down)) return;
        if (sender is not TabControl tabs) return;

        // Keep Up/Down available for scrolling within page content. Only suppress
        // vertical selection changes when focus is on one of the left navigation tabs.
        for (int i = 0; i < tabs.Items.Count; i++)
        {
            if (tabs.ItemContainerGenerator.ContainerFromIndex(i) is TabItem item
                && item.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                return;
            }
        }
    }

    private void DeleteHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (_capturingBox is not null) EndHotkeyCapture();
        SaveHotkey((string)button.Tag, string.Empty);
    }

    private void SaveHotkey(string tag, string hotkey)
    {
        var action = ParseAction(tag);
        var result = KeyboardHotkeyBindingManager.Apply(_input, action, hotkey);
        StatusText = result.Message;
        if (!result.Success) return;
        if (_capturingBox != null) _capturingBox.Recording = false;
        _capturingBox = null;
        SetBoxText(tag, hotkey);
        CommitSettings(hotkey: action);
    }

    private bool RegisterHotkeys(OverlaySettings settings, AppAction? requiredAction = null)
    {
        var hotkeys = KeyboardHotkeyBindingManager.CreateSnapshot(settings);
        try
        {
            _hotkeyService.Clear();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Hotkeys:ClearBeforeRegister");
            _hotkeyRegistrationWarning = "无法重置现有快捷键，因此本次快捷键更改未生效。";
            if (_capturingBox is null) StatusText = _hotkeyRegistrationWarning;
            return false;
        }

        _hotkeyRegistrationWarning = string.Empty;
        var failedActions = new List<AppAction>();
        var registeredCombinations = new HashSet<HotkeyDefinition>();

        foreach ((AppAction action, string hotkeyText) in hotkeys)
        {
            if (string.IsNullOrWhiteSpace(hotkeyText)) continue;

            // Settings from older versions or a hand-edited JSON file may contain the same
            // chord under different spellings (for example, "Ctrl+Esc" and "Control+Escape").
            // The low-level volume hook can accept both, but then only the first action fires.
            if (!HotkeyParser.TryParse(hotkeyText, out HotkeyDefinition parsed) || registeredCombinations.Contains(parsed))
            {
                failedActions.Add(action);
                continue;
            }

            bool registered;
            try
            {
                registered = _hotkeyService.Register(action, hotkeyText);
            }
            catch (Exception ex)
            {
                CrashLog.Write(ex, $"Hotkeys:Register:{action}");
                registered = false;
            }

            if (registered) registeredCombinations.Add(parsed);
            else failedActions.Add(action);
        }

        if (failedActions.Count > 0 && _capturingBox == null)
        {
            _hotkeyRegistrationWarning = "部分快捷键未能注册或与其他快捷键重复：" +
                                         string.Join("、", failedActions.Distinct().Select(GetActionLabel)) +
                                         "。其余功能已应用；请更换冲突的快捷键。";
            StatusText = _hotkeyRegistrationWarning;
        }

        return !requiredAction.HasValue || !failedActions.Contains(requiredAction.Value);
    }

    private static string GetActionLabel(AppAction action) => KeyboardHotkeyBindingManager.GetUiLabel(action);

    private void HotkeyService_ActionRequested(object? sender, AppAction action)
    {
        // The volume hook runs on its own thread. Only enqueue here.
        if (_capturingBox is null && !_isExiting) _controls.Enqueue(action);
    }

    private void UpdateVersionText()
    {
        // Showing the executable build time makes it obvious which binary is running.
        string buildTime = "-";
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                buildTime = System.IO.File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm");
        }
        catch { }
<<<<<<< HEAD
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} · 构建 {buildTime} · {Environment.OSVersion.Version}";
=======
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(2)} · 构建 {buildTime} · {Environment.OSVersion.Version}";
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
    }

    /// <summary>
    /// When the app starts hidden the tray icon is the only entry point, and Windows 10/11
    /// keeps new icons in the "hidden icons" overflow by default. Explain this once.
    /// </summary>
    private void ShowTrayHintIfNeeded()
    {
        if (_settings.TrayHintShown || !_trayIconService.IsIconAvailable) return;
        if (!_trayIconService.TryShowBalloon("MusicFloat 正在后台运行", "点击托盘图标打开设置，右键可退出。")) return;
        _settings.TrayHintShown = true;
        // The hint is cosmetic: a failed save must not break startup.
        try
        {
            _settingsService.Save(_settings);
            _input = _settings with { };
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Hint");
        }
    }

    private async Task StartLyricsAsync()
    {
        try
        {
            // Parse the cache off the dispatcher while the main window is opening.
            await Task.Run(() => _lyrics.Value);
            if (!_isExiting && _settings.LyricsEnabled) ShowLyricsWindow();
        }
        catch (Exception ex) { CrashLog.Write(ex, "Lyrics:Startup"); }
    }

    private void ShowLyricsWindow()
    {
        if (_lyricsWindow is { IsVisible: true }) return;
        _lyricsWindow = new Views.LyricsWindow(_lyricsService, _settings, _colors, ShowSettings, () => RequestApplicationExit());
        _lyricsWindow.SourceChanged += source => LyricsSourceText.Text = source;
        _lyricsWindow.Closed += (_, _) =>
        {
            _lyricsWindow = null;
            LyricsSourceText.Text = "启用悬浮歌词后显示当前来源。";
        };
        _lyricsWindow.Show();
    }

    private void TimeoutBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Keyboard.ClearFocus();
    }

    private void TimeoutBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isLoadingSettings || _isExiting || sender is not TextBox box) return;
        bool queue = box == QueueTimeoutBox;
        if (int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
            && seconds is >= 1 and <= OverlaySettings.MaxTimeout)
        {
            if (queue) _input.QueueTimeoutSeconds = seconds;
            else _input.PlaylistTimeoutSeconds = seconds;
            CommitSettings();
        }
        else StatusText = $"超时请输入 1–{OverlaySettings.MaxTimeout} 的整数，已保留原值。";
        box.Text = (queue ? _settings.QueueTimeoutSeconds : _settings.PlaylistTimeoutSeconds).ToString();
    }

    private void BooleanSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings || sender is not CheckBox box || box.Tag is not string setting) return;
        bool value = box.IsChecked == true;
        switch (setting)
        {
            case nameof(OverlaySettings.LyricsEnabled): _input.LyricsEnabled = value; break;
            case nameof(OverlaySettings.CloseToTray): _input.CloseToTray = value; break;
            case nameof(OverlaySettings.HideWindowOnStartup): _input.HideWindowOnStartup = value; break;
            case nameof(OverlaySettings.StartWithWindows): _input.StartWithWindows = value; break;
            case nameof(OverlaySettings.AllowQueueFallback):
                _input.AllowQueueFallback = value;
                break;
            case nameof(OverlaySettings.StartupPlaybackRecovery): _input.StartupPlaybackRecovery = value; break;
            default: return;
        }
        CommitSettings();
    }

    private void LyricsRetry_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.LyricsEnabled)
        {
            LyricsActionStatusText.Text = "请先在「悬浮歌词」页启用桌面显示，再重新查找歌词。";
            return;
        }

        if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
        _lyricsWindow?.RequestManualReload();
        LyricsActionStatusText.Text = "已请求重新查找当前歌曲的歌词。";
    }

    private async void BlockWrongLyrics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PlaybackSnapshot? playback = await _mediaService.GetCurrentPlaybackAsync();
            if (playback is null || string.IsNullOrWhiteSpace(playback.Title))
            {
                LyricsActionStatusText.Text = "没有正在播放的歌曲，先播放再点。";
                return;
            }

            string? source = _lyricsWindow?.SourceFor(playback);
            if (string.IsNullOrWhiteSpace(source))
            {
                LyricsActionStatusText.Text = "当前歌曲暂无来源信息。若正在使用旧版缓存，请先点“重新查找歌词”。";
                return;
            }

            bool exhausted = _lyricsService.BlockSource(playback.Title, playback.Artist, source);
            if (_settings.LyricsEnabled)
            {
                if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
                _lyricsWindow?.RequestManualReload();
            }

            LyricsActionStatusText.Text = exhausted
                ? $"「{source}」是这首歌的最后一个来源：{playback.Title} 以后不再显示歌词（已加入「无需歌词的歌曲」）。"
                : $"已排除来源「{source}」，正在换下一个来源查找这首歌。";
            RefreshSuppressedList();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:Block");
            LyricsActionStatusText.Text = "标记失败：" + ex.Message;
        }
    }

    private void ClearBlockedLyrics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _lyricsService.ClearBlocked();
            LyricsActionStatusText.Text = "已清除全部「歌词不对」标记，这些歌会恢复正常查找。";
            RefreshSuppressedList();
            if (_settings.LyricsEnabled)
            {
                if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
                _lyricsWindow?.RequestManualReload();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockClear");
            LyricsActionStatusText.Text = "清除失败：" + ex.Message;
        }
    }

    /// <summary>Updates the counter next to the "view list" button; the list itself is its own window.</summary>
    private void RefreshSuppressedList()
    {
        try
        {
            IReadOnlyDictionary<string, IReadOnlyList<string>> map = _lyricsService.GetRejectedMap();
            int suppressed = map.Count(pair => pair.Value.Count >= LyricsService.AllProviderNames.Length);
            SuppressedCountText.Text = map.Count == 0
                ? "暂无标记"
                : $"已标记 {map.Count} 首，其中 {suppressed} 首已排除全部来源";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockList");
        }
    }

    private void ShowSuppressed_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = new Views.SuppressedLyricsWindow(_lyricsService) { Owner = this };
            window.Changed += RefreshSuppressedList;
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockListWindow");
            LyricsActionStatusText.Text = "无法打开列表：" + ex.Message;
        }
    }

    private void ClearLyricsCache_Click(object sender, RoutedEventArgs e)
    {
        _lyricsService.ClearCache();
        if (_settings.LyricsEnabled)
        {
            if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
            _lyricsWindow?.RequestManualReload();
            LyricsActionStatusText.Text = "歌词缓存已清除，正在重新查找当前歌曲的歌词。";
        }
        else
        {
            LyricsActionStatusText.Text = "歌词缓存已清除。启用悬浮歌词后即可重新查找。";
        }
    }

    private void SetPlaylistBusy(bool busy)
    {
        PlaylistScanButton.IsEnabled = PlaylistMusicScanButton.IsEnabled =
            PlaylistDownloadButton.IsEnabled = PlaylistPruneButton.IsEnabled = !busy;
        LyricsCacheClearButton.IsEnabled = !busy;
        if (!busy) RefreshPlaylistCacheInfo();
    }

    private async void PlaylistMusicScan_Click(object sender, RoutedEventArgs e)
    {
<<<<<<< HEAD
        using var cancellation = new CancellationTokenSource();
        _playlistScanCancellation = cancellation;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        SetPlaylistBusy(true);
        PlaylistStatusText.Text = "正在读取 Apple Music 当前播放列表（列表会自动滚动，读完回到顶部）……";
        var progress = new Progress<string>(text => PlaylistStatusText.Text = text);
        try
        {
            var scanner = new AppleMusicWindowService();
<<<<<<< HEAD
            IReadOnlyList<PlaylistTrack> tracks = await scanner.ReadPlaylistAsync(progress,
                cancellation.Token, _settings.PlaylistTimeoutSeconds);
            cancellation.Token.ThrowIfCancellationRequested();
=======
            IReadOnlyList<PlaylistTrack> tracks = await scanner.ReadPlaylistAsync(progress, CancellationToken.None);
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
            if (tracks.Count == 0)
            {
                PlaylistStatusText.Text = "没有读到歌曲列表。请先在 Apple Music 里打开「播放列表」并停留在歌单页，然后重试。";
            }
            else
            {
                _playlistCache.SetScanned(tracks);
                PlaylistStatusText.Text = $"已从 Apple Music 读取 {_playlistCache.LastScanned.Count} 首：{string.Join("、", tracks.Take(5).Select(track => track.Title))}"
                    + (tracks.Count > 5 ? " …" : string.Empty);
            }
        }
<<<<<<< HEAD
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (TimeoutException ex)
        {
            PlaylistStatusText.Text = ex.Message;
        }
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:MusicScan");
            PlaylistStatusText.Text = "读取失败：" + ex.Message;
        }
        finally
        {
<<<<<<< HEAD
            _playlistScanCancellation = null;
            if (!_isExiting) SetPlaylistBusy(false);
=======
            SetPlaylistBusy(false);
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        }
    }

    private void CacheTabSelected(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings || !ReferenceEquals(sender, e.OriginalSource) || CacheTab?.IsSelected != true) return;
        RefreshPlaylistCacheInfo();
        RefreshSuppressedList();
    }

    private int _cacheInfoDirty = 1;
    private IReadOnlyList<PlaylistTrack>? _countedPlaylist;
    private HashSet<string> _playlistKeys = new(StringComparer.Ordinal);

    // Coalesce notifications from playback and background downloads. A hidden or busy
    // page stays dirty until it becomes visible or the batch finishes.
    private void CacheKeysChanged()
    {
        if (Interlocked.Exchange(ref _cacheInfoDirty, 1) != 0 || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(RefreshPlaylistCacheInfo));
    }

    private void RefreshPlaylistCacheInfo()
    {
        if (_isLoadingSettings || _isExiting || !IsVisible || WindowState == WindowState.Minimized ||
            CacheTab?.IsSelected != true || !PlaylistScanButton.IsEnabled) return;
        try
        {
            var scanned = _playlistCache.LastScanned;
            bool changed = !ReferenceEquals(scanned, _countedPlaylist);
            if (Interlocked.Exchange(ref _cacheInfoDirty, 0) == 0 && !changed) return;
            if (changed)
            {
                _playlistKeys = scanned.Select(t => LyricsService.CacheKeyFor(t.Title, t.Artist))
                    .ToHashSet(StringComparer.Ordinal);
                _countedPlaylist = scanned;
            }
            var (total, matched) = _lyricsService.CacheCounts(_playlistKeys);
            int count = _playlistKeys.Count;
            PlaylistCacheInfoText.Text = count == 0
                ? $"本地缓存 {total} 首。扫描歌单后可查看缓存进度。"
                : $"本地缓存 {total} 首 · 当前歌单已缓存 {matched}/{count} 首（{matched * 100 / count}%）";
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _cacheInfoDirty, 1);
            CrashLog.Write(ex, "Playlist:Info");
            PlaylistCacheInfoText.Text = "统计失败：" + ex.Message;
        }
    }

    private async void PlaylistScan_Click(object sender, RoutedEventArgs e)
    {
        SetPlaylistBusy(true);
        PlaylistStatusText.Text = "正在扫描歌单……";
        try
        {
            IReadOnlyList<PlaylistTrack> tracks = await _playlistCache.ScanAsync(PlaylistInputBox.Text);
            PlaylistStatusText.Text = tracks.Count == 0
                ? "未解析到歌曲，当前清单未更改。请粘贴歌单链接，或每行一首「歌名 - 艺人」。"
                : $"已扫描 {tracks.Count} 首：{string.Join("、", tracks.Take(5).Select(track => track.Title))}"
                  + (tracks.Count > 5 ? " …" : string.Empty)
                  + (tracks.Count >= 200
                      ? "\n提示：Apple Music 页面通常只暴露已加载的曲目（约 300 首上限）。更大的歌单可以分几段链接一起粘贴，或直接贴文字清单，会合并去重。"
                      : string.Empty);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:Scan");
            PlaylistStatusText.Text = "扫描失败：" + ex.Message;
        }
        finally
        {
            SetPlaylistBusy(false);
        }
    }

    private async void PlaylistDownload_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<PlaylistTrack> tracks = _playlistCache.LastScanned;
        if (tracks.Count == 0)
        {
            PlaylistStatusText.Text = "请先扫描歌单。";
            return;
        }

        SetPlaylistBusy(true);
        var progress = new Progress<string>(text => PlaylistStatusText.Text = "正在查询：" + text);
        try
        {
            (int cached, int failed) = await _playlistCache.DownloadAsync(tracks, progress, CancellationToken.None);
            PlaylistStatusText.Text = $"完成：已缓存 {cached} 首，失败 {failed} 首（失败的歌可在下次重试）。";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:DownloadAll");
            PlaylistStatusText.Text = "下载失败：" + ex.Message;
        }
        finally
        {
            SetPlaylistBusy(false);
        }
    }

    private void PlaylistPrune_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<PlaylistTrack> tracks = _playlistCache.LastScanned;
        if (tracks.Count == 0)
        {
            PlaylistStatusText.Text = "请先扫描歌单，再清理歌单外的缓存。";
            return;
        }

        try
        {
            int removed = _playlistCache.Prune(tracks);
            PlaylistStatusText.Text = $"已清理 {removed} 首不在歌单内的缓存；歌单内的 {Math.Min(tracks.Count, _lyricsService.GetCachedKeys().Count)} 首保留。";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:Prune");
            PlaylistStatusText.Text = "清理失败：" + ex.Message;
        }
    }

    private static bool TryParseSpacing(string text, out int value) =>
        int.TryParse(text.Replace('−', '-').Replace('－', '-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    // Commit valid input as it arrives. Format only the field that lost focus.
    private void LyricsNumberBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || sender is not TextBox box) return;
        switch (box.Name)
        {
            case nameof(LyricsFontSizeBox) when TryParseFiniteNumber(box.Text, out double size):
                _input.LyricsFontSize = Math.Round(Math.Clamp(size, 10, 120), 2);
                break;
            case nameof(LyricsTranslationFontSizeBox) when TryParseFiniteNumber(box.Text, out double translation):
                _input.LyricsTranslationFontSize = Math.Round(OverlaySettings.NormalizeTranslationSize(translation), 2);
                break;
            case nameof(SidePaddingBox) when TryParseSpacing(box.Text, out int padding):
                _input.LyricsSidePadding = padding;
                break;
            case nameof(ColumnGapBox) when TryParseSpacing(box.Text, out int gap):
                _input.LyricsColumnGap = gap;
                break;
            case nameof(LyricsOffsetBox) when int.TryParse(box.Text, out int offset):
                _input.LyricsOffsetMilliseconds = Math.Clamp(offset, -5000, 5000);
                break;
            default: return;
        }
        CommitSettings(lyrics: true);
    }

    private void LyricsNumberBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings || sender is not TextBox box) return;
        box.Text = box.Name switch
        {
            nameof(LyricsFontSizeBox) => _settings.LyricsFontSize.ToString("0.##"),
            nameof(LyricsTranslationFontSizeBox) => _settings.LyricsTranslationFontSize.ToString("0.##"),
            nameof(SidePaddingBox) => _settings.LyricsSidePadding.ToString(),
            nameof(ColumnGapBox) => _settings.LyricsColumnGap.ToString(),
            nameof(LyricsOffsetBox) => _settings.LyricsOffsetMilliseconds.ToString(),
            _ => box.Text
        };
    }

    private void OpenPalette(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Views.LyricColor target }) return;
        void Save(double opacity)
        {
            target.Store(_input);
            _input.LyricsOpacity = opacity;
            CommitSettings();
        }
        new Views.ColorPickerWindow(target, _settings, Save) { Owner = this }.ShowDialog();
    }

    private void StartEyedropper(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Views.LyricColor target } || !CaptureMouse()) return;
        _sampling = target;
        Mouse.OverrideCursor = Cursors.Cross;
        StatusText = $"为{target.Label}取色。单击屏幕选择颜色，按 Esc 或右键取消。";
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_sampling != null && e.Key == Key.Escape)
        {
            ReleaseMouseCapture();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_sampling != null && !IsMouseCaptured)
        {
            _sampling = null;
            Mouse.OverrideCursor = null;
            StatusText = "已取消取色。";
        }
        base.OnLostMouseCapture(e);
    }

    private static bool TryParseFiniteNumber(string text, out double value)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    private void LyricsSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        // Ctrl-click can deselect the active segment. Keep one choice selected.
        if (sender is ListBox { SelectedIndex: -1 } choices && e is SelectionChangedEventArgs { RemovedItems.Count: > 0 } change)
        {
            choices.SelectedItem = change.RemovedItems[0];
            return;
        }

        _input.LyricsAlignment = LyricsAlignmentBox.SelectedValue?.ToString() ?? "Center";
        _input.LyricsOrientation = LyricsOrientationBox.SelectedValue?.ToString() ?? "Horizontal";
        _input.LyricsVerticalAlignment = LyricsVerticalAlignmentBox.SelectedValue?.ToString() ?? "Center";
        _input.LyricsVerticalAnchor = LyricsVerticalAnchorBox.SelectedValue?.ToString() ?? "Center";
        _input.LyricsWordVerticalLayout = LyricsWordVerticalLayoutBox.SelectedValue?.ToString() ?? "RightStacked";
        _input.LyricsNonWordVerticalLayout = LyricsNonWordVerticalLayoutBox.SelectedValue?.ToString() ?? "Diagonal";
        _input.LyricsNextLineMode = LyricsNextLineModeBox.SelectedValue?.ToString() ?? "NextLine";
        _input.LyricsVerticalTranslationLayout = LyricsVerticalTranslationLayoutBox.SelectedValue?.ToString() ?? "BottomSmall";
        _input.LyricsTranslationEnabled = LyricsTranslationCheckBox.IsChecked == true;
        _input.LyricsBackgroundEnabled = LyricsBackgroundCheckBox.IsChecked == true;
        _input.LyricsHorizontalTranslationLayout = LyricsHorizontalTranslationLayoutBox.SelectedValue?.ToString() ?? "BottomRightSmall";
        UpdateLyricsOptions();
        CommitSettings(lyrics: true);
    }

    private async void TestStartupPlaybackRecovery_Click(object sender, RoutedEventArgs e) =>
        await RunRecoveryAsync(manual: true);

    private async Task RunRecoveryAsync(bool manual)
    {
        if (_recoveryCancellation is not null) return;

        using var cancellation = new CancellationTokenSource();
        _recoveryCancellation = cancellation;
        CheckPlaybackButton.IsEnabled = false;
        if (manual) StatusText = "正在检查 Apple Music 播放队列……";
        else if (string.IsNullOrEmpty(_hotkeyRegistrationWarning) && string.IsNullOrEmpty(_startupRegistrationWarning))
            StatusText = "正在等待 Apple Music 加载播放队列……";
        try
        {
<<<<<<< HEAD
            var result = await _startupPlaybackRecoveryService.RunAsync(() => _settings.AllowQueueFallback, manual,
                cancellation.Token, _settings.QueueTimeoutSeconds);
=======
            var result = await _startupPlaybackRecoveryService.RunAsync(() => _settings.AllowQueueFallback, manual, cancellation.Token);
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
            StatusText = result switch
            {
                StartupResult.Resumed => "已在后台继续播放 Apple Music。",
                StartupResult.QueueStarted => "已从待播清单第一首开始播放。",
                _ => "Apple Music 正在播放，已跳过。"
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = "已停止自动播放检测。";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "StartupPlaybackRecovery");
            StatusText = $"自动播放失败：{ex.Message}";
            if (manual && !_isExiting) MessageBox.Show(this, ex.Message, "自动播放检查失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _recoveryCancellation = null;
            CheckPlaybackButton.IsEnabled = true;
            if (cancellation.IsCancellationRequested && !_isExiting && _settings.StartupPlaybackRecovery)
                _ = RunRecoveryAsync(manual: false);
        }
    }

    private void CommitSettings(bool lyrics = false, AppAction? hotkey = null)
    {
        if (_isLoadingSettings || _isExiting) return;

        // The overlay owns these values and can save new bounds between two edits.
        _input.LyricsWindowLeft = _settings.LyricsWindowLeft;
        _input.LyricsWindowTop = _settings.LyricsWindowTop;
        _input.LyricsWindowWidth = _settings.LyricsWindowWidth;
        _input.LyricsWindowHeight = _settings.LyricsWindowHeight;
        if (_input == _settings && hotkey is null) return;

        var previous = _settings;
        bool startupChanged = previous.StartWithWindows != _input.StartWithWindows;
        string? startupInfo = null;
        bool registered = false;
        try
        {
            if (hotkey.HasValue && !RegisterHotkeys(_input, hotkey))
                throw new InvalidOperationException("快捷键注册失败，请换一个组合键。");
            if (startupChanged)
            {
                registered = StartupService.TrySetEnabled(_input.StartWithWindows, out startupInfo);
                if (!registered) throw new InvalidOperationException(startupInfo);
            }
            _settingsService.Save(_input);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "SaveSettings");
            if (registered) StartupService.TrySetEnabled(previous.StartWithWindows, out _);
            if (hotkey.HasValue) RegisterHotkeys(previous);
            _isLoadingSettings = true;
            try
            {
                _input = previous with { };
                LoadSettingsToUi();
            }
            finally { _isLoadingSettings = false; }
            StatusText = $"设置未保存：{ex.Message}";
            return;
        }

        _settings = _input;
        _input = _settings with { };
        _lyricsWindow?.RefreshSettings(_settings, lyrics);
        if (startupChanged) _startupRegistrationWarning = startupInfo ?? "";
        if (!hotkey.HasValue) StatusText = startupInfo ?? "设置已自动保存。";
        else if (_hotkeyRegistrationWarning.Length > 0) StatusText = _hotkeyRegistrationWarning;

        if (_settings.LyricsEnabled != previous.LyricsEnabled)
        {
            if (!_settings.LyricsEnabled) _lyricsWindow?.Close();
            else if (_startupInitialized) _ = StartLyricsAsync();
        }

        if (_settings.StartupPlaybackRecovery != previous.StartupPlaybackRecovery)
        {
            if (_settings.StartupPlaybackRecovery) _ = RunRecoveryAsync(manual: false);
            else _recoveryCancellation?.Cancel();
        }
    }

    private string GetSettingValue(string tag) => KeyboardHotkeyBindingManager.GetSettingValue(_input, ParseAction(tag));

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isExiting) return;
        if (_capturingBox is not null) EndHotkeyCapture();
        if (_settings.CloseToTray && _trayIconService.IsIconAvailable)
        {
            e.Cancel = true;
            Hide();
            StatusText = "已隐藏到系统托盘。";
            return;
        }
        if (_settings.CloseToTray)
        {
            // No tray icon to restore from: keep the app reachable from the taskbar instead
            // of hiding it into nothing.
            e.Cancel = true;
            WindowState = WindowState.Minimized;
            StatusText = "托盘图标未注册，已最小化到任务栏。";
            return;
        }
        RequestApplicationExit();
        e.Cancel = true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Maximize_Click(sender, e);
        else if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeButtonGlyph()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
        WindowFrame.CornerRadius = new CornerRadius(maximized ? 0 : 16);
    }

    public void ShowSettings()
    {
        // A tray/menu command can still be queued while the app is shutting down. Showing a
        // window that has already been closed throws "关闭窗口后，无法设置可见性…", which used to
        // surface as an "运行异常" dialog on exit. A closed window is gone from Application.Windows.
        if (_isExiting || Application.Current is null || !Application.Current.Windows.Cast<Window>().Contains(this)) return;
        if (!IsVisible || WindowState == WindowState.Minimized) MainNavigationTabs.SelectedIndex = 0;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void RequestApplicationExit(bool isSessionEnding = false)
    {
        if (_isExiting) return;
        _isExiting = true;
        _recoveryCancellation?.Cancel();
<<<<<<< HEAD
        _playlistScanCancellation?.Cancel();
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        _hotkeyService.Dispose();
        _controls.Dispose();
        _lyricsWindow?.Close();
        if (_lyrics.IsValueCreated) _lyrics.Value.FlushCache();
        _trayIconService.Dispose();
        Application.Current.Shutdown();
    }

    private void SetBoxText(string tag, string value)
    {
        switch (tag)
        {
            case "PreviousTrack": PreviousBox.Text = value; break;
            case "NextTrack": NextBox.Text = value; break;
            case "TogglePlayPause": ToggleBox.Text = value; break;
            case "VolumeUp": VolumeUpBox.Text = value; break;
            case "VolumeDown": VolumeDownBox.Text = value; break;
        }
    }

    private static AppAction ParseAction(string tag) => Enum.TryParse(tag, out AppAction action) && Enum.IsDefined(action)
        ? action : throw new ArgumentOutOfRangeException(nameof(tag), tag, null);

    private static string FormatHotkey(ModifierKeys modifiers, string key)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key);
        return string.Join("+", parts);
    }

    private static string FormatKey(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(CultureInfo.InvariantCulture),
        Key.Space => "Space",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Enter => "Enter",
        Key.Escape => "Esc",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Home => "Home",
        Key.End => "End",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        _ => key.ToString()
    };

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
