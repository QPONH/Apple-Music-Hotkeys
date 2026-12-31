namespace AppleMusicOverlay.Models;

public sealed record OverlaySettings
{
    public int SchemaVersion { get; set; } = 7;
    public string LyricsPriority { get; set; } = "";
    private int _lyricsSidePadding = 6;
    private int _lyricsColumnGap = 4;
    public int LyricsSidePadding
    {
        get => _lyricsSidePadding;
        set => _lyricsSidePadding = Math.Clamp(value, -36, 36);
    }
    public int LyricsColumnGap
    {
        get => _lyricsColumnGap;
        set => _lyricsColumnGap = Math.Clamp(value, -40, 40);
    }
    public bool LyricsEnabled { get; set; }
    public double LyricsFontSize { get; set; } = 26;
    public const double DefaultTranslationSize = 16;
    public const double MinTranslationSize = 8;
    public const double MaxTranslationSize = 96;
    public static double NormalizeTranslationSize(double value) => double.IsFinite(value)
        ? Math.Clamp(value, MinTranslationSize, MaxTranslationSize) : DefaultTranslationSize;

    /// <summary>Base font size used by lyric translations, independently of the source lyric size.</summary>
    public double LyricsTranslationFontSize { get; set; } = DefaultTranslationSize;
    /// <summary>Overall opacity of the lyrics overlay (0.05 - 1.0).</summary>
    public double LyricsOpacity { get; set; } = 1.0;
    /// <summary>Hex foreground color of the lyric text, e.g. "#FFFFFF".</summary>
    public string LyricsColor { get; set; } = "#FFFFFF";
    public string LyricsCurrentColor { get; set; } = "#FFFFFF";
    public string LyricsNextColor { get; set; } = "#B8C0CC";
    public string LyricsAlignment { get; set; } = "Center";
    public string LyricsOrientation { get; set; } = "Horizontal";
    public string LyricsVerticalAlignment { get; set; } = "Center";
    /// <summary>Horizontal anchor of the lyric block in vertical mode: Left, Center or Right.</summary>
    public string LyricsVerticalAnchor { get; set; } = "Center";
    /// <summary>Vertical layout: RightStacked, Diagonal (upper-left/current and lower-right/next), or RightAligned (fixed right alignment with a larger sentence gap).</summary>
    public string LyricsWordVerticalLayout { get; set; } = "RightStacked";
    public string LyricsNonWordVerticalLayout { get; set; } = "Diagonal";
    /// <summary>Controls whether the next lyric is displayed, hidden, or replaced with the current line's translation.</summary>
    public string LyricsNextLineMode { get; set; } = "NextLine";
    public bool LyricsTranslationEnabled { get; set; }
    public string LyricsHorizontalTranslationLayout { get; set; } = "BottomRightSmall";
    /// <summary>Where translations are placed in the right-aligned vertical lyric layout.</summary>
    public string LyricsVerticalTranslationLayout { get; set; } = "BottomSmall";
    public int LyricsOffsetMilliseconds { get; set; }
    public bool LyricsBackgroundEnabled { get; set; } = true;
    public double LyricsWindowWidth { get; set; } = 620;
    public double LyricsWindowHeight { get; set; } = 180;
    public double? LyricsWindowLeft { get; set; }
    public double? LyricsWindowTop { get; set; }
    public bool CloseToTray { get; set; } = true;
    /// <summary>Set after the one-time hint that points at the notification area has been shown.</summary>
    public bool TrayHintShown { get; set; }
    // Read the pre-14.95 compatibility preference once. New settings omit this field.
    [System.Text.Json.Serialization.JsonPropertyName("SoftwareRendering")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacySoftwareRendering { get; set; }
    public bool HideWindowOnStartup { get; set; }
    public bool StartWithWindows { get; set; }
    public bool StartupPlaybackRecovery { get; set; }
    public bool AllowQueueFallback { get; set; } = true;
<<<<<<< HEAD
    public const int DefaultQueueTimeout = 30;
    public const int DefaultPlaylistTimeout = 4;
    public const int MaxTimeout = 600;
    private int _queueTimeout = DefaultQueueTimeout;
    private int _playlistTimeout = DefaultPlaylistTimeout;
    public int QueueTimeoutSeconds
    {
        get => _queueTimeout;
        set => _queueTimeout = Math.Clamp(value, 1, MaxTimeout);
    }
    public int PlaylistTimeoutSeconds
    {
        get => _playlistTimeout;
        set => _playlistTimeout = Math.Clamp(value, 1, MaxTimeout);
    }
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
    public string KeyboardPrevious { get; set; } = "Ctrl+Shift+Left";
    public string KeyboardNext { get; set; } = "Ctrl+Shift+Right";
    public string KeyboardToggle { get; set; } = "Ctrl+Shift+Space";
    public string KeyboardVolumeUp { get; set; } = "Ctrl+Shift+Up";
    public string KeyboardVolumeDown { get; set; } = "Ctrl+Shift+Down";
}

