using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AppleMusicOverlay.Services;

public sealed record LyricLine(TimeSpan Start, string Text, string? Translation = null);

/// <summary>
/// One resolved lyric set. <paramref name="Placeholder"/> marks provider filler such as
/// 「纯音乐，请欣赏」: it is shown for a real instrumental track, but it must not stop the lookup
/// from trying a better catalog match when the provider answered for a different (instrumental) track.
/// </summary>
public sealed record LyricsResult(string Title, string Artist, IReadOnlyList<LyricLine> Lines, bool Placeholder = false, string? Source = null,
    string? MatchPolicy = null, string? TranslationSource = null);

/// <summary>Outcome of one lyric lookup.</summary>
public enum LyricsLookupStatus
{
    /// <summary>Lyrics were found for the requested track.</summary>
    Found,
    /// <summary>Every provider answered, but none of them knew this track.</summary>
    NotFound,
    /// <summary>The lookup could not complete (network / rate limit), so a later manual retry may succeed.</summary>
    Unavailable
}

public sealed record LyricsLookupResult(LyricsLookupStatus Status, LyricsResult? Lyrics, bool Instrumental = false)
{
    public static LyricsLookupResult Found(LyricsResult lyrics) => new(LyricsLookupStatus.Found, lyrics);
    public static LyricsLookupResult NotFound { get; } = new(LyricsLookupStatus.NotFound, null);
    public static LyricsLookupResult Unavailable { get; } = new(LyricsLookupStatus.Unavailable, null);
}

/// <summary>
/// Looks lyrics up by the metadata Apple Music exposes through SMTC.
/// A single track can be indexed under several spellings ("Song (feat. X)", "Song - Remastered",
/// "Artist & Artist"), so every provider is queried with a small set of title/artist variants and
/// the best search hit is chosen by title, artist and duration instead of "first result wins".
/// Providers run together: a dead LRCLIB connection must not hide lyrics that NetEase or KuGou already have.
/// </summary>
public sealed partial class LyricsService
{
    /// <summary>
    /// How many lyrics are kept on disk. This is also the ceiling for the playlist downloader: with
    /// 200 entries a 479-track playlist silently lost every lyric beyond the first 200, because the
    /// oldest rows were evicted as new ones arrived.
    /// </summary>
    private const int MaxCacheEntries = 5000;

    /// <summary>Assembly version, logged with each lookup so a stale binary is obvious.</summary>
    private static readonly string LyricsServiceBuild =
        typeof(LyricsService).Assembly.GetName().Version?.ToString(3) ?? "?";
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

    /// <summary>Localized title → catalog title pairs learned from the storefront (memory only).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Title, string Artist)> TitleAliases = new();

    /// <summary>Set after the storefront throttles us so the probe stops consuming the quota.</summary>
    private static DateTime _titleProbeBlockedUntilUtc = DateTime.MinValue;

    private static string TitleAliasKey(string title, string artist) =>
        NormalizeForCompare(artist) + "\n" + NormalizeForCompare(title);

    private static readonly object ClientGate = new();
    private static HttpClient _client = CreateClient();
    private static HttpClient Client => _client;

    // Lyrics survive restarts: a song that was looked up once never shows "正在查找歌词" again.
    private static readonly string CacheFilePath = Path.Combine(AppPaths.SettingsDirectory, "lyrics-cache.json");
    private static readonly JsonSerializerOptions CacheJsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    private readonly SmtcMediaSessionService _mediaService;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LyricsResult> _lyricsCache = new(StringComparer.Ordinal);
    internal event Action? CacheKeysChanged;
    private readonly Queue<string> _cacheOrder = new();
    private readonly HashSet<string> _prefetchAttemptedTracks = new(StringComparer.Ordinal);
    private readonly object _writeGate = new();
    private readonly Timer _saveTimer;
    private bool _cacheDirty;

    public LyricsService(SmtcMediaSessionService mediaService)
    {
        _mediaService = mediaService;
        _saveTimer = new Timer(_ => FlushCache());
        LoadBlockedFromDisk();
        // Warm the on-disk cache at startup so the very first track of a session can also be
        // served without the "正在查找歌词" placeholder.
        LoadCacheFromDisk();
    }

    public Task<PlaybackSnapshot?> GetCurrentPlaybackAsync(CancellationToken token = default) => _mediaService.GetCurrentPlaybackAsync(token);

    /// <summary>
    /// Best-effort prefetch for the next track in the same album's catalog order. SMTC exposes the
    /// current item but not the Apple Music Up Next queue, so this is intentionally only a cache warm-up:
    /// it never changes the current overlay, and a later track is still verified by its own cache key.
    /// </summary>
    public async Task PrefetchNextAlbumTrackLyricsAsync(PlaybackSnapshot current, CancellationToken token = default)
    {
        string title = CleanMetadata(current.Title);
        string artist = CleanMetadata(current.Artist);
        string album = CleanMetadata(current.Album);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) return;

        string currentKey = BuildCacheKey(title, artist) + "\n" + album.Trim().ToLowerInvariant();
        lock (_cacheGate)
        {
            if (!_prefetchAttemptedTracks.Add(currentKey)) return;
            if (_prefetchAttemptedTracks.Count > 100)
            {
                _prefetchAttemptedTracks.Clear();
                _prefetchAttemptedTracks.Add(currentKey);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            ItunesTrack? next = await FindNextAlbumTrackAsync(title, artist, album, timeout.Token);
            if (next is null || string.IsNullOrWhiteSpace(next.TrackName) || string.IsNullOrWhiteSpace(next.ArtistName)) return;

            string nextKey = BuildCacheKey(next.TrackName, next.ArtistName);
            lock (_cacheGate)
            {
                if (_lyricsCache.ContainsKey(nextKey)) return;
            }

            TimeSpan duration = next.TrackTimeMillis is > 0
                ? TimeSpan.FromMilliseconds(next.TrackTimeMillis.Value)
                : TimeSpan.Zero;
            LyricsLookupResult result = await GetLyricsAsync(next.TrackName, next.ArtistName,
                next.CollectionName ?? album, duration, forceRefresh: false, token: timeout.Token);
            if (result.Lyrics is not null)
                CrashLog.WriteNote("LyricsPrefetch", $"{title} -> {next.TrackName} | cached {result.Lyrics.Lines.Count} lines");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Prefetch is opportunistic; leave regular lookup in charge when the next song starts.
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:PrefetchNextAlbumTrack");
        }
    }

