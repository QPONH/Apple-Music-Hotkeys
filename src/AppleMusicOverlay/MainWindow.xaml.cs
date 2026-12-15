using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;
using Forms = System.Windows.Forms;

namespace AppleMusicOverlay;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly OverlaySettingsService _settingsService = new();
    private readonly OverlaySettings _settings;
    private OverlaySettings _draftSettings;
    private OverlaySettings _appliedSnapshot;
    private bool _discardingChanges;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly SmtcMediaSessionService _mediaService = new();
    private readonly Lazy<LyricsService> _lyrics;
    private readonly Lazy<PlaylistCacheService> _playlist;
    private LyricsService _lyricsService => _lyrics.Value;
    private PlaylistCacheService _playlistCache => _playlist.Value;
    private readonly AppleMusicVolumeService _volumeService = new();
    private readonly StartupPlaybackRecoveryService _startupPlaybackRecoveryService;
    private CancellationTokenSource? _recoveryCancellation;
    private MousePositionCaptureService? _positionCapture;
    private readonly TrayIconService _trayIconService;
    private Views.LyricsWindow? _lyricsWindow;
    private TextBox? _capturingBox;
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
        _draftSettings = _settings with { };
        _lyrics = new(() => new LyricsService(_mediaService));
        _playlist = new(() =>
        {
            var cache = new PlaylistCacheService(_lyricsService);
            cache.LoadLastScanned();
            return cache;
        });
        _startupPlaybackRecoveryService = new StartupPlaybackRecoveryService(_mediaService);
        // XAML default values (Text="0", IsChecked="True", ...) raise the change handlers while
        // InitializeComponent runs, so the loading flag has to be set before it. Without this
        // the staged settings silently drift away from the loaded ones and the window reports
        // "未应用的更改" even though nothing was touched.
        _isLoadingSettings = true;
        try
        {
            DataContext = this;
            InitializeComponent();
            AttachComboBoxPlacementHandlers(this);
            LoadSettingsToUi();
            UpdateVersionText();
        }
        finally
        {
            _isLoadingSettings = false;
        }
        // Snapshot after the UI has been populated so any value normalised by the UI counts as
        // already applied.
        _appliedSnapshot = _draftSettings with { };
        _hotkeyService = new GlobalHotkeyService(this);
        _hotkeyService.ActionRequested += HotkeyService_ActionRequested;
        _trayIconService = new TrayIconService(this, ShowSettings, () => RequestApplicationExit());
        Loaded += MainWindow_Loaded;
        UpdateMaximizeButtonGlyph();
    }

    /// <summary>Remove the text caret/selection when the user clicks an unused part of the settings window.</summary>
    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is not TextBoxBase) return;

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

    /// <summary>Clamps the loaded values into the ranges the UI accepts, so the first render
    /// never looks like a user edit.</summary>
    private void NormalizeDraftValues() => NormalizeSettings(_draftSettings);

    /// <summary>Validate persisted values before either the UI or services use them.</summary>
    private static void NormalizeSettings(OverlaySettings settings)
    {
        settings.KeyboardPrevious ??= "Ctrl+Shift+Left";
        settings.KeyboardNext ??= "Ctrl+Shift+Right";
        settings.KeyboardToggle ??= "Ctrl+Shift+Space";
        settings.KeyboardVolumeUp ??= "Ctrl+Shift+Up";
        settings.KeyboardVolumeDown ??= "Ctrl+Shift+Down";

        settings.RecoveryWaitSeconds = Math.Clamp(settings.RecoveryWaitSeconds, 0, 600);
        settings.RecoveryQueueXPercent = Math.Clamp(settings.RecoveryQueueXPercent, 0, 100);
        settings.RecoveryQueueYPercent = Math.Clamp(settings.RecoveryQueueYPercent, 0, 100);
        settings.RecoverySongXPercent = Math.Clamp(settings.RecoverySongXPercent, 0, 100);
        settings.RecoverySongYPercent = Math.Clamp(settings.RecoverySongYPercent, 0, 100);
        settings.RecoveryQueueMethod = settings.RecoveryQueueMethod is "Keyboard" or "Mouse" ? settings.RecoveryQueueMethod : "Keyboard";
        settings.RecoverySongMethod = settings.RecoverySongMethod is "Keyboard" or "Mouse" ? settings.RecoverySongMethod : "Mouse";

        settings.LyricsFontSize = !double.IsFinite(settings.LyricsFontSize) ? 26 : Math.Clamp(settings.LyricsFontSize, 10, 120);
        settings.LyricsTranslationFontSize = !double.IsFinite(settings.LyricsTranslationFontSize) ? 16 : Math.Clamp(settings.LyricsTranslationFontSize, 8, 96);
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
        settings.LyricsSidePadding = Math.Clamp(settings.LyricsSidePadding, 0, 36);
        settings.LyricsColumnGap = Math.Clamp(settings.LyricsColumnGap, 0, 40);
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
        if (_settings.StartupPlaybackRecovery) _ = RunRecoveryAsync(manual: false);
        if (!string.IsNullOrWhiteSpace(_startupRegistrationWarning))
            StatusText = _startupRegistrationWarning;
    }

    /// <summary>Pushes the staged settings into the controls. The caller owns
    /// <see cref="_isLoadingSettings"/> so nested loads (reset, constructor) stay quiet.</summary>
    private void LoadSettingsToUi()
    {
        PreviousBox.Text = _draftSettings.KeyboardPrevious;
        NextBox.Text = _draftSettings.KeyboardNext;
        ToggleBox.Text = _draftSettings.KeyboardToggle;
        VolumeUpBox.Text = _draftSettings.KeyboardVolumeUp;
        VolumeDownBox.Text = _draftSettings.KeyboardVolumeDown;
        CloseToTrayCheckBox.IsChecked = _draftSettings.CloseToTray;
        HideOnStartupCheckBox.IsChecked = _draftSettings.HideWindowOnStartup;
        StartWithWindowsCheckBox.IsChecked = _draftSettings.StartWithWindows;
        SoftwareRenderingCheckBox.IsChecked = _draftSettings.SoftwareRendering;
        StartupPlaybackRecoveryCheckBox.IsChecked = _draftSettings.StartupPlaybackRecovery;
        LoadRecoveryInputs();
        RecoveryQueueMethodBox.SelectedValue = _draftSettings.RecoveryQueueMethod;
        RecoverySongMethodBox.SelectedValue = _draftSettings.RecoverySongMethod;
        LyricsEnabledCheckBox.IsChecked = _draftSettings.LyricsEnabled;
        RefreshOrder(string.IsNullOrEmpty(_draftSettings.LyricsPriority) ? 0 : 1);
        SidePaddingSlider.Value = _draftSettings.LyricsSidePadding;
        ColumnGapSlider.Value = _draftSettings.LyricsColumnGap;
        LyricsFontSizeBox.Text = _draftSettings.LyricsFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        LyricsTranslationFontSizeBox.Text = _draftSettings.LyricsTranslationFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        LyricsOpacityBox.Text = (_draftSettings.LyricsOpacity * 100).ToString("0.##", CultureInfo.CurrentCulture);
        LyricsColorBox.Text = _draftSettings.LyricsColor;
        LyricsCurrentColorBox.Text = _draftSettings.LyricsCurrentColor;
        LyricsNextColorBox.Text = _draftSettings.LyricsNextColor;
        LyricsHorizontalTranslationLayoutBox.SelectedValue = _draftSettings.LyricsHorizontalTranslationLayout;
        UpdateLyricsColorSwatch();
        LyricsAlignmentBox.SelectedValue = _draftSettings.LyricsAlignment;
        LyricsOrientationBox.SelectedValue = _draftSettings.LyricsOrientation;
        LyricsVerticalAlignmentBox.SelectedValue = _draftSettings.LyricsVerticalAlignment;
        LyricsOffsetBox.Text = _draftSettings.LyricsOffsetMilliseconds.ToString();
        LyricsVerticalAnchorBox.SelectedValue = _draftSettings.LyricsVerticalAnchor;
        LyricsWordVerticalLayoutBox.SelectedValue = _draftSettings.LyricsWordVerticalLayout;
        LyricsNonWordVerticalLayoutBox.SelectedValue = _draftSettings.LyricsNonWordVerticalLayout;
        LyricsNextLineModeBox.SelectedValue = _draftSettings.LyricsNextLineMode;
        LyricsVerticalTranslationLayoutBox.SelectedValue = _draftSettings.LyricsVerticalTranslationLayout;
        LyricsTranslationCheckBox.IsChecked = _draftSettings.LyricsTranslationEnabled;
        LyricsBackgroundCheckBox.IsChecked = _draftSettings.LyricsBackgroundEnabled;
        UpdateLyricsOptions();
    }

    private void RefreshOrder(int selected)
    {
        var names = LyricsService.Order(_draftSettings.LyricsPriority).Select(LyricsService.DisplayName).ToArray();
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
        if (PrioritySource.SelectedIndex != 0 || string.IsNullOrEmpty(_draftSettings.LyricsPriority)) return;
        _draftSettings.LyricsPriority = "";
        RefreshOrder(0);
        MarkDraftChanged();
    }

    private void ChangePriority(object sender, RoutedEventArgs e)
    {
        int delta = int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
        string[] order = LyricsService.Order(_draftSettings.LyricsPriority);
        int i = PrioritySource.SelectedIndex - 1;
        if (i < 0 || i + delta < 0 || i + delta >= order.Length) return;
        (order[i], order[i + delta]) = (order[i + delta], order[i]);
        _draftSettings.LyricsPriority = order.SequenceEqual(LyricsService.AllProviderNames)
            ? "" : string.Join('|', order);
        RefreshOrder(i + delta + 1);
        MarkDraftChanged();
    }

    private void LyricsSpacingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingSettings || SidePaddingSlider == null || ColumnGapSlider == null) return;
        _draftSettings.LyricsSidePadding = (int)SidePaddingSlider.Value;
        _draftSettings.LyricsColumnGap = (int)ColumnGapSlider.Value;
        MarkDraftChanged();
    }

    private void UpdateLyricsOptions()
    {
        bool enabled = _draftSettings.LyricsOrientation == "Vertical";
        HorizontalOptions.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        VerticalOptions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LyricsHorizontalTranslationLayoutBox.IsEnabled = _draftSettings.LyricsTranslationEnabled;
        LyricsVerticalTranslationLayoutBox.IsEnabled = _draftSettings.LyricsTranslationEnabled;
        LyricsTranslationFontSizeBox.IsEnabled = _draftSettings.LyricsTranslationEnabled;
        bool diagonal = _draftSettings.LyricsWordVerticalLayout == "Diagonal" ||
                        _draftSettings.LyricsNonWordVerticalLayout == "Diagonal";
        ColumnGapSlider.IsEnabled = (diagonal && _draftSettings.LyricsNextLineMode != "Hidden") ||
            (_draftSettings.LyricsTranslationEnabled && _draftSettings.LyricsVerticalTranslationLayout != "BottomSmall");
    }

    private void HotkeyBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox box) return;

        // Windows consumes registered global hotkey chords before WPF can capture them.
        // Temporarily unregister all shortcuts while recording a new binding.
        if (!box.Focus()) return;
        _hotkeyService.Clear();
        _capturingBox = box;
        box.SelectAll();
        StatusText = "正在设置快捷键：按住 Ctrl / Alt / Shift / Win，再按一个按键；按 Esc 取消。";
        e.Handled = true;
    }

    private void EndHotkeyCapture()
    {
        _capturingBox = null;
        if (!_isExiting) RegisterHotkeys(_settings);
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || _capturingBox != box) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            box.Text = GetDraftSettingValue((string)box.Tag);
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
        HotkeyApplyResult result = KeyboardHotkeyBindingManager.Apply(
            _draftSettings, ParseAction((string)box.Tag), hotkey);
        if (result.Success)
        {
            box.Text = hotkey;
            MarkDraftChanged();
            EndHotkeyCapture();
        }
        StatusText = result.Message;
        e.Handled = true;
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box || _capturingBox != box) return;

        box.Text = GetDraftSettingValue((string)box.Tag);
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
        string tag = (string)button.Tag;
        HotkeyApplyResult result = KeyboardHotkeyBindingManager.Apply(_draftSettings, ParseAction(tag), string.Empty);
        if (result.Success)
        {
            SetBoxText(tag, string.Empty);
            MarkDraftChanged();
        }
        StatusText = result.Message;
    }

    private bool RegisterHotkeys(OverlaySettings settings)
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

        return true;
    }

    private static string GetActionLabel(AppAction action) => KeyboardHotkeyBindingManager.GetUiLabel(action);

    private async void HotkeyService_ActionRequested(object? sender, AppAction action)
    {
        if (_capturingBox is not null || _isExiting) return;
        try
        {
            switch (action)
            {
                case AppAction.PreviousTrack: await _mediaService.PreviousAsync(); break;
                case AppAction.NextTrack: await _mediaService.NextAsync(); break;
                case AppAction.TogglePlayPause: await _mediaService.TogglePlayPauseAsync(); break;
                case AppAction.VolumeUp: ChangeVolume(0.05f); break;
                case AppAction.VolumeDown: ChangeVolume(-0.05f); break;
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, $"GlobalHotkey:{action}");
            StatusText = $"快捷键执行失败：{ex.Message}";
        }
    }

    private void ChangeVolume(float delta)
    {
        if (_volumeService.TryChange(delta, out float volume))
            StatusText = $"Apple Music 音量：{volume:P0}";
        else
            StatusText = "没有找到正在输出声音的 Apple Music 音频会话。请先播放音乐。";
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await RunMediaActionSafelyAsync(() => _mediaService.PreviousAsync(), "上一曲");
    private async void Next_Click(object sender, RoutedEventArgs e) => await RunMediaActionSafelyAsync(() => _mediaService.NextAsync(), "下一曲");
    private async void Toggle_Click(object sender, RoutedEventArgs e) => await RunMediaActionSafelyAsync(() => _mediaService.TogglePlayPauseAsync(), "播放/暂停");

    private async void TestMedia_Click(object sender, RoutedEventArgs e)
    {
        if (await RunMediaActionSafelyAsync(() => _mediaService.TogglePlayPauseAsync(), "播放/暂停测试"))
            StatusText = "已发送播放 / 暂停指令到 Apple Music。";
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
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(2)} · 构建 {buildTime} · {Environment.OSVersion.Version}";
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
            _draftSettings = _settings with { };
            _appliedSnapshot = _draftSettings with { };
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
        _lyricsWindow = new Views.LyricsWindow(_lyricsService, _settings, ShowSettings, () => RequestApplicationExit());
        _lyricsWindow.SourceChanged += source => LyricsSourceText.Text = source;
        _lyricsWindow.Closed += (_, _) =>
        {
            _lyricsWindow = null;
            LyricsSourceText.Text = "启用悬浮歌词后显示当前来源。";
        };
        _lyricsWindow.Show();
    }

    private void BooleanSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings || sender is not CheckBox box || box.Tag is not string setting) return;
        bool value = box.IsChecked == true;
        switch (setting)
        {
            case nameof(OverlaySettings.LyricsEnabled): _draftSettings.LyricsEnabled = value; break;
            case nameof(OverlaySettings.CloseToTray): _draftSettings.CloseToTray = value; break;
            case nameof(OverlaySettings.HideWindowOnStartup): _draftSettings.HideWindowOnStartup = value; break;
            case nameof(OverlaySettings.StartWithWindows): _draftSettings.StartWithWindows = value; break;
            case nameof(OverlaySettings.SoftwareRendering): _draftSettings.SoftwareRendering = value; break;
            case nameof(OverlaySettings.StartupPlaybackRecovery): _draftSettings.StartupPlaybackRecovery = value; break;
            default: return;
        }
        MarkDraftChanged();
    }

    private void LyricsRetry_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.LyricsEnabled)
        {
            StatusText = "请先勾选「启用」并点击「应用」，再重新查找歌词。";
            return;
        }

        if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
        _lyricsWindow?.RequestManualReload();
        StatusText = "正在重新查找当前歌曲的歌词……";
    }

    private async void BlockWrongLyrics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PlaybackSnapshot? playback = await _mediaService.GetCurrentPlaybackAsync();
            if (playback is null || string.IsNullOrWhiteSpace(playback.Title))
            {
                LyricsBlockStatusText.Text = "没有正在播放的歌曲，先播放再点。";
                return;
            }

            string? source = _lyricsWindow?.SourceFor(playback);
            if (string.IsNullOrWhiteSpace(source))
            {
                LyricsBlockStatusText.Text = "当前歌曲暂无来源信息。若正在使用旧版缓存，请先点“重新查找歌词”。";
                return;
            }

            bool exhausted = _lyricsService.BlockSource(playback.Title, playback.Artist, source);
            if (_settings.LyricsEnabled)
            {
                if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
                _lyricsWindow?.RequestManualReload();
            }

            LyricsBlockStatusText.Text = exhausted
                ? $"「{source}」是这首歌的最后一个来源：{playback.Title} 以后不再显示歌词（已加入下方列表）。"
                : $"已排除来源「{source}」，正在换下一个来源查找这首歌。";
            RefreshSuppressedList();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:Block");
            LyricsBlockStatusText.Text = "标记失败：" + ex.Message;
        }
    }

    private void ClearBlockedLyrics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _lyricsService.ClearBlocked();
            LyricsBlockStatusText.Text = "已清除全部「歌词不对」标记，这些歌会恢复正常查找。";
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
            LyricsBlockStatusText.Text = "清除失败：" + ex.Message;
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
                ? "（暂无）"
                : $"已排除 {map.Count} 首，其中 {suppressed} 首不再显示歌词";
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
            RefreshSuppressedList();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockListWindow");
            LyricsBlockStatusText.Text = "无法打开列表：" + ex.Message;
        }
    }

    private void ClearLyricsCache_Click(object sender, RoutedEventArgs e)
    {
        _lyricsService.ClearCache();
        RefreshPlaylistCacheInfo();
        if (_settings.LyricsEnabled)
        {
            if (_lyricsWindow is not { IsVisible: true }) ShowLyricsWindow();
            _lyricsWindow?.RequestManualReload();
            StatusText = "歌词缓存已清除，正在重新查找当前歌曲的歌词。";
        }
        else
        {
            StatusText = "歌词缓存已清除。勾选「启用」并应用后即可重新查找。";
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
        SetPlaylistBusy(true);
        PlaylistStatusText.Text = "正在读取 Apple Music 当前播放列表（列表会自动滚动，读完回到顶部）……";
        var progress = new Progress<string>(text => PlaylistStatusText.Text = text);
        try
        {
            var scanner = new AppleMusicWindowService();
            IReadOnlyList<PlaylistTrack> tracks = await scanner.ReadPlaylistAsync(progress, CancellationToken.None);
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
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:MusicScan");
            PlaylistStatusText.Text = "读取失败：" + ex.Message;
        }
        finally
        {
            SetPlaylistBusy(false);
        }
    }

    private void CacheTabSelected(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings || !ReferenceEquals(sender, e.OriginalSource) || CacheTab?.IsSelected != true) return;
        RefreshPlaylistCacheInfo();
        RefreshSuppressedList();
    }

    private void PlaylistRefreshInfo_Click(object sender, RoutedEventArgs e) => RefreshPlaylistCacheInfo();

    /// <summary>Shows how many lyrics are cached, and how many of them belong to the scanned playlist.</summary>
    private void RefreshPlaylistCacheInfo()
    {
        try
        {
            var cached = new HashSet<string>(_lyricsService.GetCachedKeys(), StringComparer.Ordinal);
            IReadOnlyList<PlaylistTrack> scanned = _playlistCache.LastScanned;
            int inPlaylist = scanned.Count(track => cached.Contains(LyricsService.CacheKeyFor(track.Title, track.Artist)));
            PlaylistCacheInfoText.Text = scanned.Count == 0
                ? $"本地共有 {cached.Count} 首歌词缓存。尚未扫描歌单，无法判断哪些属于歌单。"
                : $"本地共有 {cached.Count} 首歌词缓存；当前歌单 {scanned.Count} 首，其中 {inPlaylist} 首已缓存"
                  + $"（{inPlaylist * 100 / Math.Max(1, scanned.Count)}%）。";
        }
        catch (Exception ex)
        {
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
            RefreshPlaylistCacheInfo();
            PlaylistStatusText.Text = $"已清理 {removed} 首不在歌单内的缓存；歌单内的 {Math.Min(tracks.Count, _lyricsService.GetCachedKeys().Count)} 首保留。";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Playlist:Prune");
            PlaylistStatusText.Text = "清理失败：" + ex.Message;
        }
    }

    /// <summary>
    /// Live commit for numeric lyric/recovery inputs: typing must light up 「应用」 immediately, while
    /// the text itself is only normalised on LostFocus/Apply so a half-typed value is never rewritten.
    /// </summary>
    private void LyricsNumberBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || _discardingChanges || _draftSettings is null || sender is not TextBox box) return;
        switch (box.Name)
        {
            case nameof(LyricsFontSizeBox):
                if (TryParseFiniteNumber(box.Text, out double fontSize)) _draftSettings.LyricsFontSize = Math.Clamp(fontSize, 10, 120);
                break;
            case nameof(LyricsTranslationFontSizeBox):
                if (TryParseFiniteNumber(box.Text, out double translationSize)) _draftSettings.LyricsTranslationFontSize = Math.Clamp(translationSize, 8, 96);
                break;
        }
        MarkDraftChanged();
    }

    private void LyricsOffsetBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || _draftSettings is null) return;
        // Do not rewrite the TextBox while the user is typing; accept signed integer
        // milliseconds and clamp only the value staged for application.
        if (int.TryParse(LyricsOffsetBox.Text, out int offset))
            _draftSettings.LyricsOffsetMilliseconds = Math.Clamp(offset, -5000, 5000);
        MarkDraftChanged();
    }

    private void LyricsOpacityBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || _draftSettings is null) return;
        // Accepted while typing: "80", "80%" or "0.8". The staged value is clamped to 5% - 100%.
        _draftSettings.LyricsOpacity = LyricStyle.ParseOpacityPercent(LyricsOpacityBox.Text, _draftSettings.LyricsOpacity);
        MarkDraftChanged();
    }

    private void LyricsOpacityBox_LostFocus(object sender, RoutedEventArgs e)
    {
        LyricsOpacityBox.Text = (_draftSettings.LyricsOpacity * 100).ToString("0.##", CultureInfo.CurrentCulture);
    }

    private void LyricsColor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || _draftSettings is null || sender is not TextBox box
            || !LyricStyle.TryParseColor(box.Text, out _)) return;
        SetLyricsColor(box, LyricStyle.Normalize(box.Text));
        if (box == LyricsColorBox) UpdateLyricsColorSwatch();
        MarkDraftChanged();
    }

    private void LyricsColor_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        string previous = GetLyricsColor(box);
        string color = LyricStyle.TryParseColor(box.Text, out _) ? LyricStyle.Normalize(box.Text) : previous;
        box.Text = color;
        SetLyricsColor(box, color);
        if (box == LyricsColorBox) UpdateLyricsColorSwatch();
        MarkDraftChanged();
    }

    private string GetLyricsColor(TextBox box) => box.Name switch
    {
        nameof(LyricsCurrentColorBox) => _draftSettings.LyricsCurrentColor,
        nameof(LyricsNextColorBox) => _draftSettings.LyricsNextColor,
        _ => _draftSettings.LyricsColor
    };

    private void SetLyricsColor(TextBox box, string color)
    {
        switch (box.Name)
        {
            case nameof(LyricsCurrentColorBox): _draftSettings.LyricsCurrentColor = color; break;
            case nameof(LyricsNextColorBox): _draftSettings.LyricsNextColor = color; break;
            default: _draftSettings.LyricsColor = color; break;
        }
    }

    private void LyricsPickColor_Click(object sender, RoutedEventArgs e)
    {
        var current = LyricStyle.ParseColor(_draftSettings.LyricsColor);
        using var dialog = new Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
            Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B)
        };
        if (dialog.ShowDialog(new Win32WindowHandle(new WindowInteropHelper(this).Handle)) != Forms.DialogResult.OK) return;
        var picked = System.Windows.Media.Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B);
        _draftSettings.LyricsColor = LyricStyle.ToHex(picked);
        LyricsColorBox.Text = _draftSettings.LyricsColor;
        UpdateLyricsColorSwatch();
        MarkDraftChanged();
    }

    private void UpdateLyricsColorSwatch() => LyricsColorSwatch.Background = LyricStyle.CreateBrush(_draftSettings.LyricsColor);

    /// <summary>
    /// Commits whatever is currently typed in the opacity / color boxes. Needed because the
    /// Apply button is not focusable, so a still-focused box may never raise LostFocus.
    /// </summary>
    private void NormalizeLyricsInputs()
    {
        // ApplyButton is deliberately not focusable; a TextBox may retain focus when clicked,
        // so LostFocus-only handlers are not a reliable commit boundary.
        _draftSettings.LyricsFontSize = ParseFiniteNumber(LyricsFontSizeBox.Text, _draftSettings.LyricsFontSize, 10, 120);
        LyricsFontSizeBox.Text = _draftSettings.LyricsFontSize.ToString("0.##");

        _draftSettings.LyricsTranslationFontSize = ParseFiniteNumber(LyricsTranslationFontSizeBox.Text, _draftSettings.LyricsTranslationFontSize, 8, 96);
        LyricsTranslationFontSizeBox.Text = _draftSettings.LyricsTranslationFontSize.ToString("0.##");

        _draftSettings.LyricsOffsetMilliseconds = int.TryParse(LyricsOffsetBox.Text, out int offset)
            ? Math.Clamp(offset, -5000, 5000) : _draftSettings.LyricsOffsetMilliseconds;
        LyricsOffsetBox.Text = _draftSettings.LyricsOffsetMilliseconds.ToString();

        LoadRecoveryInputs();

        _draftSettings.LyricsOpacity = LyricStyle.ParseOpacityPercent(LyricsOpacityBox.Text, _draftSettings.LyricsOpacity);
        LyricsOpacityBox.Text = (_draftSettings.LyricsOpacity * 100).ToString("0.##", CultureInfo.CurrentCulture);
        _draftSettings.LyricsColor = NormalizeColorOrKeep(LyricsColorBox.Text, _draftSettings.LyricsColor);
        _draftSettings.LyricsCurrentColor = NormalizeColorOrKeep(LyricsCurrentColorBox.Text, _draftSettings.LyricsCurrentColor);
        _draftSettings.LyricsNextColor = NormalizeColorOrKeep(LyricsNextColorBox.Text, _draftSettings.LyricsNextColor);
        LyricsColorBox.Text = _draftSettings.LyricsColor;
        LyricsCurrentColorBox.Text = _draftSettings.LyricsCurrentColor;
        LyricsNextColorBox.Text = _draftSettings.LyricsNextColor;
        UpdateLyricsColorSwatch();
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

    private static double ParseFiniteNumber(string text, double fallback, double minimum, double maximum) =>
        TryParseFiniteNumber(text, out double value)
            ? Math.Clamp(value, minimum, maximum)
            : Math.Clamp(fallback, minimum, maximum);

    private static string NormalizeColorOrKeep(string text, string previous) =>
        LyricStyle.TryParseColor(text, out _) ? LyricStyle.Normalize(text) : previous;

    private sealed class Win32WindowHandle : Forms.IWin32Window
    {
        public Win32WindowHandle(IntPtr handle) => Handle = handle;
        public IntPtr Handle { get; }
    }

    private void LyricsSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;

        _draftSettings.LyricsFontSize = TryParseFiniteNumber(LyricsFontSizeBox.Text, out double size)
            ? Math.Clamp(size, 10, 120) : _draftSettings.LyricsFontSize;
        _draftSettings.LyricsTranslationFontSize = TryParseFiniteNumber(LyricsTranslationFontSizeBox.Text, out double translationSize)
            ? Math.Clamp(translationSize, 8, 96) : _draftSettings.LyricsTranslationFontSize;
        _draftSettings.LyricsAlignment = LyricsAlignmentBox.SelectedValue?.ToString() ?? "Center";
        _draftSettings.LyricsOrientation = LyricsOrientationBox.SelectedValue?.ToString() ?? "Horizontal";
        _draftSettings.LyricsVerticalAlignment = LyricsVerticalAlignmentBox.SelectedValue?.ToString() ?? "Center";
        _draftSettings.LyricsVerticalAnchor = LyricsVerticalAnchorBox.SelectedValue?.ToString() ?? "Center";
        _draftSettings.LyricsWordVerticalLayout = LyricsWordVerticalLayoutBox.SelectedValue?.ToString() ?? "RightStacked";
        _draftSettings.LyricsNonWordVerticalLayout = LyricsNonWordVerticalLayoutBox.SelectedValue?.ToString() ?? "Diagonal";
        _draftSettings.LyricsNextLineMode = LyricsNextLineModeBox.SelectedValue?.ToString() ?? "NextLine";
        _draftSettings.LyricsVerticalTranslationLayout = LyricsVerticalTranslationLayoutBox.SelectedValue?.ToString() ?? "BottomSmall";
        _draftSettings.LyricsTranslationEnabled = LyricsTranslationCheckBox.IsChecked == true;
        _draftSettings.LyricsHorizontalTranslationLayout = LyricsHorizontalTranslationLayoutBox.SelectedValue?.ToString() ?? "BottomRightSmall";
        if (int.TryParse(LyricsOffsetBox.Text, out int offset)) _draftSettings.LyricsOffsetMilliseconds = Math.Clamp(offset, -5000, 5000);
        UpdateLyricsOptions();
        _draftSettings.LyricsBackgroundEnabled = LyricsBackgroundCheckBox.IsChecked == true;
        if (TryParseFiniteNumber(LyricsFontSizeBox.Text, out _)) LyricsFontSizeBox.Text = _draftSettings.LyricsFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        if (TryParseFiniteNumber(LyricsTranslationFontSizeBox.Text, out _)) LyricsTranslationFontSizeBox.Text = _draftSettings.LyricsTranslationFontSize.ToString("0.##", CultureInfo.CurrentCulture);
        MarkDraftChanged();
    }

    private async Task<bool> RunMediaActionSafelyAsync(Func<Task> action, string label)
    {
        try { await action(); return true; }
        catch (Exception ex)
        {
            CrashLog.Write(ex, $"MediaAction:{label}");
            StatusText = $"{label}失败：{ex.Message}";
            return false;
        }
    }

    private async void CaptureQueuePosition_Click(object sender, RoutedEventArgs e)
    {
        await CaptureAppleMusicPositionAsync(true);
    }

    private async void CaptureSongPosition_Click(object sender, RoutedEventArgs e)
    {
        await CaptureAppleMusicPositionAsync(false);
    }

    private async Task CaptureAppleMusicPositionAsync(bool queueButton)
    {
        if (_recoveryCancellation is not null || _positionCapture is not null)
        {
            StatusText = "请先停止正在运行的检测或位置捕获。";
            return;
        }
        StatusText = "请在 Apple Music 中单击目标位置，或点击停止取消捕获。";
        try
        {
            using var capture = new MousePositionCaptureService();
            _positionCapture = capture;
            var (x, y) = await capture.Result.WaitAsync(TimeSpan.FromSeconds(30));
            (queueButton ? RecoveryQueueXBox : RecoverySongXBox).Text = x.ToString();
            (queueButton ? RecoveryQueueYBox : RecoverySongYBox).Text = y.ToString();
            StatusText = $"位置已捕获：X={x}%，Y={y}%。点击“应用”后保存。";
        }
        catch (OperationCanceledException) { StatusText = "已取消位置捕获。"; }
        catch (TimeoutException) { StatusText = "30 秒内未捕获位置，请重试。"; }
        catch (Exception ex)
        {
            StatusText = $"捕获位置失败：{ex.Message}";
        }
        finally { _positionCapture = null; }
    }

    private void RecoveryMethod_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || RecoveryQueueMethodBox.SelectedValue is null || RecoverySongMethodBox.SelectedValue is null) return;
        if (_isLoadingSettings) return;
        _draftSettings.RecoveryQueueMethod = RecoveryQueueMethodBox.SelectedValue.ToString() ?? "Keyboard";
        _draftSettings.RecoverySongMethod = RecoverySongMethodBox.SelectedValue.ToString() ?? "Mouse";
        RecoveryDoubleClickPanel.IsEnabled = _draftSettings.RecoverySongMethod == "Mouse";
        MarkDraftChanged();
    }

    private void RecoveryNumber_Changed(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingSettings || sender is not TextBox box || !int.TryParse(box.Text, out int value)) return;
        switch (box.Name)
        {
            case nameof(RecoveryWaitSecondsBox): _draftSettings.RecoveryWaitSeconds = Math.Clamp(value, 0, 600); break;
            case nameof(RecoveryDoubleClickBox): _draftSettings.RecoveryDoubleClickMilliseconds = value; break;
            case nameof(RecoveryQueueXBox): _draftSettings.RecoveryQueueXPercent = Math.Clamp(value, 0, 100); break;
            case nameof(RecoveryQueueYBox): _draftSettings.RecoveryQueueYPercent = Math.Clamp(value, 0, 100); break;
            case nameof(RecoverySongXBox): _draftSettings.RecoverySongXPercent = Math.Clamp(value, 0, 100); break;
            case nameof(RecoverySongYBox): _draftSettings.RecoverySongYPercent = Math.Clamp(value, 0, 100); break;
        }
        MarkDraftChanged();
    }

    private void RecoveryNumber_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingSettings) LoadRecoveryInputs();
    }

    // Restore the last valid values after editing, including when a field was left empty.
    private void LoadRecoveryInputs()
    {
        RecoveryWaitSecondsBox.Text = _draftSettings.RecoveryWaitSeconds.ToString();
        RecoveryDoubleClickBox.Text = _draftSettings.RecoveryDoubleClickMilliseconds.ToString();
        RecoveryDoubleClickPanel.IsEnabled = _draftSettings.RecoverySongMethod == "Mouse";
        RecoveryQueueXBox.Text = _draftSettings.RecoveryQueueXPercent.ToString();
        RecoveryQueueYBox.Text = _draftSettings.RecoveryQueueYPercent.ToString();
        RecoverySongXBox.Text = _draftSettings.RecoverySongXPercent.ToString();
        RecoverySongYBox.Text = _draftSettings.RecoverySongYPercent.ToString();
    }

    private void CancelStartupPlaybackRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (_positionCapture is not null) _positionCapture.Dispose();
        else if (_recoveryCancellation is not null) _recoveryCancellation.Cancel();
        else StatusText = "当前没有运行中的检测或位置捕获。";
    }

    private async void TestStartupPlaybackRecovery_Click(object sender, RoutedEventArgs e)
    {
        LoadRecoveryInputs();
        await RunRecoveryAsync(manual: true);
    }

    private async Task RunRecoveryAsync(bool manual)
    {
        if (_positionCapture is not null || _recoveryCancellation is not null)
        {
            StatusText = "请先停止正在运行的检测或位置捕获。";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _recoveryCancellation = cancellation;
        if (manual) StatusText = "正在检查，请勿操作鼠标和键盘。";
        else if (string.IsNullOrEmpty(_hotkeyRegistrationWarning) && string.IsNullOrEmpty(_startupRegistrationWarning))
            StatusText = "正在等待 Apple Music 窗口……";
        try
        {
            var options = (manual ? _draftSettings : _settings) with { };
            bool sent = await _startupPlaybackRecoveryService.RunAsync(options, manual, cancellation.Token);
            StatusText = sent ? "已发送播放指令，请确认队列和歌曲是否正确。" : "Apple Music 正在播放，已跳过。";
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
        finally { _recoveryCancellation = null; }
    }

    private void ApplySettings_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingBox != null)
        {
            StatusText = "请先完成或取消快捷键录入，再应用设置。";
            return;
        }
        try
        {
            NormalizeLyricsInputs();
            // The overlay saves its bounds independently of the settings draft.
            _draftSettings.LyricsWindowLeft = _settings.LyricsWindowLeft;
            _draftSettings.LyricsWindowTop = _settings.LyricsWindowTop;
            _draftSettings.LyricsWindowWidth = _settings.LyricsWindowWidth;
            _draftSettings.LyricsWindowHeight = _settings.LyricsWindowHeight;
            bool wasEnabled = _settings.StartupPlaybackRecovery;
            bool startupChanged = _settings.StartWithWindows != _draftSettings.StartWithWindows;
            if (!RegisterHotkeys(_draftSettings)) return;
            try { _settingsService.Save(_draftSettings); }
            catch
            {
                RegisterHotkeys(_settings);
                throw;
            }
            CopySettings(_draftSettings, _settings);
            // Only synchronize sign-in when the setting has changed or needs a retry.
            string? startupError = null;
            bool startupOk = (!startupChanged && _settings.StartWithWindows == StartupService.IsEnabled)
                || StartupService.TrySetEnabled(_settings.StartWithWindows, out startupError);
            _lyricsWindow?.Close();
            _draftSettings = _settings with { };
            _appliedSnapshot = _draftSettings with { };
            if (_settings.LyricsEnabled && _startupInitialized) ShowLyricsWindow();
            if (wasEnabled && !_settings.StartupPlaybackRecovery) _recoveryCancellation?.Cancel();
            ApplyButton.IsEnabled = false;
            string applyStatus = startupOk
                ? string.IsNullOrWhiteSpace(startupError)
                    ? "设置已应用并保存。"
                    : $"设置已应用并保存；{startupError}"
                : $"设置已应用并保存；开机启动设置未能同步（{startupError}），其余设置已生效。";
            StatusText = string.IsNullOrWhiteSpace(_hotkeyRegistrationWarning)
                ? applyStatus
                : applyStatus + Environment.NewLine + _hotkeyRegistrationWarning;
            if (!wasEnabled && _settings.StartupPlaybackRecovery && _recoveryCancellation is null)
                _ = RunRecoveryAsync(manual: false);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "ApplySettings");
            StatusText = $"应用设置失败：{ex.Message}";
            MessageBox.Show(this, ex.Message, "应用设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MarkDraftChanged()
    {
        if (_isLoadingSettings || _discardingChanges) return;
        ApplyButton.IsEnabled = _draftSettings != _appliedSnapshot;
        StatusText = ApplyButton.IsEnabled ? "有未应用的更改。" : "设置与已应用内容一致。";
    }

    private static void CopySettings(OverlaySettings source, OverlaySettings destination)
    {
        foreach (var property in typeof(OverlaySettings).GetProperties().Where(p => p.CanRead && p.CanWrite))
            property.SetValue(destination, property.GetValue(source));
    }

    private string GetDraftSettingValue(string tag) => KeyboardHotkeyBindingManager.GetSettingValue(_draftSettings, ParseAction(tag));

    private void ResetDraftSettings()
    {
        _discardingChanges = true;
        _isLoadingSettings = true;
        try
        {
            _draftSettings = _settings with { };
            NormalizeDraftValues();
            LoadSettingsToUi();
            _appliedSnapshot = _draftSettings with { };
            ApplyButton.IsEnabled = false;
        }
        finally { _discardingChanges = false; _isLoadingSettings = false; }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isExiting) return;
        if (_capturingBox is not null) EndHotkeyCapture();
        _positionCapture?.Dispose();
        if (_draftSettings != _appliedSnapshot)
        {
            var choice = MessageBox.Show(this, "存在尚未应用的更改。\n\n是：应用并继续关闭\n否：放弃更改并继续关闭\n取消：返回设置窗口", "未应用的更改", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (choice == MessageBoxResult.Yes)
            {
                ApplySettings_Click(this, new RoutedEventArgs());
                if (_draftSettings != _appliedSnapshot) { e.Cancel = true; return; }
            }
            else ResetDraftSettings();
        }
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
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaximizeButtonGlyph();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeButtonGlyph() => MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    public void ShowSettings()
    {
        // A tray/menu command can still be queued while the app is shutting down. Showing a
        // window that has already been closed throws "关闭窗口后，无法设置可见性…", which used to
        // surface as an "运行异常" dialog on exit. A closed window is gone from Application.Windows.
        if (_isExiting || Application.Current is null || !Application.Current.Windows.Cast<Window>().Contains(this)) return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void RequestApplicationExit(bool isSessionEnding = false)
    {
        if (_isExiting) return;
        _isExiting = true;
        _recoveryCancellation?.Cancel();
        _positionCapture?.Dispose();
        _hotkeyService.Dispose();
        _volumeService.Dispose();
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
