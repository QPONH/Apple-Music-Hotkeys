using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // A non-interactive distribution check. No hotkeys, tray, startup changes or user data.
        if (e.Args is ["--self-test"])
        {
            using var icon = typeof(App).Assembly.GetManifestResourceStream("AppleMusicOverlay.Assets.MusicFloat.ico");
            var label = new System.Windows.Controls.TextBlock { Text = "MusicFloat" };
            label.Measure(new Size(200, 100));
            Shutdown(icon is { Length: > 0 } && label.DesiredSize.Width > 0 ? 0 : 1);
            return;
        }
        // One-shot playback is independent of the settings window and tray instance.
        if (e.Args is ["--play-once"])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = PlayOnceAsync();
            return;
        }
        _singleInstanceMutex = new Mutex(true, @"Local\MusicFloatAppleMusicHotkeys_SingleInstance", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            MessageBox.Show("MusicFloat 已经在运行中，无需重复启动。", "MusicFloat", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        // Install crash reporting before creating the main window. Recoverable UI
        // exceptions are logged and kept from terminating the entire tray app.
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashLog.Write(args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown fatal error"), "AppDomain.UnhandledException");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashLog.Write(args.Exception, "TaskScheduler.UnobservedTaskException");
            args.SetObserved();
        };
        // A GPU driver fault kills the process without any managed exception (no crash.log entry),
        // so software rendering is offered as an opt-in escape hatch under 设置 → 通用.
        var settings = new OverlaySettingsService().Load();
        try
        {
            if (settings.SoftwareRendering)
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Startup:RenderMode");
        }

        base.OnStartup(e);
        SessionEnding += App_SessionEnding;

        // Create the window by hand instead of StartupUri: a window that has to start hidden must
        // never be shown at all, otherwise it flashes on screen for a frame before hiding to the
        // tray.
        try
        {
            var window = new MainWindow(settings);
            MainWindow = window;
            if (window.PrepareStartup()) window.Show();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Startup:MainWindow");
            MessageBox.Show("程序启动失败：" + ex.Message, "MusicFloat", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private async Task PlayOnceAsync()
    {
        int exit = 0;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var options = new OverlaySettingsService().Load() with { RecoveryWaitSeconds = 0 };
            await new StartupPlaybackRecoveryService().RunAsync(options, manual: true, timeout.Token);
        }
        catch (Exception error)
        {
            CrashLog.Write(error, "PlayOnce");
            exit = 1;
        }
        Shutdown(exit);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex) _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception, "DispatcherUnhandledException");
        e.Handled = true;
        try
        {
            MessageBox.Show("程序遇到异常，但已记录日志并尝试继续运行。\n日志位置：" + CrashLog.LogPath + "\n\n" + e.Exception.Message,
                "MusicFloat 运行异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* Do not let error reporting cause a second crash. */ }
    }

    private void App_SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        if (MainWindow is MainWindow mainWindow) mainWindow.RequestApplicationExit(isSessionEnding: true);
    }
}

