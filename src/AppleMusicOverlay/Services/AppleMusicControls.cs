using AppleMusicOverlay.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace AppleMusicOverlay.Services;

internal sealed class AppleMusicControls : IDisposable
{
    // A null action checks the connection on the same worker without controlling playback.
    private sealed record Request(AppAction? Action, long Time, TaskCompletionSource<string?> Reply);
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

    internal Task<string?> ExecuteAsync(AppAction action) => Enqueue(action);
    internal Task<string?> CheckConnectionAsync() => Enqueue(null);

    private Task<string?> Enqueue(AppAction? action)
    {
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_stop.IsCancellationRequested || !_commands.TryAdd(new(action, Environment.TickCount64, reply)))
            reply.TrySetResult(null);
        return reply.Task;
    }

    private void Worker()
    {
        try
        {
            foreach (var request in _commands.GetConsumingEnumerable(_stop.Token))
            {
                try
                {
                    // Don't replay accumulated input after a stall.
                    if (Environment.TickCount64 - request.Time > 500) { request.Reply.TrySetResult(null); continue; }
                    request.Reply.TrySetResult(RunAsync(request, _stop.Token).GetAwaiter().GetResult());
                }
                catch (Exception ex)
                {
                    request.Reply.TrySetException(ex);
                    Close();
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Close();
            while (_commands.TryTake(out var pending)) pending.Reply.TrySetResult(null);
        }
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
    private async Task<string?> RunAsync(Request request, CancellationToken token)
    {
        if (_agent == null || _server!.HasExited || _player!.HasExited)
        {
            Close();
            _player = await StartupPlaybackRecoveryService.WaitForProcessAsync("AppleMusic", 1, token);
            _server = await StartupPlaybackRecoveryService.WaitForProcessAsync("AMPLibraryAgent", 1, token);
            _agent = new AppleMusicAgent(_server);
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
            case null:
                return DescribeQueue(await _agent.ReadAsync(token));
            case AppAction.VolumeDown:
            case AppAction.VolumeUp:
                if (_volumeDirection == request.Action && request.Time - _lastVolume < 100) return null;
                var saved = ReadSavedVolume();
                if (saved != _lastSaved || !_volume.HasValue) _volume = _lastSaved = saved;
                var target = Step(_volume.Value, request.Action == AppAction.VolumeUp);
                await _agent.VolumeAsync(target, token);
                _volume = target;
                _lastVolume = request.Time;
                _volumeDirection = request.Action;
                return $"Apple Music 音量指令：{target:P0}";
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
        return null;
    }

    internal static double Step(double value, bool up) => Math.Clamp(value + (up ? .05 : -.05), 0, 1);

    internal static string DescribeQueue(AppleQueueState state) => state switch
    {
        { Current: > 0 } => "连接正常，已读到当前曲目。",
        { Next: > 0 } => "连接正常，只有待播歌曲。自动播放需要勾选首曲选项。",
        _ => "连接正常，当前没有可播放的歌曲。请先在 Apple Music 中添加待播歌曲。"
    };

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