    private static async Task<ItunesTrack?> FindNextAlbumTrackAsync(string title, string artist, string album, CancellationToken token)
    {
        string term = Uri.EscapeDataString($"{artist} {album} {title}");
        string searchUrl = $"https://itunes.apple.com/search?term={term}&entity=song&limit=50";
        using HttpResponseMessage searchResponse = await SendAsync(() => BrowserRequest(searchUrl), token);
        if (!searchResponse.IsSuccessStatusCode) return null;
        ItunesSearchResponse? search = await searchResponse.Content.ReadFromJsonAsync<ItunesSearchResponse>(token);
        if (search?.Results is not { Count: > 0 }) return null;

        string wantedTitle = NormalizeForCompare(title);
        string wantedArtist = NormalizeForCompare(artist);
        string wantedAlbum = NormalizeForCompare(album);
        ItunesTrack? matchedCurrent = search.Results
            .Where(track => track.TrackId > 0 && track.CollectionId > 0 && !string.IsNullOrWhiteSpace(track.TrackName)
                && !string.IsNullOrWhiteSpace(track.ArtistName) && !string.IsNullOrWhiteSpace(track.CollectionName))
            .Where(track => CatalogTextMatches(NormalizeForCompare(track.TrackName), wantedTitle)
                && CatalogTextMatches(NormalizeForCompare(track.ArtistName), wantedArtist)
                && CatalogTextMatches(NormalizeForCompare(track.CollectionName), wantedAlbum))
            .OrderBy(track => NormalizeForCompare(track.CollectionName) == wantedAlbum ? 0 : 1)
            .FirstOrDefault();
        if (matchedCurrent is null) return null;

        string lookupUrl = $"https://itunes.apple.com/lookup?id={matchedCurrent.CollectionId}&entity=song";
        using HttpResponseMessage albumResponse = await SendAsync(() => BrowserRequest(lookupUrl), token);
        if (!albumResponse.IsSuccessStatusCode) return null;
        ItunesSearchResponse? albumData = await albumResponse.Content.ReadFromJsonAsync<ItunesSearchResponse>(token);
        if (albumData?.Results is not { Count: > 1 }) return null;

        List<ItunesTrack> tracks = albumData.Results
            .Where(track => track.TrackId > 0
                && (string.Equals(track.Kind, "song", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(track.WrapperType, "track", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(track.TrackName)
                && !string.IsNullOrWhiteSpace(track.ArtistName))
            .OrderBy(track => track.DiscNumber)
            .ThenBy(track => track.TrackNumber)
            .ToList();

        int currentIndex = tracks.FindIndex(track => track.TrackId == matchedCurrent.TrackId);
        if (currentIndex < 0)
        {
            currentIndex = tracks.FindIndex(track => NormalizeForCompare(track.TrackName) == wantedTitle
                && CatalogTextMatches(NormalizeForCompare(track.ArtistName), wantedArtist));
        }
        if (currentIndex < 0 || currentIndex + 1 >= tracks.Count) return null;

        ItunesTrack next = tracks[currentIndex + 1];
        if (string.IsNullOrWhiteSpace(next.TrackName) || string.IsNullOrWhiteSpace(next.ArtistName)) return null;
        return next;
    }

    /// <summary>
    /// Apple Music shows localized titles ("void", "emptiness and catharsis") while the lyric
    /// providers index the original script (「空の箱」). Ask the iTunes storefronts for the same
    /// track and return its catalog title, which is then searched again.
    /// The storefront is asked with progressively broader terms because the album name is
    /// localized as well; the playing duration is what disambiguates the track.
    /// </summary>
    private static async Task<(string Title, string Artist)?> ResolveOriginalTitleAsync(
        string title, string artist, string album, TimeSpan duration, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(artist) || Regex.IsMatch(title,
            @"(?i)\b(?:remix|mix|remaster\w*|live|edit|cover|acoustic|demo|version|sped up|slowed)\b|现场|翻唱|混音")) return null;
        if (DateTime.UtcNow < _titleProbeBlockedUntilUtc) return null;

        string wantedTitle = NormalizeForCompare(title);
        string wantedArtist = NormalizeForCompare(artist);
        string wantedAlbum = NormalizeForCompare(Regex.Replace(album, @"(?i)\s+[-–—]\s+(single|ep)$", ""));
        double wantedSeconds = duration.TotalSeconds;
        // Without a usable duration only an album/title match can tie a catalog entry to the track.
        if (wantedSeconds <= 0) return null;

        // The storefront is searched by "artist title", so the billing suffix Apple Music appends to
        // the artist ("yuri — Suki - Single") and the "(feat. …)" decoration must be removed first;
        // with them the query returns nothing and the localized title is never found.
        string probeArtist = Regex.Split(artist, @"\s+[—–]\s+|\s+-\s+")[0].Trim();
        if (probeArtist.Length == 0) probeArtist = artist;
        string probeTitle = Regex.Replace(title, @"\s*[\(\[（【].*?[\)\]）】]\s*", " ").Trim();
        if (probeTitle.Length == 0) probeTitle = title;

        // Two narrow terms at most, and the storefront requests are counted: the iTunes Search API
        // throttles per IP, and a throttled probe used to fail silently for every track afterwards.
        probeArtist = Regex.Split(probeArtist, @"(?i)(?<!\b[a-z]{2})/")[0].Trim();
        var terms = new List<string> { $"{probeArtist} {probeTitle}", probeArtist };
        var countries = new[] { "jp", "cn" };
        int requests = 0;
        foreach (string term in terms.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // A term that carries the localized title is specific enough to tolerate a bigger
            // duration drift (Apple Music and the storefront disagree on some releases).

            foreach (string country in countries)
            {
                if (requests >= 3) break;
                requests++;

                ItunesSearchResponse? payload;
                try
                {
                    string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&entity=song&limit=50&country={country}";
                    using HttpResponseMessage response = await SendAsync(() => BrowserRequest(url), token);
                    if ((int)response.StatusCode == 403 || (int)response.StatusCode == 429)
                    {
                        // Throttled: stop asking for a while instead of burning the quota further.
                        _titleProbeBlockedUntilUtc = DateTime.UtcNow + TimeSpan.FromMinutes(3);
                        CrashLog.WriteNote("LyricsTitleProbe", $"throttled {(int)response.StatusCode}, pausing 3 min");
                        return null;
                    }
                    if (!response.IsSuccessStatusCode) continue;
                    payload = await response.Content.ReadFromJsonAsync<ItunesSearchResponse>(token);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // An unreachable storefront must not break the regular lookup.
                    continue;
                }
                if (payload?.Results is not { Count: > 0 }) continue;

                (string Title, string Artist)? resolved = PickLocalizedTitle(
                    payload.Results, artist, wantedTitle, wantedAlbum, wantedSeconds);
                if (resolved is not null) return resolved;
            }
        }

        // The storefront may be unreachable or throttled. KuGou indexes the same catalog and is
        // reachable from China, so use it as the second opinion: search the artist and take the
        // song whose duration matches the playing track. The cleaned artist/title are used here as
        // well, because the billing suffix ("yuri — Suki - Single") matches nothing in KuGou.
        return await ResolveTitleFromKugouAsync(probeTitle, probeArtist, duration, token);
    }

    private static async Task<(string Title, string Artist)?> ResolveTitleFromKugouAsync(
        string title, string artist, TimeSpan duration, CancellationToken token)
    {
        if (duration <= TimeSpan.Zero) return null;
        try
        {
            // "artist title" is far more precise than the bare artist; the bare artist is tried
            // second because a translated title shares no words with the index.
            foreach (string keyword in new[] { $"{artist} {title}".Trim(), artist })
            {
                (string Title, string Artist)? hit = await SearchKugouForTitleAsync(keyword, title, artist, duration, token);
                if (hit is not null) return hit;
            }
            return null;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Searches KuGou for one keyword and returns the entry with a unique near-exact duration.</summary>
    private static async Task<(string Title, string Artist)?> SearchKugouForTitleAsync(
        string keyword, string title, string artist, TimeSpan duration, CancellationToken token)
    {
        string url = "https://songsearch.kugou.com/song_search_v2?page=1&pagesize=10&userid=-1&platform=WebFilter&filter=2&iscorrection=1&privilege_filter=0&keyword="
            + Uri.EscapeDataString(keyword);
        using HttpResponseMessage response = await SendAsync(() => BrowserRequest(url), token);
        if (!response.IsSuccessStatusCode) return null;

        string body = await response.Content.ReadAsStringAsync(token);
        string wanted = NormalizeForCompare(title);
        KugouHit? best = null;
        double bestDifference = double.MaxValue;
        int nearMatches = 0;
        foreach (KugouHit hit in ReadKugouHits(body))
        {
            if (hit.DurationSeconds <= 0 || string.IsNullOrWhiteSpace(hit.Song)) continue;
            if (string.Equals(NormalizeForCompare(hit.Song), wanted, StringComparison.Ordinal)) continue;
            double difference = Math.Abs(hit.DurationSeconds - duration.TotalSeconds);
            if (difference > 1.5 || !ArtistMatches(artist, hit.Singer) ||
                !IsLocalizedPair(wanted, NormalizeForCompare(hit.Song)) || Instrumental(hit.Song)) continue;
            // Only a *unique* duration match identifies the track; otherwise a two-second
            // catalogue window would pick an equally long sibling song.
            if (++nearMatches > 1) return null;
            if (difference >= bestDifference) continue;
            bestDifference = difference;
            best = hit;
        }

        if (best is not { } match) return null;
        CrashLog.WriteNote("LyricsKugouTitle", $"{keyword} -> {match.Song} | {match.Singer}");
        return (match.Song, string.IsNullOrWhiteSpace(match.Singer) ? artist : match.Singer);
    }

    private static (string Title, string Artist)? PickLocalizedTitle(
        List<ItunesTrack> tracks, string artist, string wantedTitle, string wantedAlbum,
        double wantedSeconds)
    {
        var ranked = new List<ItunesTrack>();
        foreach (ItunesTrack track in tracks)
        {
            if (track.TrackTimeMillis is not > 0 || string.IsNullOrWhiteSpace(track.TrackName)) continue;
            // Karaoke / cover farm entries flood the storefront search and share the duration.
            if (LooksLikeCover(track)) continue;

            string candidateTitle = CleanMetadata(track.TrackName);
            if (candidateTitle.Length == 0) continue;
            string candidateKey = NormalizeForCompare(candidateTitle);
            if (string.Equals(candidateKey, wantedTitle, StringComparison.Ordinal)) continue;
            // The probe exists for *localized* titles (Latin "VOID" → CJK 「空の箱」). When both the
            // playing title and the catalog title use the same script, a "different title" is just a
            // different song (Thriller → Beat It), so it must never be used as a replacement.
            if (!IsLocalizedPair(wantedTitle, candidateKey)) continue;

            bool artistMatched = ArtistMatches(artist, track.ArtistName);
            if (!artistMatched || Instrumental(candidateTitle) || Edition.IsMatch(candidateTitle) ||
                wantedAlbum.Length == 0 || track.TrackId <= 0) continue;
            var record = NormalizeForCompare(Regex.Replace(track.CollectionName ?? "", @"(?i)\s+[-–—]\s+(single|ep)$", ""));
            if (record != wantedAlbum && !(wantedAlbum == wantedTitle && record == candidateKey)) continue;
            double difference = Math.Abs(track.TrackTimeMillis.Value / 1000d - wantedSeconds);
            if (difference > 1.5) continue;
            ranked.Add(track);
        }

        if (ranked.Select(r => r.TrackId).Distinct().Count() != 1) return null;
        var selected = ranked[0];
        return (CleanMetadata(selected.TrackName), CleanMetadata(selected.ArtistName));
    }

    private static bool IsLocalizedPair(string wantedTitle, string candidateTitle)
    {
        static bool IsLatin(string text)
        {
            foreach (char c in text)
            {
                if (c >= 0x2E80) return false;   // CJK radicals / kana / hangul block starts here
            }
            return text.Length > 0;
        }

        return IsLatin(wantedTitle) != IsLatin(candidateTitle);
    }

    private static bool LooksLikeCover(ItunesTrack track)
    {
        string name = (track.TrackName ?? string.Empty) + " " + (track.ArtistName ?? string.Empty)
            + " " + (track.CollectionName ?? string.Empty);
        return name.Contains("karaoke", StringComparison.OrdinalIgnoreCase)
            || name.Contains("cover", StringComparison.OrdinalIgnoreCase)
            || name.Contains("tribute", StringComparison.OrdinalIgnoreCase)
            || name.Contains("originally performed", StringComparison.OrdinalIgnoreCase)
            || name.Contains("カラオケ", StringComparison.Ordinal)
            || name.Contains("カバー", StringComparison.Ordinal)
            || name.Contains("オルゴール", StringComparison.Ordinal)
            || name.Contains("インスト", StringComparison.Ordinal);
    }

    private static bool CatalogTextMatches(string candidate, string wanted) =>
        candidate.Length > 0 && wanted.Length > 0 && (candidate == wanted
            || (Math.Min(candidate.Length, wanted.Length) >= 4
                && (candidate.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(candidate, StringComparison.Ordinal))));

    public async Task<LyricsLookupResult> GetLyricsAsync(string title, string artist, string? album, TimeSpan duration,
        bool forceRefresh = false, bool wantTranslation = false, CancellationToken token = default, string? priority = null)
    {
        title = CleanMetadata(title);
        artist = CleanMetadata(artist);
        album = CleanMetadata(album);
        if (string.IsNullOrWhiteSpace(title)) return LyricsLookupResult.NotFound;
        if (duration < TimeSpan.FromSeconds(1) || duration > TimeSpan.FromMinutes(30)) duration = TimeSpan.Zero;

        LyricsResult? cachedOriginal = null;
        LyricsResult? fallback = null;
        string cacheKey = BuildCacheKey(title, artist);
        (artist, album) = Billing(artist, album);
        if (Instrumental(title) || string.IsNullOrWhiteSpace(artist)) return LyricsLookupResult.NotFound;
        string policy = Policy(priority, album, duration);
        // One line per lookup: it proves which build is actually running and whether the localized
        // title probe is reached at all — the two things that were impossible to tell apart in the
        // log while diagnosing a "still not found" report.
        CrashLog.WriteNote("LyricsLookup",
            $"{title} | {artist} | {(int)duration.TotalSeconds}s | forced={forceRefresh} | v{LyricsServiceBuild}");
        // A track the user marked as "the lyrics are wrong" on every source keeps returning nothing,
        // so a wrong match (an instrumental mapped to an unrelated song) cannot come back.
        if (IsFullyRejected(cacheKey)) return LyricsLookupResult.NotFound;
        if (forceRefresh)
        {
            // A manual refresh must invalidate memory and disk. Otherwise a failed refresh leaves
            // the old answer in lyrics-cache.json and it reappears after the next restart.
            bool removed;
            lock (_cacheGate) removed = RemoveCachedTrack(cacheKey);
            if (removed)
            {
                SaveCacheToDisk();
                CacheKeysChanged?.Invoke();
            }
        }
        else
        {
            lock (_cacheGate)
            {
                _lyricsCache.TryGetValue(cacheKey, out cachedOriginal);
                if (cachedOriginal is { Placeholder: false, Lines.Count: > 0 } old &&
                    !LooksRomanized(string.Join(" ", old.Lines.Select(l => l.Text))) &&
                    (duration <= TimeSpan.Zero || old.Lines[^1].Start <= duration + TimeSpan.FromSeconds(3)) &&
                    (old.MatchPolicy == null || old.MatchPolicy.EndsWith(":" + NormalizeKeepingBrackets(album) + ":" + Math.Round(duration.TotalSeconds))))
                    fallback = old;
                // Migrate bilingual entries only for the original billing, album and a plausible end time.
                if (fallback is { MatchPolicy: null, Source: null } legacy && Order(priority).SequenceEqual(AllProviderNames) &&
                    album.Length > 0 && AlbumMatch(Billing(legacy.Artist, "").Album, album) &&
                    duration.TotalSeconds >= 30 && legacy.Lines[^1].Start >= duration * .65 &&
                    !NeedsTranslations(legacy)) return LyricsLookupResult.Found(legacy);
                if (fallback == null || ((priority != null || cachedOriginal?.MatchPolicy != null) && cachedOriginal?.MatchPolicy != policy))
                    cachedOriginal = null;
                if (cachedOriginal != null && (priority != null || !wantTranslation || HasTranslations(cachedOriginal)))
                    return LyricsLookupResult.Found(wantTranslation ? RecoverTranslation(cacheKey, cachedOriginal) : cachedOriginal);
            }
        }

        // Apple Music localizes titles ("void" for 「空の箱」). The catalog probe runs in parallel
        // with the lyric search so it does not have to fit into the caller's per-attempt budget;
        // it is cancelled as soon as a provider returns lyrics.
        string aliasKey = TitleAliasKey(title, artist) + ":" + policy;
        bool knownAlias = TitleAliases.TryGetValue(aliasKey, out (string Title, string Artist) alias);
        // A manual refresh (or a forced lookup) must also clear the probe's rate-limit cooldown:
        // otherwise a track that missed because the storefront was throttled keeps failing for
        // minutes no matter how often the user retries.
        if (forceRefresh) _titleProbeBlockedUntilUtc = DateTime.MinValue;
        using var resolveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Keep the probe inside a small budget of its own; when it loses the race the placeholder
        // result is kept, which is exactly the previous behaviour.
        resolveCancellation.CancelAfter(TimeSpan.FromMilliseconds(4000));
        Task<(string Title, string Artist)?> titleProbe = knownAlias
            ? Task.FromResult<(string Title, string Artist)?>(alias)
            : ResolveOriginalTitleAsync(title, artist, album, duration, resolveCancellation.Token);

        LyricsLookupResult lookup = await LookupAsync(title, artist, album, duration, wantTranslation, token, cacheKey, priority);
        CrashLog.WriteNote("LyricsStage",
            $"{title} | lookup={lookup.Status} | lyrics={(lookup.Lyrics is null ? "null" : "set")} | probeDone={titleProbe.IsCompleted}");
        // Real lyrics end the catalog probe; a placeholder ("纯音乐，请欣赏") does not: it usually
        // means a provider matched an instrumental edition of a localized title.
        if (lookup.Instrumental) { resolveCancellation.Cancel(); return lookup; }
        if (lookup.Lyrics is not null && !lookup.Lyrics.Placeholder) resolveCancellation.Cancel();
        else if (lookup.Lyrics is { Placeholder: true })
            CrashLog.WriteNote("LyricsPlaceholder", $"{title} | {artist} | {(int)duration.TotalSeconds}s");

        if (lookup.Lyrics is null || lookup.Lyrics.Placeholder)
        {
            (string Title, string Artist)? original = await AwaitTitleProbeAsync(titleProbe);
            CrashLog.WriteNote("LyricsStage",
                $"{title} | probe={(original is null ? "null" : original.Value.Title + " / " + original.Value.Artist)}"
                + $" | probeCanceled={resolveCancellation.IsCancellationRequested}");
            if (original is { } resolved)
            {
                if (!knownAlias)
                {
                    if (TitleAliases.Count > 500) TitleAliases.Clear();
                    TitleAliases[aliasKey] = resolved;
                }
                CrashLog.WriteNote("LyricsTitleResolve", $"{title} | {artist} -> {resolved.Title} | {resolved.Artist}");
                LyricsLookupResult retried = await LookupAsync(resolved.Title, resolved.Artist, album, duration, wantTranslation, token, cacheKey, priority);
                if (retried.Lyrics is not null && !retried.Lyrics.Placeholder) lookup = retried;
                else if (lookup.Lyrics is null && retried.Lyrics is not null) lookup = retried;
            }
            else if (lookup.Lyrics is null)
            {
                // Recorded for every miss, not only for "not found": a provider outage used to hide
                // the fact that the localized-title probe found nothing either.
                CrashLog.WriteNote("LyricsTitleResolveMiss",
                    $"{title} | {artist} | album={album} | duration={(int)duration.TotalSeconds}s | status={lookup.Status}");
            }
        }

        resolveCancellation.Cancel();
        // A placeholder is not cached: the next play of the same track gets another chance to be
        // matched to its real (non-instrumental) catalog entry.
        token.ThrowIfCancellationRequested();
        if (lookup.Lyrics is { Placeholder: false } matched)
        {
            if (fallback != null && HasTranslations(fallback)) matched = MergeTranslation(matched, fallback);
            if (wantTranslation) matched = RecoverTranslation(cacheKey, matched);
            lookup = LyricsLookupResult.Found(matched with { MatchPolicy = policy });
            Remember(cacheKey, lookup.Lyrics!);
        }
        else if (fallback is not null) return LyricsLookupResult.Found(wantTranslation ? RecoverTranslation(cacheKey, fallback) : fallback);
        return lookup;
    }

    /// <summary>Observes the probe task without letting its cancellation or a network fault escape.</summary>
    private static async Task<(string Title, string Artist)?> AwaitTitleProbeAsync(Task<(string Title, string Artist)?> probe)
    {
        try
        {
            return await probe;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "LyricsTitleProbe");
            return null;
        }
    }

    private static bool HasTranslations(LyricsResult lyrics) =>
        lyrics.Lines.Any(line => !string.IsNullOrWhiteSpace(line.Translation));

    private async Task<LyricsLookupResult> LookupAsync(string title, string artist, string album, TimeSpan duration,
        bool wantTranslation, CancellationToken token, string? trackKey, string? priority)
    {
        var candidates = BuildCandidates(title, artist).ToList();
        if (candidates.Count == 0) return LyricsLookupResult.NotFound;

        // Sources the user marked as wrong for this track are skipped entirely; when every source
        // has been rejected the track is treated as "no lyrics" instead of asking again.
        HashSet<string> rejected = GetRejectedSources(trackKey ?? BuildCacheKey(title, artist));
        if (rejected.Count >= AllProviderNames.Length) return LyricsLookupResult.NotFound;

        // Providers run concurrently, but the first acceptable result should cancel the others.
        // This avoids continuing several network searches after the overlay already has its lyrics.
        using var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        CancellationToken lookupToken = lookupCancellation.Token;
        Task<(LrcLibResponse? Data, bool Failed)> lrclibTask = rejected.Contains("lrclib")
            ? Task.FromResult<(LrcLibResponse? Data, bool Failed)>((null, false))
            : TryLrclibCandidatesAsync(candidates, album, duration, lookupToken);
        Task<(LrcLibResponse? Data, bool Failed)> neteaseTask = rejected.Contains("netease")
            ? Task.FromResult<(LrcLibResponse? Data, bool Failed)>((null, false))
            : TryNeteaseCandidatesAsync(candidates, album, duration, wantTranslation, lookupToken);
        Task<(LrcLibResponse? Data, bool Failed)> kugouTask = rejected.Contains("kugou")
            ? Task.FromResult<(LrcLibResponse? Data, bool Failed)>((null, false))
            : TryKugouAsync(title, artist, duration, lookupToken);
        Task<(LrcLibResponse? Data, bool Failed)> kuwoTask = rejected.Contains("kuwo")
            ? Task.FromResult<(LrcLibResponse? Data, bool Failed)>((null, false))
            : TryKuwoAsync(candidates, duration, lookupToken);
        var sources = new Dictionary<string, Task<(LrcLibResponse? Data, bool Failed)>>
        {
            ["lrclib"] = lrclibTask, ["netease"] = neteaseTask, ["kugou"] = kugouTask, ["kuwo"] = kuwoTask
        };
        var order = Order(priority);
        bool failed = false;
        // Start searches together but respect configured order independently of response speed.
        var deadline = Task.Delay(3800, lookupToken);
        bool instrumental = false;
        var hits = new List<(LyricsResult Hit, bool Timed)>();
        try
        {
            foreach (string name in order)
            {
                if (rejected.Contains(name)) continue;
                if (name == "lyricsovh")
                {
                    // This endpoint returns text without version, artist or duration metadata.
                    // Require explicit promotion and avoid titles with version qualifiers.
                    if (Array.IndexOf(order, name) == order.Length - 1 || ContainsCjk(title) ||
                        ContainsCjk(artist) || Regex.IsMatch(title, @"[(（\[]|\s[-—–]\s")) continue;
                    sources[name] = TryLyricsOvhAsync(title, artist, lookupToken);
                }
                var task = sources[name];
                if (!task.IsCompleted) await Task.WhenAny(task, deadline);
                token.ThrowIfCancellationRequested();
                if (!task.IsCompletedSuccessfully) { failed = true; continue; }
                var outcome = await task;
                failed |= outcome.Failed;
                if (outcome.Data?.Instrumental == true) { instrumental |= hits.Count == 0; continue; }
                if (TryBuild(title, artist, duration, outcome)?.Lyrics is not { Placeholder: false } hit) continue;
                if (hit.Lines.Count == 0 || (duration > TimeSpan.Zero &&
                    hit.Lines[^1].Start > duration + TimeSpan.FromSeconds(3))) continue;
                if (!IsCompleteLyrics(hit, duration) && hit.Lines.Count < 5) continue;
                bool timed = outcome.Data?.SyncedLyrics is string synced && Timestamp.Matches(synced).Count >= 4;
                hits.Add((hit with { Source = name }, timed));
                // Allow extra time for translated entries within the same overall deadline.
                if (hits.Count == 1 && !deadline.IsCompleted)
                    deadline = Task.WhenAny(deadline, Task.Delay(wantTranslation ? 1200 : 400, lookupToken));
            }
            token.ThrowIfCancellationRequested();
            if (instrumental && hits.Count < 2) return LyricsLookupResult.NotFound with { Instrumental = true };
            if (hits.Count > 0)
            {
                var selected = ChooseTranscript(hits);
                if (wantTranslation && NeedsTranslations(selected))
                {
                    foreach (var other in hits)
                    {
                        if (other.Hit.Source == selected.Source || !HasTranslations(other.Hit)) continue;
                        selected = MergeTranslation(selected, other.Hit);
                        if (!NeedsTranslations(selected)) break;
                    }
                }
                return LyricsLookupResult.Found(selected);
            }
            return failed ? LyricsLookupResult.Unavailable : LyricsLookupResult.NotFound;
        }
        finally
        {
            lookupCancellation.Cancel();
        }
    }


    /// <summary>
    /// True when the lyric timeline reaches the end of the track. Lyrics for a shorter edit stop
    /// halfway, so they are treated as a weak answer: usable, but never preferred over a complete one.
    /// </summary>
    private static bool IsCompleteLyrics(LyricsResult? lyrics, TimeSpan duration)
    {
        if (lyrics is null || lyrics.Lines.Count == 0) return false;
        if (lyrics.Placeholder) return true;   // instrumental notice: nothing to cover
        return LyricsCoverTrack(lyrics.Lines, duration);
    }

    /// <summary>Shared coverage rule: the last timestamp must reach (nearly) the end of the track.</summary>
    private static bool LyricsCoverTrack(IReadOnlyList<LyricLine> lines, TimeSpan duration)
    {
        if (lines.Count == 0) return false;
        if (duration < TimeSpan.FromSeconds(90)) return true;   // too short to judge reliably
        TimeSpan last = lines[^1].Start;
        if (last >= duration - TimeSpan.FromSeconds(60)) return true;
        // Long instrumental outros legitimately have no lyric; accept anything covering most of it.
        return last >= duration * 0.85;
    }

    /// <summary>Same coverage check for a raw LRC payload, used inside the providers.</summary>
    private static bool LrcCoversTrack(string lrc, TimeSpan duration) =>
        LyricsCoverTrack(ParseLrc(lrc), duration);

    private static LyricsLookupResult? TryBuild(string title, string artist, TimeSpan duration, (LrcLibResponse? Data, bool Failed) outcome)
    {
        if (outcome.Data is null || (outcome.Data.SyncedLyrics is string lrc &&
            !HeaderMatches(title, artist, lrc))) return null;
        LyricsLookupResult built = BuildResult(title, artist, outcome.Data, duration);
        if (built.Status == LyricsLookupStatus.Found)
        {
            // Which catalogue entry supplied the lyric. Without it a reported mistake ("this is a
            // fan-written cover / the English version") cannot be traced to the row that caused it.
            CrashLog.WriteNote("LyricsMatch",
                $"{title} | wanted-artist={artist} | entry={outcome.Data.SourceTitle} / {outcome.Data.SourceArtist}"
                + $" | {built.Lyrics?.Lines.Count ?? 0} lines");
        }
        return built.Status == LyricsLookupStatus.Found ? built : null;
    }

    private static LyricsLookupResult BuildResult(string title, string artist, LrcLibResponse data, TimeSpan duration)
    {
        List<LyricLine> lines = new();
        if (!string.IsNullOrWhiteSpace(data.SyncedLyrics)) lines = ParseLrc(data.SyncedLyrics);
        // A synced payload that this parser cannot read (or that is only credit tags) used to
        // discard the plain lyrics sitting next to it and report the track as having none.
        if (lines.Count == 0)
        {
            string? plain = !string.IsNullOrWhiteSpace(data.PlainLyrics) ? data.PlainLyrics : StripSyncedToPlain(data.SyncedLyrics);
            lines = SpreadPlainLyrics(plain, duration);
        }

        // Providers (NetEase in particular) answer with a credit-only payload ("作词 : …",
        // "作曲 : …") for tracks whose real lyrics they do not have. Treating that as a hit made
        // the overlay show two lines of credits for the whole song, so ask the next provider.
        lines = CollapseBilingual(WithoutCreditLines(lines));
        if (lines.Count == 0) return LyricsLookupResult.NotFound;

        // LRC files often open with a "Title - Artist" header line at 00:00; showing it as a lyric
        // adds a phantom first line that shifts the whole timeline by one sentence.
        lines = WithoutHeaderLine(lines, title, artist);

        // One or two rows cannot be the lyrics of a full song: providers return such payloads for
        // instrumental tracks, karaoke editions and generic credit blocks, and the overlay ended up
        // showing a single meaningless line for the whole track. Ask the next provider instead.
        if (lines.Count <= 2 && duration > TimeSpan.FromSeconds(90))
        {
            CrashLog.WriteNote("LyricsTooShort", $"{title} | {lines.Count} lines / {(int)duration.TotalSeconds}s");
            return LyricsLookupResult.NotFound;
        }

        // Restrict the adaptation filter to a Japanese catalogue title.
        if (data.SourceTitle != null && ContainsKanaText(data.SourceTitle) && IsChineseOnlyLyric(lines))
        {
            CrashLog.WriteNote("LyricsForeignFilled", $"{title} | {artist} | {lines.Count} lines");
            return LyricsLookupResult.NotFound;
        }

        // NetEase can return a separate timestamped translation lyric (tlyric). Match each
        // translation to the nearest original line; other providers simply leave this empty.
        if (!string.IsNullOrWhiteSpace(data.TranslationLyrics))
        {
            List<LyricLine> translated = ParseLrc(data.TranslationLyrics);
            if (translated.Count > 0)
                lines = AttachTranslations(lines, translated);
            else
            {
                string[] plainTranslations = data.TranslationLyrics.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (plainTranslations.Length == lines.Count)
                    lines = lines.Select((line, index) => line with { Translation = plainTranslations[index] }).ToList();
            }
        }
        if (LooksRomanized(string.Join(" ", lines.Select(l => l.Text)))) return LyricsLookupResult.NotFound;
        lines = lines.Select(l => l.Translation != null && !Useful(l.Text, l.Translation)
            ? l with { Translation = null } : l).ToList();
        return LyricsLookupResult.Found(new LyricsResult(title, artist, lines, IsPlaceholderLyric(lines)));
    }

    /// <summary>
    /// Provider filler such as 「纯音乐，请欣赏」. A genuinely instrumental track shows it, so it is
    /// kept — but it must not hide the real lyrics of the song the user is playing, which happens
    /// when a provider matched an instrumental/cover edition instead.
    /// </summary>
    private static bool IsPlaceholderLyric(IReadOnlyList<LyricLine> lines)
    {
        // The filler line can arrive wrapped in metadata lines ("出品人 : …", "纯音乐，请欣赏",
        // "推广 : …"), so every short line is inspected instead of only single-line payloads.
        if (lines.Count == 0 || lines.Count > 4) return false;
        foreach (LyricLine line in lines)
        {
            string text = line.Text.Trim();
            if (text.Length == 0 || text.Length > 16) continue;
            if (text.Contains("纯音乐", StringComparison.Ordinal)
                || text.Contains("純音樂", StringComparison.Ordinal)
                || text.Contains("請欣賞", StringComparison.Ordinal)
                || text.Contains("请欣赏", StringComparison.Ordinal)
                || text.Contains("暂无歌词", StringComparison.Ordinal)
                || text.Contains("暫無歌詞", StringComparison.Ordinal)
                || text.Contains("无歌词", StringComparison.Ordinal)
                || text.Contains("沒有歌詞", StringComparison.Ordinal)
                || text.Contains("Instrumental", StringComparison.OrdinalIgnoreCase)
                || text.Contains("No lyrics", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Matches sorted source/translation timelines in linear time instead of sorting the
    /// entire translation list again for every lyric line.</summary>
    private static List<LyricLine> AttachTranslations(IReadOnlyList<LyricLine> lines, IReadOnlyList<LyricLine> translations)
    {
        var result = new List<LyricLine>(lines.Count);
        int next = 0;
        foreach (var line in lines)
        {
            while (next < translations.Count && translations[next].Start < line.Start - TimeSpan.FromMilliseconds(800))
                next++;
            while (next + 1 < translations.Count &&
                   (translations[next + 1].Start - line.Start).Duration() < (translations[next].Start - line.Start).Duration())
                next++;
            if (next < translations.Count && (translations[next].Start - line.Start).Duration().TotalMilliseconds <= 800)
            {
                var translated = translations[next++].Text;
                result.Add(string.IsNullOrWhiteSpace(line.Translation) && Fingerprint(translated) != Fingerprint(line.Text)
                    ? line with { Translation = translated } : line);
            }
            else result.Add(line);
        }
        return result;
    }

    /// <summary>Metadata lines that are never sung lyrics.</summary>
    private static readonly Regex CreditLinePattern = new(
        @"^\s*(?:作词|作詞|作曲|编曲|編曲|制作人?|製作人?|监制|監製|混音|母带|母帶|录音|錄音|和声|和聲|吉他|贝斯|貝斯|鼓|键盘|鍵盤|词|詞|曲|演唱|出品人?|发行|發行|统筹|統籌|企划|企劃|推广|宣傳|宣传|营销|營銷|策划|策劃|版权|版權|鸣谢|特別鳴謝|特别鸣谢|OP|SP|Lyrics?|Composer|Arranger|Producer|Written\s+by|Music\s+by|Mixed\s+by|Mastered\s+by)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<LyricLine> WithoutCreditLines(List<LyricLine> lines)
    {
        if (lines.Count == 0) return lines;
        List<LyricLine> filtered = lines.Where(line => !CreditLinePattern.IsMatch(line.Text)).ToList();
        // A payload that was nothing but credits (or one stray line plus credits) is not lyrics.
        if (filtered.Count == 0 || (lines.Count >= 3 && filtered.Count < 2 && filtered.Count * 2 < lines.Count))
            return new List<LyricLine>();
        return filtered;
    }

    /// <summary>
    /// Drops the "Title - Artist" line that many LRC files place at 00:00 before the first lyric.
    /// Keeping it shows a phantom line and shifts every following sentence by one position.
    /// </summary>
    private static List<LyricLine> WithoutHeaderLine(List<LyricLine> lines, string title, string artist)
    {
        if (lines.Count < 2 || lines[0].Start > TimeSpan.FromSeconds(3)) return lines;

        string text = NormalizeForCompare(lines[0].Text);
        if (text.Length == 0) return lines;
        string wantedTitle = NormalizeForCompare(title);
        string wantedArtist = NormalizeForCompare(artist);
        bool looksLikeHeader = (wantedTitle.Length > 2 && text.Contains(wantedTitle, StringComparison.Ordinal))
            || (wantedArtist.Length > 2 && text.Contains(wantedArtist, StringComparison.Ordinal));
        // Only drop it when the payload has no translation attached to that line either.
        return looksLikeHeader && string.IsNullOrWhiteSpace(lines[0].Translation)
            ? lines.Skip(1).ToList()
            : lines;
    }

    #region title / artist variants

    /// <summary>
    /// Candidate title/artist pairs, most faithful first. The caller stops at the first pair that
    /// yields lyrics, so a track whose metadata is already exact costs a single request.
    /// </summary>
    private static IEnumerable<(string Title, string Artist)> BuildCandidates(string title, string artist)
    {
        List<string> artists = BuildArtistVariants(artist);
        foreach (string name in artists.Where(a => a.Length > 0))
            yield return (title, name);
    }

    private static List<string> BuildArtistVariants(string artist)
    {
        var variants = new List<string>();
        void Add(string? value)
        {
            value = CleanMetadata(value);
            if (string.IsNullOrWhiteSpace(value)) return;
            string cleaned = value.Trim(' ', ',', '&', '/', '-', ';', '、', '／');
            if (cleaned.Length == 0) return;
            if (!variants.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) variants.Add(cleaned);
        }

        Add(artist);

        // Apple Music sometimes reports the whole billing as "Artist — Album - Single"; the
        // primary credit is the part before the dash, so try that first.
        Add(Regex.Split(artist, @"\s+[—–]\s+|\s+-\s+")[0]);

        // "A & B", "A, B", "A、B", "A feat. B": providers usually index the main credit only.
        // "/" is intentionally not a separator so band names such as AC/DC survive.
        string primary = Regex.Split(artist, @"\s*(?:,|&|;|、|／|(?<!\b[A-Z]{2})/|\+|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\bx\b|\bvs\.?\b)\s*", RegexOptions.IgnoreCase)[0];
        Add(primary);

        return variants.Take(4).ToList();
    }

    private static string CollapseWhitespace(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    private static string CleanMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var buffer = new char[value.Length];
        int length = 0;
        foreach (char c in value)
        {
            if (char.IsControl(c) || c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060') continue;
            buffer[length++] = c;
        }
        return CollapseWhitespace(new string(buffer, 0, length));
    }

    #endregion

    #region HTTP

    /// <summary>
    /// GET/POST with bounded retries. Fresh requests and short backoff recover from intermittent TLS,
    /// stale pooled connections and transient provider errors without leaving the track unresolved.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, CancellationToken token)
    {
        Exception? last = null;
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using HttpRequestMessage request = requestFactory();
                request.Version = HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (attempt < maxAttempts && IsRetriableStatus(response.StatusCode))
                {
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), token);
                    continue;
                }
                return response;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsConnectionFailure(ex) && !token.IsCancellationRequested)
            {
                last = ex;
                if (IsTlsFailure(ex)) ResetClient();
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), token);
            }
        }

        throw last ?? new HttpRequestException("歌词服务器连接失败");
    }

    private static bool IsConnectionFailure(Exception ex)
    {
        for (Exception? cursor = ex; cursor is not null; cursor = cursor.InnerException)
        {
            if (cursor is HttpRequestException or IOException or SocketException or TaskCanceledException) return true;
        }
        return false;
    }

    private static bool IsTlsFailure(Exception ex)
    {
        for (Exception? cursor = ex; cursor is not null; cursor = cursor.InnerException)
        {
            if (cursor is System.Security.Authentication.AuthenticationException) return true;
            if (cursor.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase)) return true;
            if (cursor.Message.Contains("TLS", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void ResetClient()
    {
        lock (ClientGate)
        {
            HttpClient previous = _client;
            _client = CreateClient();
            // In-flight requests still hold the old handler. Dispose it only after they time out.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                previous.Dispose();
            });
        }
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 8,
            ConnectCallback = ConnectAsync
        };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        // LRCLIB asks clients to identify themselves; generic agents are rate limited harder.
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"MusicFloat/{LyricsServiceBuild} (https://github.com/QPONH/Apple-Music-Hotkeys)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>Prefer IPv4. A black-holed IPv6 route is a common reason the first handshake never returns.</summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        DnsEndPoint endpoint = context.DnsEndPoint;
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            addresses = Array.Empty<IPAddress>();
        }

        Exception? last = null;
        foreach (IPAddress address in addresses.OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await socket.ConnectAsync(address, endpoint.Port, timeout.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                last = ex;
                socket.Dispose();
            }
        }

        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
        throw new HttpRequestException($"无法连接歌词服务器 {endpoint.Host}", last);
    }

    #endregion

    #region LRCLIB

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryLrclibCandidatesAsync(
        IReadOnlyList<(string Title, string Artist)> candidates, string album, TimeSpan duration, CancellationToken token)
    {
        try
        {
            bool failed = false;
            LrcLibResponse? alternate = null;
            (string title, string artist) = candidates[0];

            if (!string.IsNullOrWhiteSpace(artist))
            {
                (LrcLibResponse? exact, bool exactFailed) = await LrclibGetAsync(title, artist, album, duration, token);
                failed |= exactFailed;
                if (ExactResponse(exact, title, artist, album, duration))
                {
                    if (string.IsNullOrWhiteSpace(album) || string.IsNullOrWhiteSpace(exact!.AlbumName) || AlbumMatch(album, exact.AlbumName)) return (exact, false);
                    alternate ??= exact;
                }

                bool narrowed = duration > TimeSpan.Zero || !string.IsNullOrWhiteSpace(album);
                if (narrowed && alternate == null)
                {
                    // Duration or album from SMTC is sometimes just wrong enough to 404 an exact hit.
                    (LrcLibResponse? broad, bool broadFailed) = await LrclibGetAsync(title, artist, string.Empty, TimeSpan.Zero, token);
                    failed |= broadFailed;
                    if (ExactResponse(broad, title, artist, album, duration))
                    {
                        if (string.IsNullOrWhiteSpace(album) || AlbumMatch(album, broad!.AlbumName)) return (broad, false);
                        alternate = broad;
                    }
                }
            }

            (LrcLibResponse? searched, bool searchFailed) = await SearchLrclibAsync(title, artist, album, duration, token);
            failed |= searchFailed;
            if (searched != null || alternate != null)
                return (PickBest(new[] { searched, alternate }.OfType<LrcLibResponse>().ToList(), title, artist, album, duration), false);

            for (int i = 1; i < Math.Min(3, candidates.Count); i++)
            {
                if (string.IsNullOrWhiteSpace(candidates[i].Artist)) continue;
                (LrcLibResponse? alt, bool altFailed) = await LrclibGetAsync(candidates[i].Title, candidates[i].Artist, string.Empty, TimeSpan.Zero, token);
                failed |= altFailed;
                if (ExactResponse(alt, title, artist, album, duration))
                {
                    if (string.IsNullOrWhiteSpace(album) || AlbumMatch(album, alt!.AlbumName)) return (alt, false);
                    alternate ??= alt;
                }
            }

            return (alternate, failed);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CrashLog.Write(ex, "Lyrics:LRCLIB");
            return (null, true);
        }
    }

    private static async Task<(LrcLibResponse? Data, bool Failed)> LrclibGetAsync(string title, string artist, string album, TimeSpan duration, CancellationToken token)
    {
        string query = $"track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
        if (!string.IsNullOrWhiteSpace(album)) query += $"&album_name={Uri.EscapeDataString(album)}";
        if (duration >= TimeSpan.FromSeconds(1) && duration <= TimeSpan.FromMinutes(30))
            query += $"&duration={Math.Round(duration.TotalSeconds).ToString(CultureInfo.InvariantCulture)}";

        using HttpResponseMessage exact = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"https://lrclib.net/api/get?{query}"), token);
        if (!exact.IsSuccessStatusCode) return (null, IsRetriableStatus(exact.StatusCode));

        LrcLibResponse? exactResult = await exact.Content.ReadFromJsonAsync<LrcLibResponse>(token);
        return exactResult?.Instrumental == true || HasLyrics(exactResult) ? (exactResult, false) : (null, false);
    }

