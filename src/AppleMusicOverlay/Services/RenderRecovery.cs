using System.IO;
using System.Windows.Interop;
using System.Windows.Media;

namespace AppleMusicOverlay.Services;

// WPF normally selects the fastest supported path. A native driver crash can
// end the process before a managed handler runs, so guard the first frame.
internal sealed class RenderRecovery
{
    private readonly string _path = Path.Combine(AppPaths.SettingsDirectory, "render-startup");
    private readonly string _version = typeof(RenderRecovery).Assembly.GetName().Version!.ToString();
    private bool _pending;
    private bool _software;

    public void Begin(bool legacySoftware)
    {
        string state = "";
        try { if (File.Exists(_path)) state = File.ReadAllText(_path); }
        catch (Exception ex) { CrashLog.Write(ex, "Render:Read"); }

        if (state == "software " + _version)
        {
            UseSoftware(null);
            return;
        }
        if (legacySoftware || state == "retrying " + _version)
        {
            UseSoftware();
            return;
        }

        // A single interrupted launch might simply be a power loss. Use software
        // for one session, then try the default once before keeping the fallback.
        if (state == "starting " + _version)
        {
            UseSoftware("retry");
            return;
        }
        _pending = Mark(state == "retry " + _version ? "retrying" : "starting");
    }

    public void Complete()
    {
        if (!_pending) return;
        _pending = false;
        try { File.Delete(_path); }
        catch (Exception ex) { CrashLog.Write(ex, "Render:Clear"); }
    }

    public bool TryRecover(Exception? error)
    {
        for (; error != null; error = error.InnerException)
        {
            // UCEERR_RENDERTHREADFAILURE, DXGI device removed, hung or reset.
            if ((uint)error.HResult is 0x88980406 or 0x887A0005 or 0x887A0006 or 0x887A0007)
                return UseSoftware();
        }
        return false;
    }

    private bool UseSoftware(string? state = "software")
    {
        if (_software) return false;
        _pending = false;
        if (state != null) Mark(state);
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            _software = true;
            return true;
        }
        catch (Exception ex) { CrashLog.Write(ex, "Render:Software"); return false; }
    }

    private bool Mark(string state)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SettingsDirectory);
            File.WriteAllText(_path, state + " " + _version);
            return true;
        }
        catch (Exception ex) { CrashLog.Write(ex, "Render:Mark"); return false; }
    }
}
