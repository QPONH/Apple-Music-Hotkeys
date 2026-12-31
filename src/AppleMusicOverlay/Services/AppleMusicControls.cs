using AppleMusicOverlay.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace AppleMusicOverlay.Services;

internal sealed class AppleMusicControls : IDisposable
{
    private readonly record struct Request(AppAction Action, long Time);
    public event Action<string>? Failed;
<<<<<<< HEAD
    public event Action? Recovered;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
    private readonly BlockingCollection<Request> _commands = new(16);
    private readonly CancellationTokenSource _stop = new();
    private Process? _server, _player;
    private AppleMusicAgent? _agent;
    private long _lastToggle, _lastVolume;
    private AppAction? _volumeDirection;
    private bool _requestedPlaying;
    private double? _volume, _lastSaved;
    private static readonly string Preferences = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Packages\AppleInc.AppleMusicWin_nzyj5cx40ttqa\LocalCache\Roaming\Apple Computer\Preferences\com.apple.AMPLibraryAgent.plist");

    private readonly Thread _worker;
    public AppleMusicControls()
    {
        _worker = new Thread(Worker) { IsBackground = true, Name = "MusicFloat playback" };
        _worker.Start();
    }

    internal void Enqueue(AppAction action)
    {
        if (!_stop.IsCancellationRequested) _commands.TryAdd(new(action, Environment.TickCount64));
    }

    private void Worker()
    {
<<<<<<< HEAD
        bool failed = false;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
        try
        {
            foreach (var request in _commands.GetConsumingEnumerable(_stop.Token))
            {
                try
                {
                    // Don't replay accumulated input after a stall.
                    if (Environment.TickCount64 - request.Time > 500) continue;
                    RunAsync(request, _stop.Token).GetAwaiter().GetResult();
<<<<<<< HEAD
                    if (failed) Recovered?.Invoke();
                    failed = false;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Close();
                    CrashLog.Write(ex, $"GlobalHotkey:{request.Action}");
<<<<<<< HEAD
                    failed = true;
=======
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
                    Failed?.Invoke($"快捷键执行失败：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { Close(); }
    }

    private void Close()
    {
        try { _agent?.Dispose(); }
        catch (Exception error) { CrashLog.Write(error, "Controls:Disconnect"); }
        _server?.Dispose();
        _player?.Dispose();
        _agent = null;
        _server = _player = null;
    }

    private int _volumePid;
    private async Task RunAsync(Request request, CancellationToken token)
    {
        if (_agent == null || _server!.HasExited || _player!.HasExited)
        {
            Close();
            _player = await StartupPlaybackRecoveryService.WaitForProcessAsync("AppleMusic", 1, token);
            _server = await StartupPlaybackRecoveryService.WaitForProcessAsync("AMPLibraryAgent", 1, token);
<<<<<<< HEAD
            _agent = await AppleMusicAgent.ConnectAsync(_player, _server, token, hotkey: true);
=======
            _agent = new AppleMusicAgent(_player, _server, token);
>>>>>>> b12747fc4eccc9173fd3dd27a8de2bd6e093f497
            if (_volumePid != _server.Id)
            {
                _volumePid = _server.Id;
                _volume = _lastSaved = null;
                _volumeDirection = null;
                _lastToggle = 0;
            }
        }

        switch (request.Action)
        {
            case AppAction.VolumeDown:
            case AppAction.VolumeUp:
                if (_volumeDirection == request.Action && request.Time - _lastVolume < 100) return;
                var saved = ReadSavedVolume();
                if (saved != _lastSaved || !_volume.HasValue) _volume = _lastSaved = saved;
                var target = Step(_volume.Value, request.Action == AppAction.VolumeUp);
                await _agent.VolumeAsync(target, token);
                _volume = target;
                _lastVolume = request.Time;
                _volumeDirection = request.Action;
                break;
            case AppAction.TogglePlayPause:
                // Audio sessions can remain active briefly after a successful pause.
                bool playing = _lastToggle != 0 && request.Time - _lastToggle < 1800
                    ? _requestedPlaying
                    : StartupPlaybackRecoveryService.IsActive(_player!.Id, _server!.Id);
                if (playing) await _agent.PauseAsync(token);
                else
                {
                    var queue = await _agent.ReadAsync(token);
                    if (queue.Current == 0 && queue.Next == 0) throw new InvalidOperationException("待播清单为空。");
                    await _agent.PlayAsync(queue.Current == 0 ? queue.Next : 0, token);
                }
                _requestedPlaying = !playing;
                _lastToggle = request.Time;
                break;
            case AppAction.PreviousTrack:
            case AppAction.NextTrack:
                await _agent.SkipAsync(request.Action == AppAction.NextTrack, token);
                _lastToggle = 0;
                break;
        }
    }

    internal static double Step(double value, bool up) => Math.Clamp(value + (up ? .05 : -.05), 0, 1);

    private static double ReadSavedVolume()
    {
        try
        {
            using var file = new FileStream(Preferences, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 4 * 1024 * 1024) throw new InvalidDataException();
            byte[] bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return AppleQueueData.ReadVolume(bytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            throw new InvalidOperationException("无法读取 Apple Music 音量，请先在播放器中调节一次音量。", ex);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _worker.Join(TimeSpan.FromSeconds(1));
    }
}

