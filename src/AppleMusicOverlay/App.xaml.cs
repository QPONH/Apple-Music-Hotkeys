using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AppleMusicOverlay.Services;

namespace AppleMusicOverlay;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private RenderRecovery? _renderRecovery;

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
        var settings = new OverlaySettingsService().Load();
        _renderRecovery = new RenderRecovery();
        _renderRecovery.Begin(settings.LegacySoftwareRendering);
        settings.LegacySoftwareRendering = false;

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
            Dispatcher.InvokeAsync(_renderRecovery.Complete, DispatcherPriority.ContextIdle);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Startup:MainWindow");
            _renderRecovery.TryRecover(ex);
            _renderRecovery.Complete();
            MessageBox.Show("程序启动失败：" + ex.Message, "MusicFloat", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private async Task PlayOnceAsync()
    {
        int exit = 0;
        try
        {
<<<<<<< HEAD
            var options = new OverlaySettingsService().Load();
            // Allow time for service startup and playback confirmation outside queue detection.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.QueueTimeoutSeconds + 20));
            await new StartupPlaybackRecoveryService().RunAsync(() => options.AllowQueueFallback, manual: true,
                timeout.Token, options.QueueTimeoutSeconds);
=======
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var options = new OverlaySettingsService().Load();
            await new StartupPlaybackRecoveryService().RunAsync(() => options.AllowQueueFallback, manual: true, timeout.Token);
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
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
        _renderRecovery?.Complete();
        if (_ownsMutex) _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception, "DispatcherUnhandledException");
        e.Handled = true;
        if (_renderRecovery?.TryRecover(e.Exception) == true) return;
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

