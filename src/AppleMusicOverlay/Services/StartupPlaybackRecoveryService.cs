using AppleMusicOverlay.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AppleMusicOverlay.Services;

internal enum StartupResult { AlreadyPlaying, Resumed, QueueStarted }

internal sealed class StartupPlaybackRecoveryService
{
    public Task<StartupResult> RunAsync(Func<bool> allowQueue, bool manual, CancellationToken token, int timeoutSeconds) =>
        Task.Run(async () =>
        {
            using var player = await WaitForProcessAsync("AppleMusic", manual ? 1 : 120, token);
            using var service = await WaitForProcessAsync("AMPLibraryAgent", manual ? 5 : 30, token);
            bool Playing()
            {
                if (player.HasExited || service.HasExited) throw new InvalidOperationException("Apple Music 已退出或重新启动。");
                return IsActive(player.Id, service.Id);
            }
            if (Playing()) return StartupResult.AlreadyPlaying;
            token.ThrowIfCancellationRequested();
            using var gate = new Mutex(false, @"Local\MusicFloat.AppleMusic.Playback", out bool first);
            if (!first) throw new InvalidOperationException("已有自动播放请求正在运行。");
            // Keep one connection while the queue loads. Retrying a queue read
            // must not repeat MediaAppStarting on every poll.
            AppleMusicAgent? agent = null;
            async Task<AppleQueueState> Read(CancellationToken ct)
            {
                agent ??= await AppleMusicAgent.ConnectAsync(player, service, ct);
                return await agent.ReadAsync(ct);
            }
            try
            {
                return await StartAsync(allowQueue, Read,
                    (item, ct) => agent!.PlayAsync(item, ct), Playing, Task.Delay, token, timeoutSeconds);
            }
            finally { agent?.Dispose(); }
        }, token);

    internal static async Task<Process> WaitForProcessAsync(string name, int tries, CancellationToken token)
    {
        using var self = Process.GetCurrentProcess();
        for (int i = 0; i < tries; i++)
        {
            if (i > 0) await Task.Delay(1000, token);
            token.ThrowIfCancellationRequested();
            Process? found = null;
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (found == null && p.SessionId == self.SessionId && AppleMusicAgent.IsInstalledProcess(p))
                        found = p;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { if (p != found) p.Dispose(); }
            }
            if (found != null) return found;
        }
        throw new InvalidOperationException(name == "AppleMusic" ? "请先启动 Windows 版 Apple Music。" : "资料库服务未就绪，请重启 Apple Music 后重试。");
    }

    internal static bool IsActive(int player, int agent)
    {
        using var audio = new MMDeviceEnumerator();
        foreach (var device in audio.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                var sessions = device.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    uint pid = session.GetProcessID;
                    if ((pid == agent || pid == player) && session.State == AudioSessionState.AudioSessionStateActive)
                        return true;
                }
            }
        }
        return false;
    }

    internal static async Task<StartupResult> StartAsync(Func<bool> allowQueue,
        Func<CancellationToken, Task<AppleQueueState>> read,
        Func<ulong, CancellationToken, Task> play, Func<bool> playing,
        Func<int, CancellationToken, Task> delay, CancellationToken token,
        int timeoutSeconds = OverlaySettings.DefaultQueueTimeout)
    {
        const int pollMs = 500;
        int maxPolls = timeoutSeconds * 1000 / pollMs;
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(token);
        readiness.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        Exception? lastFailure = null;
        bool receivedEmptyQueue = false;
        TimeoutException TimedOut()
        {
            string reason = lastFailure?.Message ?? (receivedEmptyQueue
                ? "已连接 Apple Music，但待播清单中没有可播放的歌曲。"
                : "尚未收到 Apple Music 的清单响应。");
            return new TimeoutException($"待播清单识别超时（{timeoutSeconds} 秒）。{reason}", lastFailure);
        }
        for (int attempt = 0; ; ++attempt)
        {
            token.ThrowIfCancellationRequested();
            if (readiness.IsCancellationRequested) throw TimedOut();
            if (playing()) return StartupResult.AlreadyPlaying;
            AppleQueueState state;
            try
            {
                // Probe immediately. Only queue reads may be retried, never Play.
                state = await read(readiness.Token);
                lastFailure = null;
                receivedEmptyQueue = state == default;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && readiness.IsCancellationRequested)
            {
                throw TimedOut();
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException ||
                 ex is COMException && ex.HResult != unchecked((int)0x80070005))
            {
                token.ThrowIfCancellationRequested();
                lastFailure = ex;
                if (attempt >= maxPolls || readiness.IsCancellationRequested) throw TimedOut();
                state = default;
            }
            token.ThrowIfCancellationRequested();
            if (readiness.IsCancellationRequested) throw TimedOut();
            if (playing()) return StartupResult.AlreadyPlaying;
            if (state.Current != 0 || state.Next != 0)
            {
                if (state.Current == 0 && !allowQueue())
                    throw new InvalidOperationException("没有可续播的曲目。请勾选允许播放待播清单第一首。");
                // Play resumes an existing current item. Only address a specific queue
                // item if there is no current song. Never toggle or skip on timeout.
                bool resume = state.Current != 0;
                token.ThrowIfCancellationRequested();
                if (readiness.IsCancellationRequested) throw TimedOut();
                await play(resume ? 0 : state.Next, token);
                for (int i = 0; i < 48; ++i)
                {
                    await delay(250, token);
                    if (playing()) return resume ? StartupResult.Resumed : StartupResult.QueueStarted;
                }
                throw new TimeoutException("已请求播放，12 秒内未检测到 Apple Music 音频输出。");
            }
            if (attempt >= maxPolls) throw TimedOut();
            try { await delay(pollMs, readiness.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && readiness.IsCancellationRequested)
            {
                throw TimedOut();
            }
        }
    }
}


