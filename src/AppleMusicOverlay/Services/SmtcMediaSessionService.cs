using Windows.Media.Control;

namespace AppleMusicOverlay.Services;

public sealed record PlaybackSnapshot(string Title, string Artist, string Album, TimeSpan Position, TimeSpan Duration, bool IsPlaying);

/// <summary>
/// Read-only lyric metadata and timing. Never used by playback controls.
/// Deliberately Apple Music only: falling back to "whatever session is current" made the app show
/// lyrics of unrelated players (browsers, video apps) as soon as Apple Music was closed.
/// </summary>
public sealed class SmtcMediaSessionService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    private async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync(CancellationToken cancellationToken)
    {
        if (_manager is not null) return _manager;
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancellationToken);
        return _manager;
    }

    /// <summary>Returns the Apple Music session, or null when Apple Music is not running / idle.</summary>
    private async Task<GlobalSystemMediaTransportControlsSession?> GetAppleMusicSessionAsync(CancellationToken cancellationToken = default)
    {
        GlobalSystemMediaTransportControlsSessionManager manager = await GetManagerAsync(cancellationToken);
        var sessions = manager.GetSessions();
        var current = manager.GetCurrentSession();

        if (current is not null && IsAppleMusic(current)) return current;
        return sessions.FirstOrDefault(IsAppleMusic);
    }

    public async Task<PlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var session = await GetAppleMusicSessionAsync(cancellationToken);
            if (session is null) return null;

            // Windows keeps a session listed for a moment after the player closes; its status turns
            // "Closed" first and the metadata becomes stale. Reporting it would show the last song
            // of an app that is no longer running.
            var info = session.GetPlaybackInfo();
            if (info?.PlaybackStatus is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) return null;

            // TryGetMediaPropertiesAsync crosses into the player process and is by far the most
            // expensive call on this path — it runs on every overlay tick (~8 Hz) only to read
            // title/artist/album, which almost never change. It is cached for half a second, which
            // keeps track-change detection prompt while removing most of the interop traffic.
            DateTime nowUtc = DateTime.UtcNow;
            if (_cachedProperties is null
                || !string.Equals(_cachedPropertiesSessionId, session.SourceAppUserModelId, StringComparison.Ordinal)
                || nowUtc - _cachedPropertiesUtc > MetadataTtl)
            {
                _cachedProperties = await session.TryGetMediaPropertiesAsync().AsTask(cancellationToken);
                _cachedPropertiesUtc = nowUtc;
                _cachedPropertiesSessionId = session.SourceAppUserModelId;
            }

            var properties = _cachedProperties;
            if (properties is null || string.IsNullOrWhiteSpace(properties.Title)) return null;

            var timeline = session.GetTimelineProperties();
            bool playing = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            double rate = info?.PlaybackRate is double value && value > 0.05 && value < 4 ? value : 1.0;
            TimeSpan duration = ReadDuration(timeline);
            TimeSpan reportedPosition = timeline?.Position ?? TimeSpan.Zero;

            // Do not shorten the track during its last five seconds. If the end time is
            // invalid, avoid passing a made-up duration into catalog matching.
            if (duration > TimeSpan.Zero && duration < reportedPosition)
                duration = TimeSpan.Zero;

            // This runs on every overlay tick (~8 Hz), so the expensive parts (artist resolution and
            // the title/artist concatenation used as the track key) are only rebuilt when the track
            // actually changes.
            string title = properties.Title;
            string artist = ResolveArtist(properties);
            string album = (properties.AlbumTitle ?? string.Empty).Trim();
            if (album != _cachedAlbum || !string.Equals(title, _cachedTitle, StringComparison.Ordinal)
                || !string.Equals(artist, _cachedArtist, StringComparison.Ordinal))
            {
                _cachedTitle = title;
                _cachedArtist = artist;
                _cachedTrackKey = title + "\n" + artist + "\n" + album;
                _cachedAlbum = album;
            }

            TimeSpan position = AdvancePosition(_cachedTrackKey, reportedPosition, playing, rate, duration);
            return new PlaybackSnapshot(
                title.Trim(),
                artist.Trim(),
                _cachedAlbum,
                position,
                duration,
                playing);
        }
        catch (Exception ex) when (IsSessionGone(ex))
        {
            // Apple Music was closed or restarted between enumeration and property access.
            // The SMTC manager itself also goes stale after these RPC failures; drop it so the
            // next poll creates a fresh one instead of failing until the process restarts.
            _manager = null;
            // The cached metadata belonged to the session that just died; a fresh one must be read.
            _cachedProperties = null;
            _cachedPropertiesSessionId = string.Empty;
            return null;
        }
    }

    private string _positionTrackKey = string.Empty;
    private GlobalSystemMediaTransportControlsSessionMediaProperties? _cachedProperties;
    private DateTime _cachedPropertiesUtc;
    private string _cachedPropertiesSessionId = string.Empty;
    private static readonly TimeSpan MetadataTtl = TimeSpan.FromMilliseconds(500);
    private string _cachedTitle = string.Empty;
    private string _cachedArtist = string.Empty;
    private string _cachedAlbum = string.Empty;
    private string _cachedTrackKey = string.Empty;
    private TimeSpan _anchorPosition;
    private DateTime _anchorUtc;
    private TimeSpan _lastReported = TimeSpan.MinValue;
    private TimeSpan _position;
    private DateTime _lastTickUtc;
    private bool _positionSeeded;
    private bool _wasPlaying;

    /// <summary>
    /// Apple Music's media-session position trails the audio by about a second: with an offset of
    /// −1000 ms the overlay finally matched the music. A negative offset moves the lyric evaluation
    /// forward in time, so the compensation adds this much to the position — measured on the
    /// reference machine, and kept here so the slider can stay at zero.
    /// </summary>
    private static readonly TimeSpan SessionLag = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// Turns the once-per-second session position into a smooth, strictly increasing clock.
    ///
    /// Each fresh sample starts a new anchor (sample time + elapsed since the sample), which makes the
    /// target advance at real time; the returned position follows that target with a low-pass filter
    /// and is clamped so it can never step backwards. The previous implementation re-based on either
    /// the sample or its own prediction every poll — that is what made a single song speed up and
    /// slow down.
    /// </summary>
    private TimeSpan AdvancePosition(string trackKey, TimeSpan reported, bool playing, double rate, TimeSpan duration)
    {
        DateTime now = DateTime.UtcNow;

        if (!string.Equals(trackKey, _positionTrackKey, StringComparison.Ordinal))
        {
            _positionTrackKey = trackKey;
            _positionSeeded = false;
            _lastReported = TimeSpan.MinValue;
        }

        // The session value is later than the audio, so the lyric lane is shifted forward by the lag.
        TimeSpan compensated = reported + SessionLag;

        if (!playing)
        {
            // Freeze stationary samples, but keep explicit seeks while paused.
            if (_positionSeeded && !_wasPlaying && reported != _lastReported)
                _position = compensated;
            _lastReported = reported;
            _wasPlaying = false;
            return Clamp(_positionSeeded ? _position : compensated, duration);
        }

        // Resuming must re-anchor: otherwise the whole paused stretch is added as elapsed time and
        // the overlay jumps forward by the pause length.
        if (!_wasPlaying) _positionSeeded = false;
        _wasPlaying = true;

        if (!_positionSeeded || reported != _lastReported)
        {
            _lastReported = reported;
            _anchorPosition = compensated;
            _anchorUtc = now;
        }

        TimeSpan target = _anchorPosition + (now - _anchorUtc);
        if (!_positionSeeded)
        {
            _position = target;
            _positionSeeded = true;
            _lastTickUtc = now;
            return Clamp(_position, duration);
        }

        // Advance by the real elapsed time first, then apply a small share of the remaining error.
        // A pure "follow the target" filter runs a constant distance behind it (the error can never
        // close while the target keeps moving), which is exactly the fixed lag this is meant to fix.
        TimeSpan sinceLastTick = now - _lastTickUtc;
        if (sinceLastTick < TimeSpan.Zero) sinceLastTick = TimeSpan.Zero;
        _lastTickUtc = now;

        TimeSpan next = _position + sinceLastTick;
        TimeSpan error = target - next;
        if (Math.Abs(error.TotalSeconds) > 3)
            next = target;                                   // seek or large correction: jump
        else
            next += TimeSpan.FromMilliseconds(error.TotalMilliseconds * 0.08);

        // Hold the clock steady against sampling jitter, but do not clamp it hard: always forcing it
        // forward turns every jitter swing into a permanent ratchet, which ended up overshooting the
        // compensated lane by several hundred milliseconds.
        if (Math.Abs(error.TotalSeconds) <= 3 && next < _position - TimeSpan.FromMilliseconds(250)) next = _position - TimeSpan.FromMilliseconds(250);

        _position = Clamp(next, duration);
        return _position;
    }

    private static TimeSpan Clamp(TimeSpan position, TimeSpan duration)
    {
        if (position < TimeSpan.Zero) return TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration) return duration;
        return position;
    }

    /// <summary>
    /// Track length for lyric matching. Apple Music occasionally reports an absolute or empty
    /// end time; using that raw value made every real lyric miss the duration check.
    /// </summary>
    private static TimeSpan ReadDuration(GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline)
    {
        if (timeline is null) return TimeSpan.Zero;

        TimeSpan duration = TimeSpan.Zero;
        if (timeline.EndTime > timeline.StartTime)
            duration = timeline.EndTime - timeline.StartTime;
        if ((duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(30)) && timeline.MaxSeekTime > timeline.MinSeekTime)
            duration = timeline.MaxSeekTime - timeline.MinSeekTime;

        // Unknown is safer than a bogus length: callers treat zero as "do not filter on duration".
        if (duration < TimeSpan.FromSeconds(1) || duration > TimeSpan.FromMinutes(30)) return TimeSpan.Zero;
        return duration;
    }

    /// <summary>Exceptions SMTC throws when the player owning a session disappears.</summary>
    private static bool IsSessionGone(Exception ex) =>
        ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or TimeoutException;

    /// <summary>
    /// Some tracks report an empty Artist but a filled AlbumArtist; using it instead of an empty
    /// artist keeps lyric lookups working for those albums.
    /// </summary>
    private static string ResolveArtist(GlobalSystemMediaTransportControlsSessionMediaProperties properties)
    {
        if (!string.IsNullOrWhiteSpace(properties.Artist)) return properties.Artist;
        return properties.AlbumArtist ?? string.Empty;
    }

    private static bool IsAppleMusic(GlobalSystemMediaTransportControlsSession session)
    {
        string source = session.SourceAppUserModelId ?? string.Empty;
        // Apple Music registers identities such as "AppleInc.AppleMusicWin_...!App" (Store) or a
        // plain "AppleMusic" one. A broad "Apple" match would also catch iTunes and Apple TV,
        // which is exactly how unrelated lyrics used to appear.
        return source.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
            || source.Contains("Apple Music", StringComparison.OrdinalIgnoreCase)
            || source.Contains("Apple.Music", StringComparison.OrdinalIgnoreCase);
    }
}




