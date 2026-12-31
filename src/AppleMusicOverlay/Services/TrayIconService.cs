using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace AppleMusicOverlay.Services;

/// <summary>
/// Owns the notification-area icon through a direct <c>Shell_NotifyIcon</c> call instead of
/// <see cref="Forms.NotifyIcon"/>, because WinForms reports success even when the shell
/// rejects the icon (for example with ERROR_ACCESS_DENIED while the taskbar is starting up).
/// Every registration attempt is checked and retried until the shell accepts it.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const string Tooltip = "MusicFloat";
    private const string IconFileName = "MusicFloat.ico";

    private const uint CallbackMessage = 0x8001; // WM_APP + 1

    private const uint NIM_ADD = 0x0;
    private const uint NIM_MODIFY = 0x1;
    private const uint NIM_DELETE = 0x2;
    private const uint NIM_SETVERSION = 0x4;

    private const uint NIF_MESSAGE = 0x1;
    private const uint NIF_ICON = 0x2;
    private const uint NIF_TIP = 0x4;
    private const uint NIF_INFO = 0x10;

    private const uint NOTIFYICON_VERSION_4 = 4;
    private const uint NIIF_INFO = 0x1;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private readonly Window _owner;
    private readonly Action _openSettings;
    private readonly Action _exitApplication;
    private readonly DispatcherTimer _retryTimer;
    private readonly uint _iconId = (uint)Environment.ProcessId;
    private HwndSource? _messageWindow;
    private Forms.ContextMenuStrip? _menu;
    private Icon? _icon;
    private int _taskbarCreatedMessage;
    private int _retryCount;
    private bool _iconAvailable;
    private bool _disposed;

    public TrayIconService(Window owner, Action openSettings, Action exitApplication)
    {
        _owner = owner;
        _openSettings = openSettings;
        _exitApplication = exitApplication;

        _retryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _retryTimer.Tick += (_, _) => RetryRegister();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        TryRegister();
    }

    /// <summary>True once the shell has really accepted the icon.</summary>
    public bool IsIconAvailable => _iconAvailable;

    /// <summary>Drops and re-adds the icon; safe to call at any time.</summary>
    private void EnsureVisible()
    {
        if (_disposed) return;
        RemoveIcon();
        _icon?.Dispose();
        _icon = null;
        TryRegister();
    }

    /// <summary>Balloon tip used once to point the user at a possibly hidden tray icon.</summary>
    public bool TryShowBalloon(string title, string text)
    {
        if (_disposed || !_iconAvailable) return false;
        try
        {
            var data = CreateData();
            data.uFlags = NIF_INFO;
            data.szInfoTitle = Truncate(title, 63);
            data.szInfo = Truncate(text, 255);
            data.dwInfoFlags = NIIF_INFO;
            if (Shell_NotifyIcon(NIM_MODIFY, ref data)) return true;
            CrashLog.Write(new Win32Exception(Marshal.GetLastWin32Error()), "TrayIcon:Balloon");
            return false;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Balloon");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retryTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        RemoveIcon();
        if (_messageWindow is not null)
        {
            _messageWindow.RemoveHook(ShellMessageHook);
            _messageWindow.Dispose();
            _messageWindow = null;
        }
        _menu?.Dispose();
        _menu = null;
        _icon?.Dispose();
        _icon = null;
    }

    private void RetryRegister()
    {
        if (_disposed || _iconAvailable) return;
        if (++_retryCount == 30) _retryTimer.Interval = TimeSpan.FromSeconds(30);
        TryRegister();
    }

    private void TryRegister()
    {
        if (_disposed) return;
        try
        {
            if (_messageWindow is null) CreateShellMessageWindow();
            if (_menu is null) _menu = BuildMenu();
            _icon ??= LoadAppIcon(Forms.SystemInformation.SmallIconSize);

            var data = CreateData();
            data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            data.uCallbackMessage = CallbackMessage;
            data.hIcon = _icon.Handle;
            data.szTip = Tooltip;
            if (!Shell_NotifyIcon(NIM_ADD, ref data))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // NOTIFYICON_VERSION_4 gives us click coordinates and lets balloons use the
            // modern (toast) presentation.
            var version = CreateData();
            version.uFlags = 0;
            version.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref version);

            _iconAvailable = true;
            _retryTimer.Stop();
            _retryCount = 0;
            _retryTimer.Interval = TimeSpan.FromSeconds(2);
        }
        catch (Exception ex)
        {
            _iconAvailable = false;
            if (!_retryTimer.IsEnabled)
            {
                CrashLog.Write(ex, "TrayIcon:Register");
                _retryTimer.Start();
            }
        }
    }

    private void RemoveIcon()
    {
        if (!_iconAvailable) return;
        try
        {
            var data = CreateData();
            data.uFlags = 0;
            Shell_NotifyIcon(NIM_DELETE, ref data);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Remove");
        }
        finally
        {
            _iconAvailable = false;
        }
    }

    private NOTIFYICONDATAW CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _messageWindow?.Handle ?? IntPtr.Zero,
        uID = _iconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
        guidItem = Guid.Empty
    };

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..max];

    private void CreateShellMessageWindow()
    {
        // Explorer broadcasts TaskbarCreated only to top-level windows, not HWND_MESSAGE.
        var parameters = new HwndSourceParameters("MusicFloatTrayMessageWindow")
        {
            Width = 0, Height = 0, WindowStyle = 0, ExtendedWindowStyle = 0x80 // hidden tool window
        };
        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(ShellMessageHook);
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
    }

    private IntPtr ShellMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            // Explorer restarted: the old icon is gone, register it again.
            _iconAvailable = false;
            TryRegister();
            return IntPtr.Zero;
        }
        if ((uint)msg != CallbackMessage) return IntPtr.Zero;

        uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
        switch ((int)evt)
        {
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
                PostToOwner(_openSettings);
                handled = true;
                break;
            case WM_RBUTTONUP:
            case WM_CONTEXTMENU:
                ShowMenu();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        try
        {
            _menu ??= BuildMenu();
            // Required so the popup closes when the user clicks elsewhere.
            SetForegroundWindow(_messageWindow?.Handle ?? IntPtr.Zero);
            _menu.Show(Forms.Cursor.Position);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Menu");
        }
    }

    private sealed class TrayColors : Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(22, 31, 46);
        public override Color MenuBorder => Color.FromArgb(43, 57, 77);
        public override Color MenuItemSelected => Color.FromArgb(23, 61, 66);
        public override Color MenuItemBorder => MenuItemSelected;
        public override Color SeparatorDark => MenuBorder;
        public override Color SeparatorLight => MenuBorder;
    }

    private Forms.ContextMenuStrip BuildMenu()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        if (!Forms.SystemInformation.HighContrast)
        {
            menu.Renderer = new Forms.ToolStripProfessionalRenderer(new TrayColors());
            menu.ForeColor = Color.FromArgb(237, 244, 251);
        }
        menu.Items.Add(new Forms.ToolStripMenuItem("打开设置", null, (_, _) => PostToOwner(_openSettings)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("退出", null, (_, _) => PostToOwner(_exitApplication)));
        foreach (Forms.ToolStripItem item in menu.Items)
            if (item is Forms.ToolStripMenuItem) item.Padding = new Forms.Padding(12, 6, 12, 6);
        return menu;
    }

    private void PostToOwner(Action action)
    {
        if (_disposed || _owner.Dispatcher.HasShutdownStarted || _owner.Dispatcher.HasShutdownFinished) return;
        _owner.Dispatcher.BeginInvoke(action);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => PostToOwner(EnsureVisible);

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // DPI scaling and icon-size changes arrive as a general preference change; reload
        // the icon so the shell gets a frame at the new native size instead of a scaled one.
        if (e.Category == UserPreferenceCategory.General) PostToOwner(EnsureVisible);
    }

    private static Icon LoadAppIcon(System.Drawing.Size targetSize)
    {
        return LoadIconFromResource(targetSize)
            ?? LoadIconFromFile(targetSize)
            ?? LoadIconFromExecutable()
            ?? (Icon)SystemIcons.Application.Clone();
    }

    private static Icon? LoadIconFromResource(System.Drawing.Size targetSize)
    {
        try
        {
            var assembly = typeof(TrayIconService).Assembly;
            string? name = assembly.GetManifestResourceNames()
                .FirstOrDefault(candidate => candidate.EndsWith($"Assets.{IconFileName}", StringComparison.OrdinalIgnoreCase));
            if (name is null) return null;
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null) return null;
            return CreateSizedIcon(stream, targetSize);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Resource");
            return null;
        }
    }

    private static Icon? LoadIconFromFile(System.Drawing.Size targetSize)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", IconFileName);
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return CreateSizedIcon(stream, targetSize);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:File");
            return null;
        }
    }

    private static Icon? LoadIconFromExecutable()
    {
        try
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath)) return null;
            return Icon.ExtractAssociatedIcon(processPath);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "TrayIcon:Executable");
            return null;
        }
    }

    private static Icon CreateSizedIcon(Stream stream, System.Drawing.Size targetSize)
    {
        // Ask for the shell's small-icon size so Windows gets an image with native pixels.
        // A large-only (256 px) image is what makes a tray icon look empty on high DPI.
        return new Icon(stream, targetSize.Width, targetSize.Height);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATAW data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
