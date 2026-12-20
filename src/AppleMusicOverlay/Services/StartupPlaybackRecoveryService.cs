using AppleMusicOverlay.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Diagnostics;

namespace AppleMusicOverlay.Services;

internal enum StartupResult { AlreadyPlaying, Resumed, QueueStarted }

internal sealed class StartupPlaybackRecoveryService
{
    public Task<StartupResult> RunAsync(OverlaySettings settings, bool manual, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var player = await WaitForProcessAsync("AppleMusic", manual ? 1 : 120, token);
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.RecoveryWaitSeconds, 0, 600)), token);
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
            using var agent = new AppleMusicAgent(service);
            return await StartAsync(settings.AllowQueueFallback, agent.ReadAsync, agent.PlayAsync, Playing, Task.Delay, token);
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

    internal static async Task<StartupResult> StartAsync(bool allowQueue,
        Func<CancellationToken, Task<AppleQueueState>> read,
        Func<ulong, CancellationToken, Task> play, Func<bool> playing,
        Func<int, CancellationToken, Task> delay, CancellationToken token)
    {
        for (int attempt = 0; ; ++attempt)
        {
            token.ThrowIfCancellationRequested();
            if (playing()) return StartupResult.AlreadyPlaying;
            var state = await read(token);
            token.ThrowIfCancellationRequested();
            if (playing()) return StartupResult.AlreadyPlaying;
            if (state.Current != 0 || (allowQueue && state.Next != 0))
            {
                // Play resumes an existing current item. Only address a specific queue
                // item if there is no current song. Never toggle or skip on timeout.
                bool resume = state.Current != 0;
                await play(resume ? 0 : state.Next, token);
                for (int i = 0; i < 48; ++i)
                {
                    await delay(250, token);
                    if (playing()) return resume ? StartupResult.Resumed : StartupResult.QueueStarted;
                }
                throw new TimeoutException("已请求播放，12 秒内未检测到 Apple Music 音频输出。");
            }
            if (!allowQueue && state.Next != 0)
                throw new InvalidOperationException("没有可续播的曲目。请勾选允许播放待播清单第一首。");
            if (attempt == 10) throw new InvalidOperationException("未找到可播放的歌曲，请先在 Apple Music 中保留待播清单。");
            await delay(500, token);
        }
    }
}