    /// <summary>
    /// Free-text / fielded search. Needed when the exact-match endpoint returns 404 because the
    /// stored title or artist differs slightly from what Apple Music reports.
    /// </summary>
    private static async Task<(LrcLibResponse? Data, bool Failed)> SearchLrclibAsync(string title, string artist, string album, TimeSpan duration, CancellationToken token)
    {
        bool failed = false;
        var urls = new List<string>();
        if (!string.IsNullOrWhiteSpace(artist))
        {
            string albumQuery = string.IsNullOrWhiteSpace(album) ? string.Empty : $"&album_name={Uri.EscapeDataString(album)}";
            urls.Add($"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}{albumQuery}");
        }
        urls.Add($"https://lrclib.net/api/search?q={Uri.EscapeDataString(string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}")}");

        foreach (string url in urls)
        {
            using HttpResponseMessage response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), token);
            if (!response.IsSuccessStatusCode)
            {
                failed |= IsRetriableStatus(response.StatusCode);
                continue;
            }

            List<LrcLibResponse>? results = await response.Content.ReadFromJsonAsync<List<LrcLibResponse>>(token);
            LrcLibResponse? best = PickBest(results, title, artist, album, duration);
            if (best is not null) return (best, false);
        }

        return (null, failed);
    }

    private static string NormalizeKeepingBrackets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", string.Empty);
    }

    private static LrcLibResponse? PickBest(List<LrcLibResponse>? results, string title, string artist, string album, TimeSpan duration)
    {
        if (results is null || results.Count == 0) return null;


        double wantedSeconds = duration.TotalSeconds;

        LrcLibResponse? best = null;
        double bestScore = double.MaxValue;

        foreach (LrcLibResponse item in results)
        {
            if (!HasLyrics(item) && !item.Instrumental) continue;
            if (LooksRomanized(item.SyncedLyrics ?? item.PlainLyrics)) continue;
            if (item.SyncedLyrics != null && !HeaderMatches(title, artist, item.SyncedLyrics)) continue;



            double? durationDiff = wantedSeconds >= 5 && item.Duration is > 0
                ? Math.Abs(item.Duration.Value - wantedSeconds) : null;
            double? score = ScoreCandidate(title, artist, item.TrackName, item.ArtistName, durationDiff, album, item.AlbumName);
            if (score is not double candidateScore) continue;

            if (candidateScore < bestScore)
            {
                bestScore = candidateScore;
                best = item;
            }
        }

        return best;
    }

    private static bool HasLyrics(LrcLibResponse? data) =>
        data is not null &&
        (!string.IsNullOrWhiteSpace(data.SyncedLyrics) || !string.IsNullOrWhiteSpace(data.PlainLyrics));

    #endregion

    #region NetEase / KuGou / lyrics.ovh fallbacks

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryNeteaseCandidatesAsync(
        IReadOnlyList<(string Title, string Artist)> candidates, string album, TimeSpan duration, bool preferTranslation,
        CancellationToken token)
    {
        // NetEase rate-limits anonymous clients. Hammering it after a failure (the overlay retries
        // three times per track) turns a short hiccup into minutes of "no lyrics", so a failed
        // attempt parks this provider for a while.
        if (DateTime.UtcNow < _neteaseCooldownUntil) return (null, true);
        try
        {
            bool failed = false;
            int tried = 0;
            foreach ((string title, string artist) in candidates)
            {
                if (tried++ >= 2) break;
                (LrcLibResponse? data, bool callFailed) = await TryNeteaseAsync(title, artist, album, duration, preferTranslation, token);
                failed |= callFailed;
                if (data is not null)
                {
                    _neteaseCooldownUntil = default;   // a reply means the provider works again
                    return (data, false);
                }
            }
            if (failed) _neteaseCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, failed);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CrashLog.Write(ex, "Lyrics:Netease");
            _neteaseCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, true);
        }
    }

    /// <summary>How long a provider is skipped after it starts failing, so a limit is not aggravated.</summary>
    private static readonly TimeSpan ProviderCooldown = TimeSpan.FromSeconds(20);
    private static DateTime _neteaseCooldownUntil;
    private static DateTime _kugouCooldownUntil;
    private static DateTime _kuwoCooldownUntil;

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryNeteaseAsync(
        string title, string artist, string album, TimeSpan duration, bool preferTranslation, CancellationToken token)
    {
        bool failed = false;
        // "(feat. 初音ミク)", "(Live)" and "- Single" decorations make the NetEase search miss the
        // very track it indexes, so the core title/artist is searched first, then the full text.
        foreach (string searchText in BuildNeteaseSearchTexts(title, artist))
        {
            NeteaseSearchResponse? results = null;
            foreach (string endpoint in NeteaseSearchEndpoints)
            {
                using HttpResponseMessage search = await SendAsync(
                    () => NetEaseRequest($"{endpoint}{Uri.EscapeDataString(searchText)}"), token);
                if (!search.IsSuccessStatusCode)
                {
                    failed |= IsRetriableStatus(search.StatusCode) || search.StatusCode == HttpStatusCode.Forbidden;
                    continue;
                }

                results = await search.Content.ReadFromJsonAsync<NeteaseSearchResponse>(token);
                if (results?.Code is > 0 and not 200) failed = true;
                if (results?.Result?.Songs is { Count: > 0 }) break;
            }

            // Several catalogue entries can share title/artist/duration; only some carry a lyric
            // (and a translation). Preference order: complete + translated, complete, translated,
            // anything — because an entry for a shorter edit yields lyrics that stop halfway.
            LrcLibResponse? completeWithoutTranslation = null;
            LrcLibResponse? completeTranslated = null;
            LrcLibResponse? kanaComplete = null;
            LrcLibResponse? incompleteTranslated = null;
            LrcLibResponse? anyFallback = null;
            foreach (NeteaseSong song in RankNeteaseSongs(results?.Result?.Songs, title, artist, album, duration))
            {
                // The lyric endpoint is mirrored on several NetEase hosts. A single blocked host (the
                // failure seen in the field is a TLS reset on music.163.com) must not cost the lyrics.
                NeteaseLyricsResponse? data = null;
                foreach (string lyricEndpoint in NeteaseLyricEndpoints)
                {
                    string lyricsUrl = $"{lyricEndpoint}{song.Id}&lv=-1&kv=-1&tv=-1";
                    using HttpResponseMessage lyrics = await SendAsync(() => NetEaseRequest(lyricsUrl), token);
                    if (!lyrics.IsSuccessStatusCode)
                    {
                        failed |= IsRetriableStatus(lyrics.StatusCode) || lyrics.StatusCode == HttpStatusCode.Forbidden;
                        continue;
                    }

                    data = await lyrics.Content.ReadFromJsonAsync<NeteaseLyricsResponse>(token);
                    if (!string.IsNullOrWhiteSpace(data?.Lrc?.Lyric)) break;
                }

                string? synced = data?.Lrc?.Lyric;
                if (string.IsNullOrWhiteSpace(synced)) continue;
                if (!HeaderMatches(title, artist, synced)) continue;
                if (Regex.IsMatch(synced, @"(?i)^(?:\[[^\]]+\]\s*)*(?:纯音乐[，, ]*请欣赏|純音樂[，, ]*請欣賞|instrumental)\s*$"))
                    return (new LrcLibResponse { Instrumental = true }, false);
                var response = new LrcLibResponse
                {
                    TrackName = title,
                    ArtistName = artist,
                    SyncedLyrics = synced,
                    TranslationLyrics = data?.Tlyric?.Lyric,
                    SourceTitle = song.Name,
                    SourceArtist = song.ArtistList is { Count: > 0 }
                        ? string.Join(", ", song.ArtistList.Select(item => item.Name))
                        : null
                };
                // Several entries can share title/artist/duration. Preference: complete + translated,
                // complete, translated, anything — an entry for a shorter edit stops halfway.
                if (!HeaderMatches(title, artist, synced)) continue;
                bool complete = LrcCoversTrack(synced, duration);
                if (LooksRomanized(synced)) continue;
                bool translated = !string.IsNullOrWhiteSpace(response.TranslationLyrics) &&
                    (!ContainsKanaText(synced) || Han(response.TranslationLyrics));
                if (complete && AlbumMatch(album, song.AlbumName) && (translated || !preferTranslation))
                    return (response, false);
                bool kana = ContainsKanaText(synced);
                if (complete && kana && (!preferTranslation || translated)) return (response, false);
                if (complete && kana) kanaComplete ??= response;
                if (complete && (!preferTranslation || translated)) return (response, false);
                if (complete && translated) completeTranslated ??= response;
                if (complete) completeWithoutTranslation ??= response;
                else if (translated) incompleteTranslated ??= response;
                anyFallback ??= response;
            }

            // A translated entry (a Chinese re-lyric of a Japanese song) can rank above the original,
            // so any complete candidate carrying kana wins first.
            LrcLibResponse? best = kanaComplete ?? completeTranslated ?? completeWithoutTranslation
                ?? incompleteTranslated ?? anyFallback;
            if (best is not null) return (best, false);
        }
        return (null, failed);
    }

    private static readonly string[] NeteaseSearchEndpoints =
    {
        "https://music.163.com/api/cloudsearch/pc?type=1&limit=12&s=",
        "https://interface.music.163.com/api/cloudsearch/pc?type=1&limit=12&s=",
        "https://interface3.music.163.com/api/cloudsearch/pc?type=1&limit=12&s=",
        "https://music.163.com/api/search/get/web?type=1&limit=12&s="
    };

    private static readonly string[] NeteaseLyricEndpoints =
    {
        "https://music.163.com/api/song/lyric?id=",
        "https://interface.music.163.com/api/song/lyric?id=",
        "https://interface3.music.163.com/api/song/lyric?id="
    };

    private static List<string> BuildNeteaseSearchTexts(string title, string artist)
    {
        string coreTitle = Regex.Replace(title, @"\s*[\(\[（【].*?[\)\]）】]\s*", " ").Trim();
        if (coreTitle.Length == 0) coreTitle = title;
        // Apple Music reports the whole billing line as the artist for some albums
        // ("Michael Jackson — Thriller (25th Anniversary) [Deluxe Edition]"). Searching NetEase
        // with that string returns mashup entries and lost the real track, so the dash-split lead
        // credit is used, exactly like the KuGou provider already did.
        string leadArtist = Regex.Split(artist, @"\s+[—–]\s+|\s+-\s+")[0].Trim();
        string coreArtist = Regex.Split(leadArtist,
            @"\s*(?:,|&|;|、|／|(?<!\b[A-Z]{2})/|\+|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\bx\b|\bvs\.?\b)\s*",
            RegexOptions.IgnoreCase)[0].Trim();

        var texts = new List<string>();
        void Add(string value)
        {
            value = value.Trim();
            if (value.Length == 0) return;
            if (!texts.Contains(value, StringComparer.OrdinalIgnoreCase)) texts.Add(value);
        }

        Add(string.IsNullOrWhiteSpace(coreArtist) ? coreTitle : $"{coreTitle} {coreArtist}");
        Add(string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}");
        // The title on its own finds a localized entry whose translated title shares no words with
        // the reported one ("Magic Maid" →「マジック・メイド」). It is only worth an extra request when
        // the reported title is Latin and the catalogue may hold a CJK translation; adding it
        // unconditionally multiplied the search traffic and tripped NetEase's rate limit, which
        // surfaced as "no lyrics" for a whole session.
        if (IsLatinTitle(coreTitle)) Add(coreTitle);
        return texts;
    }

    /// <summary>True when the text is written without CJK characters (a translated title would differ).</summary>
    private static bool IsLatinTitle(string text)
    {
        if (text.Length == 0) return false;
        foreach (char c in text)
        {
            if (c >= 0x2E80) return false;
        }
        return true;
    }

    private static HttpRequestMessage BrowserRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        return request;
    }

    private static HttpRequestMessage NetEaseRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        // The shared MusicFloat user agent is rejected by NetEase (empty body / 403), which
        // presented as "this song has no lyrics" for the whole Chinese catalog.
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.Referrer = new Uri("https://music.163.com/");
        request.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=8.9.70");
        return request;
    }

    /// <summary>
    /// Ranks the NetEase hits instead of returning only the best one: the catalogue often holds
    /// several entries for the same track (duplicates, re-releases) and only some of them carry a
    /// lyric, so the caller walks the list until it finds one with content and a translation.
    /// </summary>
    private static List<NeteaseSong> RankNeteaseSongs(List<NeteaseSong>? songs, string title, string artist, string album, TimeSpan duration)
    {
        var ranked = new List<(NeteaseSong Song, double Score)>();
        if (songs is null || songs.Count == 0) return new List<NeteaseSong>();


        double wantedSeconds = duration.TotalSeconds;

        foreach (NeteaseSong song in songs)
        {
            if (song.Id <= 0) continue;

            // Bracket contents are stripped by NormalizeForCompare, so an edition label such as
            // "Override (English Cover)" would otherwise look identical to the original title.
            string? lead = song.ArtistList is { Count: > 0 } credits ? string.Join(", ", credits.Select(a => a.Name)) : null;
            double? durationDiff = wantedSeconds >= 5 && song.LengthMs is > 0
                ? Math.Abs(song.LengthMs.Value / 1000d - wantedSeconds) : null;
            var name = song.Name;
            if (!TitleMatches(title, name) && durationDiff is <= 1.5 && !Edition.IsMatch(name ?? "")
                && !Edition.IsMatch(title) && !Instrumental(name ?? "") &&
                new[] { song.Alias, song.Translations, song.TransNames }.OfType<string[]>()
                    .SelectMany(x => x).Any(alias => TitleMatches(title, alias)))
                name = title;
            double? score = ScoreCandidate(title, artist, name, lead, durationDiff, album, song.AlbumName);
            if (score is not double candidateScore) continue;
            ranked.Add((song, candidateScore));
        }

        return ranked.OrderBy(item => item.Score).Take(4).Select(item => item.Song).ToList();
    }

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryKugouAsync(string title, string artist, TimeSpan duration, CancellationToken token)
    {
        if (DateTime.UtcNow < _kugouCooldownUntil) return (null, true);
        try
        {
            // Apple Music can report "Artist — Album - Single"; the album part only pollutes the
            // search keyword and made KuGou return nothing.
            string searchArtist = Regex.Split(artist, @"\s+[—–]\s+|\s+-\s+")[0].Trim();
            bool failed = false;

            async Task<List<KugouHit>> SearchAsync(string searchText)
            {
                string url = "https://songsearch.kugou.com/song_search_v2?page=1&pagesize=8&userid=-1&platform=WebFilter&filter=2&iscorrection=1&privilege_filter=0&keyword="
                    + Uri.EscapeDataString(searchText);
                using HttpResponseMessage search = await SendAsync(() => BrowserRequest(url), token);
                if (!search.IsSuccessStatusCode)
                {
                    failed = IsRetriableStatus(search.StatusCode) || search.StatusCode == HttpStatusCode.Forbidden;
                    return new List<KugouHit>();
                }

                return ReadKugouHits(await search.Content.ReadAsStringAsync(token));
            }

            string keyword = string.IsNullOrWhiteSpace(searchArtist) ? title : $"{searchArtist} {title}";
            List<KugouHit> hits = await SearchAsync(keyword);
            List<KugouHit> ranked = RankKugouHits(hits, title, searchArtist, duration);
            if (ranked.Count == 0 && !string.Equals(keyword, title, StringComparison.Ordinal) && IsLatinTitle(title))
            {
                // A translated catalogue entry shares no words with the reported title, so the
                // "artist title" query misses it while the bare title still finds it. Restricted to
                // Latin titles so ordinary tracks do not pay for a second search.
                hits = await SearchAsync(title);
                ranked = RankKugouHits(hits, title, searchArtist, duration);
            }

            foreach (KugouHit hit in ranked)
            {
                int durationMs = hit.DurationSeconds > 0
                    ? (int)Math.Round(hit.DurationSeconds * 1000)
                    : (int)Math.Round(Math.Max(0, duration.TotalMilliseconds));
                string lyricKeyword = string.IsNullOrWhiteSpace(hit.Singer) ? hit.Song : $"{hit.Singer} - {hit.Song}";
                string lyricSearch = $"https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword={Uri.EscapeDataString(lyricKeyword)}&duration={durationMs}&hash={Uri.EscapeDataString(hit.Hash)}";
                using HttpResponseMessage found = await SendAsync(() => BrowserRequest(lyricSearch), token);
                if (!found.IsSuccessStatusCode)
                {
                    failed |= IsRetriableStatus(found.StatusCode);
                    continue;
                }

                using JsonDocument lyricDoc = JsonDocument.Parse(await found.Content.ReadAsStringAsync(token));
                if (lyricDoc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!lyricDoc.RootElement.TryGetProperty("candidates", out JsonElement candidates) || candidates.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (JsonElement candidate in candidates.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object) continue;
                    string lyricTitle = FirstString(candidate, "song", "songname");
                    string lyricArtist = FirstString(candidate, "singer", "artist");
                    if (lyricTitle.Length > 0 && SongName(lyricTitle) != SongName(title) ||
                        lyricArtist.Length > 0 && !ArtistMatches(searchArtist, lyricArtist)) continue;
                    string id = candidate.TryGetProperty("id", out JsonElement idElement) ? idElement.ToString() : string.Empty;
                    string accessKey = candidate.TryGetProperty("accesskey", out JsonElement keyElement) ? keyElement.GetString() ?? string.Empty : string.Empty;
                    if (id.Length == 0 || accessKey.Length == 0) continue;

                    string download = $"https://lyrics.kugou.com/download?ver=1&client=pc&id={Uri.EscapeDataString(id)}&accesskey={Uri.EscapeDataString(accessKey)}&fmt=lrc&charset=utf8";
                    using HttpResponseMessage lyric = await SendAsync(() => BrowserRequest(download), token);
                    if (!lyric.IsSuccessStatusCode) continue;

                    using JsonDocument downloadDoc = JsonDocument.Parse(await lyric.Content.ReadAsStringAsync(token));
                    string? content = downloadDoc.RootElement.TryGetProperty("content", out JsonElement contentElement) ? contentElement.GetString() : null;
                    string? text = DecodeKugouLyric(content);
                    if (!string.IsNullOrWhiteSpace(text))
                        return (new LrcLibResponse
                    {
                        TrackName = hit.Song,
                        ArtistName = hit.Singer,
                        SyncedLyrics = text,
                        SourceTitle = hit.Song,
                        SourceArtist = hit.Singer
                    }, false);
                }
            }

            if (failed) _kugouCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, failed);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CrashLog.Write(ex, "Lyrics:Kugou");
            _kugouCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, true);
        }
    }

    /// <summary>
    /// Kuwo (酷我音乐): reachable from mainland China without a proxy, and it indexes both the
    /// Chinese and the international catalogue. It carries synced lyrics only (no translation).
    /// </summary>
    private static async Task<(LrcLibResponse? Data, bool Failed)> TryKuwoAsync(
        IReadOnlyList<(string Title, string Artist)> candidates, TimeSpan duration, CancellationToken token)
    {
        try
        {
            bool failed = false;
            int tried = 0;
            foreach ((string title, string artist) in candidates)
            {
                // One search per provider keeps five concurrent sources from flooding the network
                // (and the UI) on every track change.
                if (tried++ >= 1) break;
                (LrcLibResponse? data, bool callFailed) = await TryKuwoCandidateAsync(title, artist, duration, token);
                failed |= callFailed;
                if (data is not null) return (data, false);
            }
            if (failed) _kuwoCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, failed);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CrashLog.Write(ex, "Lyrics:Kuwo");
            _kuwoCooldownUntil = DateTime.UtcNow + ProviderCooldown;
            return (null, true);
        }
    }

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryKuwoCandidateAsync(
        string title, string artist, TimeSpan duration, CancellationToken token)
    {
        if (DateTime.UtcNow < _kuwoCooldownUntil) return (null, true);
        string keyword = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";

        async Task<List<long>> SearchAsync(string searchText)
        {
            string url = "https://search.kuwo.cn/r.s?all=" + Uri.EscapeDataString(searchText)
                + "&ft=music&client=kt&pn=0&rn=10&rformat=json&encoding=utf8";
            using HttpResponseMessage search = await SendAsync(() => BrowserRequest(url), token);
            if (!search.IsSuccessStatusCode) return new List<long>();
            string payload = await search.Content.ReadAsStringAsync(token);
            // The Kuwo payload is a large JS-ish literal; scanning it must never run on the UI thread.
            return await Task.Run(() => RankKuwoSongIds(payload, title, artist, duration), token);
        }

        List<long> musicIds = await SearchAsync(keyword);
        if (musicIds.Count == 0 && !string.Equals(keyword, title, StringComparison.Ordinal) && IsLatinTitle(title))
        {
            // A translated catalogue entry shares no words with the reported title, so the
            // "title artist" query misses it while the bare title still finds it.
            musicIds = await SearchAsync(title);
        }

        foreach (long musicId in musicIds)
        {
            string lyricUrl = $"https://m.kuwo.cn/newh5/singles/songinfoandlrc?musicId={musicId}&httpsStatus=1";
            using HttpResponseMessage lyric = await SendAsync(() => BrowserRequest(lyricUrl), token);
            if (!lyric.IsSuccessStatusCode) continue;

            string? lrc = ReadKuwoLyric(await lyric.Content.ReadAsStringAsync(token));
            if (string.IsNullOrWhiteSpace(lrc)) continue;
            return (new LrcLibResponse { TrackName = title, ArtistName = artist, SyncedLyrics = lrc }, false);
        }
        return (null, false);
    }

    /// <summary>
    /// Reads the Kuwo search payload (a JS-ish literal) and returns the best music ids in ranked
    /// order: the top hit can be an edition without a lyric, so a couple of alternatives are kept.
    /// </summary>
    private static List<long> RankKuwoSongIds(string json, string title, string artist, TimeSpan duration)
    {


        double wantedSeconds = duration.TotalSeconds;

        var ranked = new List<(long Id, double Score)>();
        // Kuwo answers with a JS-ish literal (single quotes, &nbsp; entities, hundreds of KB). A
        // nested-quantifier regex over that text backtracked for seconds and froze the overlay on
        // every track change, so the objects are sliced out with a single linear scan instead.
        foreach (string item in ScanJsonLikeObjects(json))
        {
            string name = HtmlDecode(JsonLikeValue(item, "SONGNAME", "NAME"));
            string singer = HtmlDecode(JsonLikeValue(item, "ARTIST"));
            string rid = JsonLikeValue(item, "MUSICRID");
            double seconds = double.TryParse(JsonLikeValue(item, "DURATION"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;
            if (name.Length == 0 || !rid.StartsWith("MUSIC_", StringComparison.OrdinalIgnoreCase)) continue;
            if (!long.TryParse(rid["MUSIC_".Length..], out long id)) continue;

            double? difference = wantedSeconds >= 5 && seconds > 0 ? Math.Abs(seconds - wantedSeconds) : null;
            double? score = ScoreCandidate(title, artist, name, singer, difference);
            if (score is not double value) continue;
            ranked.Add((id, value));
        }

        return ranked.OrderBy(item => item.Score).Take(2).Select(item => item.Id).ToList();
    }

    /// <summary>
    /// Slices the song objects out of Kuwo's JS-ish literal (single quotes, hundreds of KB) in one
    /// linear pass. A nested-quantifier regex over that text backtracked for seconds and froze the
    /// overlay on every track change. String literals are skipped so braces in text cannot break the
    /// nesting count.
    /// </summary>
    private static IEnumerable<string> ScanJsonLikeObjects(string text)
    {
        int searchFrom = text.IndexOf("abslist", StringComparison.OrdinalIgnoreCase);
        int index = searchFrom < 0 ? 0 : searchFrom;

        while (index < text.Length)
        {
            if (text[index] != '{')
            {
                index++;
                continue;
            }

            int depth = 0;
            int end = -1;
            for (int cursor = index; cursor < text.Length; cursor++)
            {
                char current = text[cursor];
                if (current is '\'' or '"')
                {
                    char quote = current;
                    cursor++;
                    while (cursor < text.Length)
                    {
                        if (text[cursor] == '\\') cursor++;
                        else if (text[cursor] == quote) break;
                        cursor++;
                    }
                    if (cursor >= text.Length) yield break;
                    continue;
                }

                if (current == '{')
                {
                    depth++;
                }
                else if (current == '}' && --depth == 0)
                {
                    end = cursor;
                    break;
                }
            }

            if (end < 0) yield break;
            yield return text[index..(end + 1)];
            index = end + 1;
        }
    }

    /// <summary>Pulls a plain value out of the loosely-quoted Kuwo literal (no HTML escaping).</summary>
    private static string JsonLikeValue(string source, params string[] names)
    {
        foreach (string name in names)
        {
            Match match = Regex.Match(source,
                "['\"]" + Regex.Escape(name) + "['\"]\\s*:\\s*(?:\"([^\"]*)\"|'([^']*)'|([^,}]*))");
            if (!match.Success) continue;
            string value = match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Value;
            value = value.Trim().Trim('\'', '"');
            if (value.Length > 0) return value;
        }
        return string.Empty;
    }

    private static string HtmlDecode(string value) =>
        System.Net.WebUtility.HtmlDecode(value.Replace("\\u0026", "&", StringComparison.Ordinal)).Trim();

    /// <summary>Turns Kuwo's line list into an LRC document so the normal parser can be reused.</summary>
    private static string? ReadKuwoLyric(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        // TryGetProperty throws on a non-object element: Kuwo answers {"data":null} for tracks
        // without lyrics, which used to surface as InvalidOperationException in the log.
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!document.RootElement.TryGetProperty("data", out JsonElement data)) return null;
        if (data.ValueKind != JsonValueKind.Object) return null;
        if (!data.TryGetProperty("lrclist", out JsonElement lines) || lines.ValueKind != JsonValueKind.Array) return null;

        var builder = new System.Text.StringBuilder();
        foreach (JsonElement line in lines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object) continue;
            string text = line.TryGetProperty("lineLyric", out JsonElement textElement) ? textElement.GetString() ?? string.Empty : string.Empty;
            string time = line.TryGetProperty("time", out JsonElement timeElement) ? timeElement.ToString() : string.Empty;
            if (text.Length == 0 || !double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)) continue;
            builder.Append('[').Append(TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss\.ff", CultureInfo.InvariantCulture)).Append(']')
                .Append(text).Append('\n');
        }
        return builder.Length == 0 ? null : builder.ToString();
    }

    private readonly record struct KugouHit(string Hash, string Song, string Singer, double DurationSeconds);

    private static List<KugouHit> ReadKugouHits(string json)
    {
        var hits = new List<KugouHit>();
        using JsonDocument doc = JsonDocument.Parse(json);
        // Same guard as the other providers: TryGetProperty throws on non-object elements.
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return hits;
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data)) return hits;
        if (data.ValueKind != JsonValueKind.Object) return hits;
        if (!data.TryGetProperty("lists", out JsonElement list) && !data.TryGetProperty("info", out list)) return hits;
        if (list.ValueKind != JsonValueKind.Array) return hits;

        foreach (JsonElement item in list.EnumerateArray())
        {
            string hash = FirstString(item, "FileHash", "filehash", "hash");
            string song = FirstString(item, "SongName", "songname", "songName");
            string singer = FirstString(item, "SingerName", "singername", "singerName");
            double seconds = FirstDouble(item, "Duration", "duration");
            if (hash.Length == 0 || song.Length == 0) continue;
            hits.Add(new KugouHit(hash, song, singer, seconds));
        }
        return hits;
    }

    /// <summary>
    /// Ranked KuGou hits instead of only the best one: the winner can be an entry whose lyric
    /// endpoint returns nothing (instrumental editions, region-locked releases), so the caller
    /// walks a couple of alternatives before giving up.
    /// </summary>
    private static List<KugouHit> RankKugouHits(List<KugouHit> hits, string title, string artist, TimeSpan duration)
    {
        var ranked = new List<(KugouHit Hit, double Score)>();
        if (hits.Count == 0) return new List<KugouHit>();


        double wantedSeconds = duration.TotalSeconds;

        foreach (KugouHit hit in hits)
        {


            double? durationDiff = wantedSeconds >= 5 && hit.DurationSeconds > 0
                ? Math.Abs(hit.DurationSeconds - wantedSeconds) : null;
            double? score = ScoreCandidate(title, artist, hit.Song, hit.Singer, durationDiff);
            if (score is not double candidateScore) continue;
            ranked.Add((hit, candidateScore));
        }

        return ranked.OrderBy(item => item.Score).Take(2).Select(item => item.Hit).ToList();
    }

    private static string? DecodeKugouLyric(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        string trimmed = content.Trim();
        try
        {
            byte[] bytes = Convert.FromBase64String(trimmed);
            string text = Encoding.UTF8.GetString(bytes);
            if (text.Contains('[', StringComparison.Ordinal) || text.Contains('\n', StringComparison.Ordinal)) return text;
        }
        catch (FormatException)
        {
            // Some responses are already plain LRC.
        }
        return trimmed.Contains('[', StringComparison.Ordinal) ? trimmed : null;
    }

    private static string FirstString(JsonElement item, params string[] names)
    {
        if (item.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (string name in names)
        {
            if (!item.TryGetProperty(name, out JsonElement value)) continue;
            string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return string.Empty;
    }

    private static double FirstDouble(JsonElement item, params string[] names)
    {
        if (item.ValueKind != JsonValueKind.Object) return 0;
        foreach (string name in names)
        {
            if (!item.TryGetProperty(name, out JsonElement value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)) return number;
            if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return parsed;
        }
        return 0;
    }

    private static async Task<(LrcLibResponse? Data, bool Failed)> TryLyricsOvhAsync(string title, string artist, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(artist)) return (null, false);

        try
        {
            using HttpResponseMessage response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(artist)}/{Uri.EscapeDataString(title)}"), token);
            if (!response.IsSuccessStatusCode) return (null, IsRetriableStatus(response.StatusCode));

            LyricsOvhResponse? result = await response.Content.ReadFromJsonAsync<LyricsOvhResponse>(token);
            return string.IsNullOrWhiteSpace(result?.Lyrics) ? (null, false) : (new LrcLibResponse { PlainLyrics = result.Lyrics }, false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // Any failure here must stay local: this provider is an optional fallback and an
            // unhandled transport error used to propagate out of the lookup entirely.
            CrashLog.Write(ex, "Lyrics:LyricsOvh");
            return (null, true);
        }
    }

    #endregion

    #region parsing / helpers

    // [mm:ss], [mm:ss.xx] and [mm:ss:xx] (colon fraction, common in NetEase / KuGou LRC).
    private static readonly Regex Timestamp = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,4})?)\]");
    // Enhanced LRC keeps word timings inside the text: "<00:12.34>word".
    private static readonly Regex WordTiming = new(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,4})?>");

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        int offsetMilliseconds = 0;
        Match offsetMatch = Regex.Match(lrc, @"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
        if (offsetMatch.Success) int.TryParse(offsetMatch.Groups[1].Value, out offsetMilliseconds);

        foreach (string raw in lrc.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            MatchCollection matches = Timestamp.Matches(raw);
            if (matches.Count == 0) continue;

            string text = Timestamp.Replace(raw, string.Empty);
            text = WordTiming.Replace(text, string.Empty).Trim();
            if (string.IsNullOrEmpty(text)) continue;

            foreach (Match match in matches)
            {
                if (!int.TryParse(match.Groups[1].Value, out int minutes)) continue;
                if (!double.TryParse(match.Groups[2].Value.Replace(':', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)) continue;
                TimeSpan start = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds) + TimeSpan.FromMilliseconds(offsetMilliseconds);
                result.Add(new LyricLine(start < TimeSpan.Zero ? TimeSpan.Zero : start, text));
            }
        }

        return result.OrderBy(line => line.Start).ToList();
    }

    private static string? StripSyncedToPlain(string? synced)
    {
        if (string.IsNullOrWhiteSpace(synced)) return null;
        var lines = new List<string>();
        foreach (string raw in synced.Replace("\r", string.Empty).Split('\n'))
        {
            string text = Regex.Replace(raw, @"\[[^\]]*\]", " ");
            text = Regex.Replace(text, @"<\d{1,3}:\d{1,2}(?:[.:]\d{1,4})?>", " ");
            text = CollapseWhitespace(text);
            if (text.Length == 0) continue;
            lines.Add(text);
        }
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private static List<LyricLine> SpreadPlainLyrics(string? plainLyrics, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(plainLyrics)) return new List<LyricLine>();
        string[] lines = plainLyrics.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return new List<LyricLine>();
        double seconds = duration.TotalSeconds > 0 ? duration.TotalSeconds / lines.Length : 4;
        return lines.Select((text, index) => new LyricLine(TimeSpan.FromSeconds(index * seconds), text)).ToList();
    }

    /// <summary>Comparison key that ignores decorations which providers spell differently.</summary>
    private static string NormalizeForCompare(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string lowered = value.ToLowerInvariant();
        lowered = Regex.Replace(lowered, @"[\(\[（【][^\)\]）】]*[\)\]）】]", " ");
        lowered = Regex.Replace(lowered, @"[^\p{L}\p{N}]+", string.Empty);
        return lowered;
    }

    /// <summary>
    /// True when the lyric is written in Chinese: plenty of Han characters and no kana at all.
    /// A Japanese lyric always contains kana, so this only catches Chinese text.
    /// </summary>
    private static bool IsChineseOnlyLyric(IReadOnlyList<LyricLine> lines)
    {
        int han = 0;
        int kana = 0;
        foreach (LyricLine line in lines)
        {
            foreach (char c in line.Text)
            {
                if (c >= '\u3040' && c <= '\u30ff') kana++;
                else if (c >= '\u4e00' && c <= '\u9fff') han++;
            }
        }
        return han >= 20 && kana == 0;
    }

    /// <summary>True when the kana range appears in the text, i.e. it is a Japanese original.</summary>
    private static bool ContainsKanaText(string text)
    {
        foreach (char c in text)
        {
            if (c >= '\u3040' && c <= '\u30ff') return true;
        }
        return false;
    }

    /// <summary>True when the lyric contains kana, i.e. it is the Japanese original rather than a romanized or translated rendition.</summary>
    private static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if ((c >= '\u3040' && c <= '\u30ff') || (c >= '\u3400' && c <= '\u9fff') || (c >= '\uf900' && c <= '\ufaff')
                || (c >= '\uac00' && c <= '\ud7af')) return true;
        }
        return false;
    }

    private static bool IsRetriableStatus(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or IOException;

    private static string BuildCacheKey(string title, string artist) =>
        // Duration is deliberately not part of the key: SMTC reports it a moment after the title,
        // and keying on it would throw away a freshly cached result on the next tick.
        $"{title.Trim().ToLowerInvariant()}\n{(artist ?? string.Empty).Trim().ToLowerInvariant()}";

    // Called under _cacheGate. Keep the FIFO in sync when a source is rejected or refreshed.
    private bool RemoveCachedTrack(string key)
    {
        if (!_lyricsCache.Remove(key)) return false;
        for (int count = _cacheOrder.Count; count > 0; count--)
        {
            string current = _cacheOrder.Dequeue();
            if (current != key) _cacheOrder.Enqueue(current);
        }
        return true;
    }

    private void Remember(string key, LyricsResult lyrics)
    {
        bool added;
        lock (_cacheGate)
        {
            if (lyrics.Source is not null && _rejectedSources.TryGetValue(key, out var excluded)
                && excluded.Contains(lyrics.Source)) return;
            added = !_lyricsCache.ContainsKey(key);
            if (added) _cacheOrder.Enqueue(key);
            _lyricsCache[key] = lyrics;
            while (_cacheOrder.Count > MaxCacheEntries) _lyricsCache.Remove(_cacheOrder.Dequeue());
        }
        SaveCacheToDisk();
        if (added) CacheKeysChanged?.Invoke();
    }

    #region persistent cache

    /// <summary>Every lyric source that can answer a lookup; a track is suppressed once all are rejected.</summary>
    public static readonly string[] AllProviderNames = { "lrclib", "netease", "kugou", "kuwo", "lyricsovh" };

    /// <summary>Track key → sources the user marked as wrong for that track.</summary>
    private readonly Dictionary<string, HashSet<string>> _rejectedSources = new(StringComparer.Ordinal);

    private static string BlockedFilePath => Path.Combine(AppPaths.SettingsDirectory, "lyrics-blocked.json");

    private HashSet<string> GetRejectedSources(string cacheKey)
    {
        lock (_cacheGate)
            return _rejectedSources.TryGetValue(cacheKey, out HashSet<string>? sources)
                ? new HashSet<string>(sources, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>True when every source has been rejected for this track, so it should show nothing.</summary>
    private bool IsFullyRejected(string cacheKey) => GetRejectedSources(cacheKey).Count >= AllProviderNames.Length;

    private void LoadBlockedFromDisk()
    {
        try
        {
            if (!File.Exists(BlockedFilePath)) return;
            string text = File.ReadAllText(BlockedFilePath);
            if (string.IsNullOrWhiteSpace(text)) return;

            // Older files stored a plain array of track keys, meaning "suppress completely".
            if (text.TrimStart().StartsWith('['))
            {
                string[]? keys = JsonSerializer.Deserialize<string[]>(text);
                if (keys is null) return;
                lock (_cacheGate)
                {
                    foreach (string key in keys)
                    {
                        if (string.IsNullOrWhiteSpace(key)) continue;
                        _rejectedSources[key] = new HashSet<string>(AllProviderNames, StringComparer.Ordinal);
                    }
                }
                return;
            }

            Dictionary<string, string[]>? map = JsonSerializer.Deserialize<Dictionary<string, string[]>>(text);
            if (map is null) return;
            lock (_cacheGate)
            {
                foreach ((string key, string[] sources) in map)
                {
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    var saved = new HashSet<string>(sources ?? Array.Empty<string>(), StringComparer.Ordinal);
                    saved.IntersectWith(AllProviderNames);
                    if (saved.Count > 0) _rejectedSources[key] = saved;
                }
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockedLoad");
        }
    }

    /// <summary>
    /// Marks one source as wrong for a track, so the next lookup uses the following source instead.
    /// Returns true when that was the last remaining source (the track now shows no lyrics at all).
    /// </summary>
    public bool BlockSource(string title, string artist, string? source)
    {
        string key = BuildCacheKey(CleanMetadata(title), CleanMetadata(artist));
        string victim = string.IsNullOrWhiteSpace(source) ? "unknown" : source!;

        bool exhausted, removed;
        lock (_cacheGate)
        {
            if (!_rejectedSources.TryGetValue(key, out HashSet<string>? sources))
            {
                sources = new HashSet<string>(StringComparer.Ordinal);
                _rejectedSources[key] = sources;
            }
            sources.Add(victim);
            exhausted = sources.Count >= AllProviderNames.Length;
            // Drop the stored answer so the next lookup really asks the remaining sources.
            removed = RemoveCachedTrack(key);
        }

        SaveBlockedToDisk();
        SaveCacheToDisk();
        if (removed) CacheKeysChanged?.Invoke();
        CrashLog.WriteNote("LyricsBlocked", $"rejected {victim} for {title} | {artist} | exhausted={exhausted}");
        return exhausted;
    }

    /// <summary>Tracks that are completely suppressed (every source rejected), for the settings list.</summary>
    public IReadOnlyList<string> GetSuppressedTracks()
    {
        lock (_cacheGate)
            return _rejectedSources
                .Where(pair => pair.Value.Count >= AllProviderNames.Length)
                .Select(pair => pair.Key)
                .ToList();
    }

    /// <summary>All tracked keys with their rejected sources, for the settings list.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetRejectedMap()
    {
        lock (_cacheGate)
            return _rejectedSources.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.OrderBy(name => name, StringComparer.Ordinal).ToList(),
                StringComparer.Ordinal);
    }

    /// <summary>Restores normal lookups for one track (key is "title\nartist", as shown in the list).</summary>
    public void UnblockTrack(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        bool removed;
        lock (_cacheGate) removed = _rejectedSources.Remove(key);
        if (!removed) return;
        SaveBlockedToDisk();
        SaveCacheToDisk();
        CrashLog.WriteNote("LyricsBlocked", $"restored {key.Replace('\n', '|')}");
    }

    /// <summary>Restores normal lookups for every marked track.</summary>
    public void ClearBlocked()
    {
        lock (_cacheGate) _rejectedSources.Clear();
        SaveBlockedToDisk();
        CrashLog.WriteNote("LyricsBlocked", "cleared");
    }

    private void SaveBlockedToDisk()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SettingsDirectory);
            Dictionary<string, string[]> snapshot;
            lock (_cacheGate)
                snapshot = _rejectedSources.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.ToArray(),
                    StringComparer.Ordinal);
            File.WriteAllText(BlockedFilePath, JsonSerializer.Serialize(snapshot));
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "Lyrics:BlockedSave");
        }
    }

    private void LoadCacheFromDisk()
    {
        lock (_cacheGate)
        {
            try
            {
                if (!File.Exists(CacheFilePath)) return;
                using var input = File.OpenRead(CacheFilePath);
                var entries = JsonSerializer.Deserialize<List<CachedLyrics>>(input, CacheJsonOptions);
                if (entries is null) return;

                var policies = new Dictionary<string, string>();
                // Oldest first so the eviction order below matches the original usage order.
                foreach (CachedLyrics entry in entries.OfType<CachedLyrics>().OrderBy(entry => entry.UsedAt))
                {
                    if (entry.Schema < 5 || (entry.Source != null && !AllProviderNames.Contains(entry.Source))) continue;
                    if (entry.MatchPolicy is string policy)
                    {
                        int split = policy.IndexOf(':');
                        if (split > 0)
                        {
                            string prefix = policy[..split];
                            if (!policies.TryGetValue(prefix, out var order))
                                policies[prefix] = order = string.Join('|', Order(prefix));
                            entry.MatchPolicy = order + policy[split..];
                        }
                    }
                    if (string.IsNullOrWhiteSpace(entry.Key) || entry.Lines is null || entry.Lines.Count == 0) continue;
                    if (_lyricsCache.ContainsKey(entry.Key)) continue;
                    var lines = entry.Lines
                        .Where(line => line is not null && !string.IsNullOrWhiteSpace(line.Text)
                            && double.IsFinite(line.Start) && line.Start >= 0 && line.Start <= TimeSpan.FromDays(1).TotalSeconds)
                        .Select(line => new LyricLine(TimeSpan.FromSeconds(line.Start), line.Text, Useful(line.Text,line.Translation) ? line.Translation : null))
                        .OrderBy(line => line.Start)
                        .ToList();
                    // Old cache files may still hold credit-only payloads; they are not lyrics.
                    lines = CollapseBilingual(WithoutCreditLines(lines));
                    if (lines.Count == 0) continue;
                    if (_rejectedSources.TryGetValue(entry.Key, out var excluded)
                        && (entry.Source is null || excluded.Contains(entry.Source))) continue;
                    _lyricsCache[entry.Key] = new LyricsResult(entry.Title, entry.Artist, lines, IsPlaceholderLyric(lines),
                        entry.Source, entry.MatchPolicy, entry.TranslationSource);
                    _cacheOrder.Enqueue(entry.Key);
                }

                while (_cacheOrder.Count > MaxCacheEntries)
                    _lyricsCache.Remove(_cacheOrder.Dequeue());
            }
            catch (Exception ex)
            {
                CrashLog.Write(ex, "Lyrics:CacheLoad");
            }
        }
    }

    /// <summary>
    /// Drops every cached lyric (memory and lyrics-cache.json) so a wrong hit — for example a
    /// localized title that was matched to an instrumental edition — can be resolved again.
    /// </summary>
    public void ClearCache()
    {
        bool changed;
        lock (_writeGate)
        {
            lock (_cacheGate)
            {
                _cacheDirty = false;
                _translations.Clear();
                changed = _lyricsCache.Count > 0;
                _lyricsCache.Clear();
                _cacheOrder.Clear();
            }
            try { File.Delete(CacheFilePath); }
            catch (Exception ex) { CrashLog.Write(ex, "Lyrics:CacheClear"); }
        }
        if (changed) CacheKeysChanged?.Invoke();
    }

    internal (int Total, int Matched) CacheCounts(IReadOnlySet<string> keys)
    {
        lock (_cacheGate)
        {
            int matched = keys.Count < _lyricsCache.Count
                ? keys.Count(_lyricsCache.ContainsKey) : _lyricsCache.Keys.Count(keys.Contains);
            return (_lyricsCache.Count, matched);
        }
    }

    /// <summary>Snapshot of the cached track keys (title/artist, lower-cased) for the playlist cache manager.</summary>
    public IReadOnlyList<string> GetCachedKeys()
    {
        lock (_cacheGate) return _lyricsCache.Keys.ToList();
    }

    /// <summary>Cache key for a track, so callers can tell whether its lyric is already stored.</summary>
    public static string CacheKeyFor(string title, string artist) => BuildCacheKey(CleanMetadata(title), CleanMetadata(artist));

    /// <summary>
    /// Drops every cached lyric whose key is not in <paramref name="keepKeys"/>. Used to prune the
    /// offline cache down to the current playlist. Returns how many entries were removed.
    /// </summary>
    public int RemoveCachedKeysExcept(ISet<string> keepKeys)
    {
        int removed = 0;
        lock (_cacheGate)
        {
            foreach (string key in _lyricsCache.Keys.ToList())
            {
                if (keepKeys.Contains(key)) continue;
                _lyricsCache.Remove(key);
                removed++;
            }

            if (removed > 0)
            {
                string[] retained = _cacheOrder.Where(key => _lyricsCache.ContainsKey(key)).ToArray();
                _cacheOrder.Clear();
                foreach (string key in retained) _cacheOrder.Enqueue(key);
            }
        }

        if (removed > 0)
        {
            CrashLog.WriteNote("LyricsCache", $"pruned {removed} entries");
            SaveCacheToDisk();
            CacheKeysChanged?.Invoke();
        }
        return removed;
    }

    private void SaveCacheToDisk()
    {
        lock (_cacheGate)
        {
            _cacheDirty = true;
            _saveTimer.Change(500, Timeout.Infinite);
        }
    }

    // Serialize writes and clears. A delayed write must never resurrect a cleared cache.
    public void FlushCache()
    {
        lock (_writeGate)
        {
            try
            {
                List<(string Key, LyricsResult Value)> snapshot;
                lock (_cacheGate)
                {
                    if (!_cacheDirty) return;
                    snapshot = _cacheOrder.Select(key => (key, _lyricsCache[key])).ToList();
                    _cacheDirty = false;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var entries = snapshot.Select((item, index) => new CachedLyrics
                {
                    Key = item.Key,
                    Title = item.Value.Title,
                    Artist = item.Value.Artist,
                    Source = item.Value.Source,
                    MatchPolicy = item.Value.MatchPolicy, TranslationSource = item.Value.TranslationSource,
                    UsedAt = now + index,
                    Lines = item.Value.Lines.Select(line => new CachedLine
                    {
                        Start = line.Start.TotalSeconds, Text = line.Text, Translation = line.Translation
                    }).ToList()
                });
                Directory.CreateDirectory(AppPaths.SettingsDirectory);
                string temporary = CacheFilePath + ".tmp";
                using (var file = File.Create(temporary))
                    JsonSerializer.Serialize(file, entries, CacheJsonOptions);
                File.Move(temporary, CacheFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                lock (_cacheGate) _cacheDirty = true;
                CrashLog.Write(ex, "Lyrics:CacheSave");
            }
        }
    }

    private sealed class CachedLyrics
    {
        /// <summary>
        /// Bumped when the matching rules change, so old (possibly wrong) hits are dropped.
        /// 3 = localized-title replacements must cross scripts.
        /// 4 = titles match by exact/prefix only, and NetEase searches the lead credit of a billing
        ///     artist string (drops the stale "Thriller → Beat It mashup" hits).
        /// </summary>
        public int Schema { get; set; } = 5;
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Artist { get; set; } = string.Empty;
        public string? Source { get; set; }
        public string? MatchPolicy { get; set; }
        public string? TranslationSource { get; set; }
        public long UsedAt { get; set; }
        public List<CachedLine> Lines { get; set; } = new();
    }

    private sealed class CachedLine
    {
        public double Start { get; set; }
        public string Text { get; set; } = string.Empty;
        public string? Translation { get; set; }
    }

    #endregion

    #endregion

    #region provider payloads

    private sealed class LrcLibResponse
    {
        [JsonPropertyName("albumName")] public string? AlbumName { get; set; }
        [JsonPropertyName("trackName")] public string? TrackName { get; set; }
        [JsonPropertyName("artistName")] public string? ArtistName { get; set; }
        [JsonPropertyName("duration")] public double? Duration { get; set; }
        [JsonPropertyName("instrumental")] public bool Instrumental { get; set; }
        [JsonPropertyName("syncedLyrics")] public string? SyncedLyrics { get; set; }
        [JsonPropertyName("plainLyrics")] public string? PlainLyrics { get; set; }
        [JsonIgnore] public string? TranslationLyrics { get; set; }
        /// <summary>Title of the catalogue entry that produced this lyric, for the result log.</summary>
        [JsonIgnore] public string? SourceTitle { get; set; }
        /// <summary>Artist of the catalogue entry that produced this lyric, for the result log.</summary>
        [JsonIgnore] public string? SourceArtist { get; set; }
        /// <summary>NetEase's word-level lyric (yrc): per-word timings that allow sentence splitting.</summary>
    }

    private sealed class ItunesSearchResponse
    {
        [JsonPropertyName("resultCount")] public int ResultCount { get; set; }
        [JsonPropertyName("results")] public List<ItunesTrack>? Results { get; set; }
    }

    private sealed class ItunesTrack
    {
        [JsonPropertyName("wrapperType")] public string? WrapperType { get; set; }
        [JsonPropertyName("kind")] public string? Kind { get; set; }
        [JsonPropertyName("trackId")] public long TrackId { get; set; }
        [JsonPropertyName("collectionId")] public long CollectionId { get; set; }
        [JsonPropertyName("trackName")] public string? TrackName { get; set; }
        [JsonPropertyName("artistName")] public string? ArtistName { get; set; }
        [JsonPropertyName("collectionName")] public string? CollectionName { get; set; }
        [JsonPropertyName("trackNumber")] public int TrackNumber { get; set; }
        [JsonPropertyName("discNumber")] public int DiscNumber { get; set; }
        [JsonPropertyName("trackTimeMillis")] public double? TrackTimeMillis { get; set; }
    }

    private sealed class LyricsOvhResponse
    {
        [JsonPropertyName("lyrics")] public string? Lyrics { get; set; }
    }

    private sealed class NeteaseSearchResponse
    {
        [JsonPropertyName("code")] public int Code { get; set; }
        [JsonPropertyName("result")] public NeteaseSearchResult? Result { get; set; }
    }
    private sealed class NeteaseSearchResult { [JsonPropertyName("songs")] public List<NeteaseSong>? Songs { get; set; } }
    private sealed class NeteaseSong
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("duration")] public double? Duration { get; set; }
        [JsonPropertyName("dt")] public double? Dt { get; set; }
        [JsonPropertyName("alias")] public string[]? Alias { get; set; }
        [JsonPropertyName("tns")] public string[]? Translations { get; set; }
        [JsonPropertyName("transNames")] public string[]? TransNames { get; set; }
        [JsonPropertyName("album")] public NeteaseAlbum? Album { get; set; }
        [JsonPropertyName("al")] public NeteaseAlbum? Al { get; set; }
        public string? AlbumName => (Album ?? Al)?.Name;
        [JsonPropertyName("artists")] public List<NeteaseArtist>? Artists { get; set; }
        [JsonPropertyName("ar")] public List<NeteaseArtist>? Ar { get; set; }
        public double? LengthMs => Duration ?? Dt;
        public List<NeteaseArtist>? ArtistList => Artists ?? Ar;
    }
    private sealed class NeteaseAlbum { [JsonPropertyName("name")] public string? Name { get; set; } }
    private sealed class NeteaseArtist { [JsonPropertyName("name")] public string? Name { get; set; } }
    private sealed class NeteaseLyricsResponse { [JsonPropertyName("lrc")] public NeteaseLrc? Lrc { get; set; } [JsonPropertyName("tlyric")] public NeteaseLrc? Tlyric { get; set; } }
    private sealed class NeteaseLrc { [JsonPropertyName("lyric")] public string? Lyric { get; set; } }

    #endregion
}
