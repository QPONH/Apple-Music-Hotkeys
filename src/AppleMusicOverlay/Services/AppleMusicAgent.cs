using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using WinRT;
using Windows.Foundation;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace AppleMusicOverlay.Services;

// Local Apple Music for Windows bridge. The interface order and IIDs come from
// AMP.Core.winmd and AppxManifest.xml. These are not a public Apple SDK.
internal sealed class AppleMusicAgent : IDisposable
{
    private static readonly Guid MusicClass = new("68E7097C-F969-4006-AAC3-95115F0ED1C4");
    private static readonly Guid Library = new("F707A913-E0CE-4FD4-BCE3-425DD153285B");
    private static readonly Guid ProxyFactory = new("D5F569D0-593B-101A-B569-08002B2DBF7A");
    private const string Family = "AppleInc.AppleMusicWin_nzyj5cx40ttqa";
    private const string ProxyFile = "AMPLibraryAgent.Proxies.dll";
    private static readonly object ProxyLock = new();
    private static string? _proxySource;
    private nint _library;
    private bool _setup;
    private static long _serial = DateTime.UtcNow.Ticks;

    internal static bool IsInstalledProcess(Process process)
    {
        // Process.Handle requests full access, which can fail even when Windows
        // permits querying the package identity of the running player.
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, process.Id);
        if (handle.IsInvalid) return false;
        uint capacity = 128;
        var family = new StringBuilder((int)capacity);
        return GetPackageFamilyName(handle, ref capacity, family) == 0
            && family.ToString().Equals(Family, StringComparison.OrdinalIgnoreCase);
    }

    // Use Apple's own signed proxy, never load a DLL by bare name. COM registration
    // is process-local. Windows can deny direct loading from a Store package, so
    // keep a single verified local copy in the app's cache in that case.
    private static void EnsureProxy(string source)
    {
        lock (ProxyLock)
        {
            if (_proxySource == source) return;
            if (_proxySource != null) throw new InvalidOperationException("Apple Music 已更新，请重启 MusicFloat。");
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("后台播放需要 x64 版本。");

            nint module;
            try { module = NativeLibrary.Load(source); }
            catch (DllNotFoundException)
            {
                using var original = File.OpenRead(source);
                if (original.Length is < 1 or > 4194304) throw new InvalidDataException("Apple Music 通信组件异常。");
                byte[] content = new byte[original.Length];
                original.ReadExactly(content);
                string dir = Path.Combine(AppPaths.SettingsDirectory, "AppleProxy");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, ProxyFile);
                if (!File.Exists(path) || !SameContent(path, content))
                {
                    string temporary = Path.Combine(dir, Path.GetRandomFileName());
                    try
                    {
                        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            output.Write(content);
                        File.Move(temporary, path, true);
                    }
                    finally { File.Delete(temporary); }
                }
                using var guard = File.OpenRead(path);
                if (!SameContent(path, content)) throw new InvalidDataException("Apple Music 通信组件校验失败。");
                module = NativeLibrary.Load(path);
            }

            var getFactory = Marshal.GetDelegateForFunctionPointer<GetClass>(
                NativeLibrary.GetExport(module, "DllGetClassObject"));
            Check(getFactory(Library, ProxyFactory, out var proxy), "获取通信组件");
            try
            {
                Check(CoRegisterClassObject(Library, proxy, 1, 1, out _), "注册进程内代理");
                Check(CoRegisterPSClsid(Library, Library), "绑定资料库代理");
                Check(CoRegisterPSClsid(MusicClass, Library), "绑定音乐代理");
                _proxySource = source;
            }
            finally { Marshal.Release(proxy); }
        }

        static bool SameContent(string file, byte[] expected) =>
            new FileInfo(file).Length == expected.Length && File.ReadAllBytes(file).AsSpan().SequenceEqual(expected);
    }

    // The processes and even the top-level window can exist during startup or
    // behind a fatal dialog. Even PlayQueueToggleButton is enabled on the
    // startup shell. Volume and shuffle become enabled after library startup.
    // UI Automation is synchronous. Keep at most one query in flight if
    // WinUI hangs, and let queue detection and hotkeys stop waiting for it.
    private static readonly SemaphoreSlim WindowProbe = new(1, 1);
    private static async Task<bool> ControlsReadyAsync(Process player, CancellationToken token)
    {
        player.Refresh();
        nint window = player.MainWindowHandle;
        if (window == 0 || player.HasExited) return false;
        int pid = player.Id;
        if (!WindowProbe.Wait(0, token)) return false;
        var probe = Task.Run(() =>
        {
            try { return ProbeControls(window, pid, ChildWindows(window), ControlsReady); }
            finally { WindowProbe.Release(); }
        });
        try { return await probe.WaitAsync(TimeSpan.FromMilliseconds(500), token); }
        catch (TimeoutException) { return false; }
    }

    // On another virtual desktop the top-level UIA tree may contain only the
    // caption buttons. The WinUI content HWND still exposes the player controls.
    internal static bool ProbeControls(nint window, int pid,
        IEnumerable<(nint Handle, int Pid, string Class)> children, Func<nint, int, bool> ready)
    {
        if (ready(window, pid)) return true;
        foreach (var child in children)
        {
            if (child.Pid != pid || child.Class is not
                ("Microsoft.UI.Content.DesktopChildSiteBridge" or "InputSiteWindowClass")) continue;
            if (ready(child.Handle, pid)) return true;
        }
        return false;
    }

    private static IEnumerable<(nint, int, string)> ChildWindows(nint window)
    {
        var handles = new List<nint>();
        EnumChildWindows(window, (child, _) => { handles.Add(child); return true; }, 0);
        var name = new StringBuilder(128);
        foreach (var child in handles)
        {
            if (GetWindowThreadProcessId(child, out int pid) != 0 && GetClassName(child, name, name.Capacity) > 0)
                yield return (child, pid, name.ToString());
        }
    }

    private static bool ControlsReady(nint window, int pid)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            if (root.Current.ProcessId != pid) return false;
            var id = AutomationElement.AutomationIdProperty;
            var control = root.FindFirst(TreeScope.Descendants, new AndCondition(
                new OrCondition(new PropertyCondition(id, "VolumeButton"),
                    new PropertyCondition(id, "ShuffleButton"),
                    new PropertyCondition(id, "TransportControl_PlayPauseStop")),
                new PropertyCondition(AutomationElement.IsEnabledProperty, true)));
            return control?.Current.ProcessId == pid;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or ArgumentException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // WinUI may expose only the three title bar buttons to UI Automation.
    // Never accept a browser or the system's default session as evidence.
    internal static bool IsPlayerSource(string? source) =>
        string.Equals(source, "AppleMusic.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "AppleMusic", StringComparison.OrdinalIgnoreCase) ||
        source?.StartsWith(Family + "!", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool SessionReady(PlaybackStatus status, bool controllable,
        DateTimeOffset updated, DateTimeOffset started, DateTimeOffset now)
    {
        if (!controllable || status is not (PlaybackStatus.Playing or PlaybackStatus.Paused)) return false;
        // Some builds report FILETIME zero. Allow a closing session from the
        // previous process to disappear before accepting an undated one.
        return updated <= DateTimeOffset.FromFileTime(0)
            ? now - started >= TimeSpan.FromSeconds(5)
            : updated >= started;
    }

    private static async Task<bool> MediaReadyAsync(Process player, Process agent, CancellationToken token)
    {
        try
        {
            var started = new DateTimeOffset(player.StartTime > agent.StartTime ? player.StartTime : agent.StartTime);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(350);
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask(timeout.Token).WaitAsync(timeout.Token);
            foreach (var session in manager.GetSessions())
            {
                if (!IsPlayerSource(session.SourceAppUserModelId)) continue;
                var info = session.GetPlaybackInfo();
                var controls = info?.Controls;
                if (info == null || controls == null) continue;
                if (SessionReady(info.PlaybackStatus,
                    controls.IsPlayEnabled || controls.IsPauseEnabled || controls.IsPlayPauseToggleEnabled,
                    session.GetTimelineProperties()?.LastUpdatedTime ?? default, started, DateTimeOffset.Now)) return true;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or TimeoutException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
        return false;
    }

    internal static async Task<AppleMusicAgent> ConnectAsync(Process player, Process agent, CancellationToken token,
        bool hotkey = false)
    {
        token.ThrowIfCancellationRequested();
        if (player.ProcessName != "AppleMusic" || !IsInstalledProcess(player))
            throw new InvalidOperationException("Apple Music 尚未就绪，请等待主界面的播放控件可用。");
        if (!IsInstalledProcess(agent) || agent.ProcessName != "AMPLibraryAgent")
            throw new InvalidOperationException("未找到 Apple Music 资料库服务。");

        // Only retry read-only probes, never registration or a command.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (await MediaReadyAsync(player, agent, token) || await ControlsReadyAsync(player, token)) break;
            if (!hotkey || attempt >= 2)
                throw new InvalidOperationException("未检测到 Apple Music 的可用媒体会话或已启用的播放控件。");
            await Task.Delay(100, token);
        }
        token.ThrowIfCancellationRequested();
        if (player.HasExited || agent.HasExited) throw new InvalidOperationException("Apple Music 已重新启动。");
        return new AppleMusicAgent(player, agent, token);
    }

    private AppleMusicAgent(Process player, Process agent, CancellationToken token)
    {
        string? folder = Path.GetDirectoryName(agent.MainModule?.FileName);
        if (string.IsNullOrEmpty(folder)) throw new InvalidOperationException("Apple Music 资料库服务正在启动。");
        EnsureProxy(Path.Combine(folder, ProxyFile));
        try
        {
            Guid unknown = new("00000000-0000-0000-C000-000000000046");
            Check(CoCreateInstance(MusicClass, 0, 4, unknown, out var instance), "激活资料库服务");
            try
            {
                var iid = Library;
                Check(Marshal.QueryInterface(instance, ref iid, out _library), "查询资料库接口");
            }
            finally { Marshal.Release(instance); }
            Check(Method<Setup>(9)(_library, Environment.ProcessId, out int server, out int status), "建立资料库连接");
            if (status != 0) throw new InvalidOperationException($"Apple Music 连接失败（{status}）。");
            _setup = true;
            if (server != agent.Id || agent.HasExited) throw new InvalidOperationException("Apple Music 服务已重启。");
            // This call selects the music domain for queue and hotkey commands.
            // If sent before Apple Music registers, it claims the first client
            // slot and the real player fails with 9039. Never use it as a probe.
            token.ThrowIfCancellationRequested();
            if (player.HasExited || agent.HasExited) throw new InvalidOperationException("Apple Music 已重新启动。");
            Check(Method<Starting>(11)(_library, 1, out var reply), "选择音乐资料库");
            WindowsDeleteString(reply);
        }
        catch { Dispose(); throw; }
    }

    internal async Task<AppleQueueState> ReadAsync(CancellationToken token) =>
        (await SendAsync(5031, 0, token)).Queue();

    internal Task PlayAsync(ulong queueItem, CancellationToken token) =>
        SendAsync(queueItem == 0 ? 5001 : 5033, queueItem, token);

    internal Task SkipAsync(bool next, CancellationToken token) => SendAsync(next ? 5007 : 5006, 0, token);
    internal Task PauseAsync(CancellationToken token) => SendAsync(5002, 0, token);
    internal Task VolumeAsync(double value, CancellationToken token) =>
        SendAsync(5015, 0, token, Math.Clamp(value, 0, 1));

    private async Task<AppleQueueData> SendAsync(int command, ulong item, CancellationToken token, double? volume = null)
    {
        token.ThrowIfCancellationRequested();
        string args = item == 0 ? "" : $"<key>pqiID</key><integer>{item}</integer>";
        if (volume.HasValue)
            args = FormattableString.Invariant($"<key>volume</key><real>{volume.Value:R}</real>");
        string plist = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
            <key>cid</key><integer>{Interlocked.Increment(ref _serial)}</integer>
            <key>subsystem-id</key><integer>2</integer>
            <key>command-id</key><integer>{command}</integer>
            <key>dbid</key><integer>0</integer>
            <key>command-params</key><dict>{args}</dict>
            </dict></plist>
            """;
        string request = Convert.ToHexString(Encoding.UTF8.GetBytes(plist));
        Check(WindowsCreateString(request, request.Length, out var input), "构建请求");
        nint ptr;
        try { Check(Method<Exec>(19)(_library, input, out ptr), "发送请求"); }
        finally { WindowsDeleteString(input); }
        if (ptr == 0) throw new InvalidOperationException("Apple Music 未返回结果。");
        IAsyncOperation<string> op;
        try { op = MarshalInterface<IAsyncOperation<string>>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
        string reply = await op.AsTask(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        if (reply.Length > 64 * 1024 * 1024) throw new InvalidDataException("Apple Music 队列过大。");
        return new AppleQueueData(Convert.FromHexString(reply));
    }

    private T Method<T>(int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(_library), slot * IntPtr.Size));

    public void Dispose()
    {
        if (_library == 0) return;
        // Only release this client. MediaAppQuitting is application-wide and would
        // disconnect the real player, which owns the library and playback engine.
        try { if (_setup) Method<Cleanup>(10)(_library, Environment.ProcessId, out _); }
        finally { Marshal.Release(_library); _library = 0; }
    }

    internal static string ConnectionHint(int hr, bool admin) => hr switch
    {
        unchecked((int)0x80040154) or unchecked((int)0x80070005) when admin =>
            "MusicFloat 正以管理员身份运行。请从托盘退出，取消兼容性中的管理员设置，或移到新文件夹后普通双击启动。",
        unchecked((int)0x80040154) =>
            "请确认两个程序由同一 Windows 用户普通启动。若仍失败，请在 Windows 应用设置中修复 Apple Music。",
        unchecked((int)0x80070005) => "请确认两个程序由同一 Windows 用户普通启动。",
        _ => ""
    };

    private static void Check(int hr, string stage)
    {
        if (hr >= 0) return;
        var cause = Marshal.GetExceptionForHR(hr, new IntPtr(-1))!;
        using var identity = WindowsIdentity.GetCurrent();
        bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        string hint = ConnectionHint(hr, admin);
        throw new COMException($"Apple Music {stage}失败（0x{hr:X8}）。{(hint.Length > 0 ? hint : cause.Message)}", hr);
    }
    private delegate int GetClass(in Guid cls, in Guid iid, out nint obj);
    private delegate int Setup(nint self, int pid, out int server, out int status);
    private delegate int Starting(nint self, int kind, out nint reply);
    private delegate int Exec(nint self, nint request, out nint operation);
    private delegate int Cleanup(nint self, int pid, out int status);

    private delegate bool EnumWindowProc(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowProc callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, StringBuilder name);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid cls, nint outer, int ctx, in Guid iid, out nint obj);
    [DllImport("ole32.dll")] private static extern int CoRegisterClassObject(in Guid cls, nint proxy, int ctx, int flags, out uint cookie);
    [DllImport("ole32.dll")] private static extern int CoRegisterPSClsid(in Guid iid, in Guid cls);
    [DllImport("combase.dll")] private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string s, int len, out nint str);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint str);
}


