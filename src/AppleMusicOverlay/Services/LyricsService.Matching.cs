using System.Text.RegularExpressions;

namespace AppleMusicOverlay.Services;

public sealed partial class LyricsService
{
    internal static string[] Order(string? value) => (value ?? "").Split('|')
        .Where(AllProviderNames.Contains).Concat(AllProviderNames).Distinct().ToArray();

    internal static string DisplayName(string? source) => source switch
    {
        "netease" => "网易云音乐", "lrclib" => "LRCLIB", "kuwo" => "酷我",
        "kugou" => "酷狗", "lyricsovh" => "lyrics.ovh", _ => source ?? "本地缓存"
    };

    internal static (string Artist, string Album) Billing(string artist, string? album)
    {
        // Windows Apple Music often puts "Artist — Album" in the artist field.
        string[] parts = Regex.Split(CleanMetadata(artist), @"\s+[—–]\s+");
        return (parts[0], string.IsNullOrWhiteSpace(album) && parts.Length > 1
            ? string.Join(" — ", parts.Skip(1)) : CleanMetadata(album));
    }

    private static string Canonical(string? text) =>
        CleanMetadata(text).Normalize(System.Text.NormalizationForm.FormKC);

    private static readonly Regex Feature = new(
        @"(?i)\s*[(\[]?\b(?:feat\.?|ft\.?|featuring)\s+([^()\[\]]+?)(?:[)\]]|(?=\s+[-–—]\s+|\s*[(\[]|$))");
    private static string SongName(string? value) =>
        NormalizeKeepingBrackets(Feature.Replace(Canonical(value), ""));

    private static bool TitleMatches(string title, string? candidate)
    {
        var key = SongName(title);
        if (key.Length == 0 || key != SongName(candidate)) return false;
        string guest = ArtistName(Feature.Match(Canonical(title)).Groups[1].Value);
        string other = ArtistName(Feature.Match(Canonical(candidate)).Groups[1].Value);
        return guest.Length == 0 || other.Length == 0 || guest == other;
    }

    private static string ArtistName(string? value) => NormalizeKeepingBrackets(
        Regex.Replace(Canonical(value), @"(?i)^the\s+", "")) switch
        {
            "kasaneteto" or "重音teto" => "重音テト",
            "sasukeharaguchi" or "haraguchisasuke" => "原口沙輔",
            "hatsunemiku" => "初音ミク",
            "togenashitogeari" => "トゲナシトゲアリ",
            var name => name
        };

    private static bool ArtistMatches(string? expected, string? actual)
    {
        string a = ArtistName(expected), b = ArtistName(actual);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;
        static string[] Credits(string? text) => Regex.Split(Canonical(text),
            @"(?i)\s*(?:,|、|;|(?<!\b[A-Z]{2})/|\s+&\s+|\s+feat\.?\s+|\s+ft\.?\s+|\s+×\s+)\s*")
            .Select(ArtistName).Where(n => n.Length > 0).ToArray();
        var left = Credits(expected);
        var right = Credits(actual);
        return left.FirstOrDefault() == b || right.FirstOrDefault() == a ||
            left.Intersect(right).Take(2).Count() == 2;
    }

    internal static bool Instrumental(string title) => Regex.IsMatch(title,
        @"(?i)(?:\b(?:instrumental|karaoke|off[\s-]?vocal|backing track|no vocals?|minus one)\b|伴奏|纯音乐|純音樂|カラオケ|インストゥルメンタル|[(（\[]inst\.?[)）\]])");

    internal static bool SameCandidate(string title, string artist, string? candidateTitle, string? candidateArtist,
        double? drift) => !Instrumental(title) && TitleMatches(title, candidateTitle) && ArtistMatches(artist, candidateArtist)
        && (drift == null || drift <= 2.5);

    private static string AlbumKey(string? name) => NormalizeKeepingBrackets(
        Regex.Replace(Canonical(name), @"(?i)\s+[-–—]\s+(single|ep)$", ""));

    internal static bool AlbumMatch(string? wanted, string? found) =>
        AlbumKey(wanted) is { Length: > 0 } key && key == AlbumKey(found);

    // The album can carry version information that is missing from the track title.
    private static readonly Regex Edition = new(
        @"(?i)(?:\b(?:live|remix|acoustic|karaoke|instrumental|demo|slowed|sped up|remaster(?:ed)?|radio edit)\b|现场版|演唱会|伴奏版|混音版|ライブ版)");

    internal static double? ScoreCandidate(string title, string artist, string? name, string? singer,
        double? difference, string? album = null, string? candidateAlbum = null)
    {
        if (!SameCandidate(title, artist, name, singer, difference)) return null;
        double score = difference ?? 3;
        if (ArtistName(artist) != ArtistName(singer)) score += .75;
        if (string.IsNullOrWhiteSpace(album) || string.IsNullOrWhiteSpace(candidateAlbum)) return score;
        if (AlbumMatch(album, candidateAlbum)) return score - 4;
        var requested = Canonical(title + " " + album);
        foreach (Match marker in Edition.Matches(Canonical(candidateAlbum)))
            if (!requested.Contains(marker.Value, StringComparison.OrdinalIgnoreCase)) return null;
        // Compilation and translated album names are ranking signals, not hard exclusions.
        return score + 2;
    }

    private static bool ExactResponse(LrcLibResponse? data, string title, string artist, string album, TimeSpan duration)
    {
        if (data == null || (data.SyncedLyrics != null && !HeaderMatches(title, artist, data.SyncedLyrics)) ||
            LooksRomanized(data.SyncedLyrics ?? data.PlainLyrics)) return false;
        double? drift = duration.TotalSeconds > 0 && data.Duration is > 0
            ? Math.Abs(data.Duration.Value - duration.TotalSeconds) : null;
        return ScoreCandidate(title, artist, data.TrackName, data.ArtistName, drift, album, data.AlbumName) != null;
    }

    internal static bool HeaderMatches(string title, string artist, string lrc)
    {
        foreach (Match tag in Regex.Matches(lrc, @"(?im)^[ \t]*\[(ti|ar):([^\]\r\n]+)\]"))
        {
            string value = tag.Groups[2].Value.Trim();
            if (value.Length == 0 || Regex.IsMatch(value, @"(?i)^(unknown( artist| title)?|various artists|未知(歌手|艺术家)?|佚名|n/a|null|-+)$")) continue;
            if (tag.Groups[1].Value.Equals("ti", StringComparison.OrdinalIgnoreCase))
            {
                if (!TitleMatches(title, value) && (Edition.IsMatch(value) || Instrumental(value) ||
                    !IsLocalizedPair(NormalizeForCompare(title), NormalizeForCompare(value)))) return false;
            }
            else if (!ArtistMatches(artist, value) && !IsLocalizedPair(NormalizeForCompare(artist), NormalizeForCompare(value))) return false;
        }
        return true;
    }

    // Only independent, timed transcripts vote. Repeated phrases and synthetic
    // timestamps assigned to plain text are not evidence for a recording.
    internal static LyricsResult ChooseTranscript(IReadOnlyList<(LyricsResult Hit, bool Timed)> hits)
    {
        if (hits.Count <= 1) return hits[0].Hit;
        var votes = new int[hits.Count];
        for (int i = 0; i < hits.Count; ++i)
        for (int j = i + 1; j < hits.Count; ++j)
        {
            var a = hits[i]; var b = hits[j];
            if (!a.Timed || !b.Timed || a.Hit.Source == b.Hit.Source) continue;
            var left = a.Hit.Lines; var right = b.Hit.Lines;
            var anchors = Anchors(left, right).Where(p =>
                Math.Abs((left[p.Base].Start - right[p.Donor].Start).TotalSeconds) <= 1.8).ToList();
            if (anchors.Count < 4 || anchors.Count < Math.Min(left.Count, right.Count) * .35 ||
                left[anchors[^1].Base].Start - left[anchors[0].Base].Start < TimeSpan.FromSeconds(12)) continue;
            var unique = anchors.Select(p => Fingerprint(left[p.Base].Text)).Distinct().ToArray();
            if (unique.Length < 4 || unique.Sum(s => s.Length) < 20) continue;
            votes[i]++;
            votes[j]++;
        }
        int max = votes.Max();
        if (max == 0) return hits[0].Hit;
        return hits[Array.IndexOf(votes, max)].Hit;
    }

    private static string Fingerprint(string? text) => NormalizeKeepingBrackets(Canonical(text));

    // Never prefer a phonetic transcript just because two mirrors carry it.
    private static bool NativeScript(string text) => Regex.IsMatch(text, @"[ぁ-ゖァ-ヺ가-힣]");
    private static bool Han(string text) => Regex.IsMatch(text, @"[一-鿿]");
    internal static bool LooksRomanized(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (Regex.IsMatch(raw, @"(?i)\b(?:romaji|rōmaji|romanized|romanization)\b|罗马音|羅馬音")) return true;
        if (NativeScript(raw) || Han(raw)) return false;
        var words = Regex.Matches(raw.ToLowerInvariant(), @"[a-z]+").Select(m => m.Value).ToList();
        if (words.Count < 14) return false;
        var particles = words.Where(w => w is "wa" or "ga" or "wo" or "ni" or "de" or "no" or "to" or "mo"
            or "ka" or "da" or "kara" or "kimi" or "boku" or "watashi" or "kono" or "sono" or "nai" or "tte" or "shita").ToList();
        return particles.Count >= 5 && particles.Distinct().Count() >= 4 &&
            particles.Count(w => w is "wa" or "wo" or "kimi" or "boku" or "watashi" or "kono" or "nai" or "tte" or "shita") >= 2 &&
            words.Count(w => "aeioun".Contains(w[^1])) >= words.Count * .78 &&
            words.Count(w => w is "the" or "you" or "and" or "my" or "your" or "of") < words.Count * .08;
    }

    internal static bool NeedsTranslations(LyricsResult lyrics) =>
        lyrics.Lines.Count(l => !string.IsNullOrWhiteSpace(l.Translation)) < lyrics.Lines.Count * .8;

    private static bool Useful(string original, string? translation)
    {
        if (string.IsNullOrWhiteSpace(translation) || Fingerprint(original) == Fingerprint(translation)) return false;
        if (NativeScript(original) && !Han(translation) &&
            (NativeScript(translation) || Regex.IsMatch(translation, "[a-zA-Z]"))) return false;
        return !Regex.IsMatch(translation, @"(?i)^(//+|[-…]+|暂无翻译|无翻译|romaji|罗马音)$");
    }
    // No text is copied on a timestamp alone. Exact, ordered lyric anchors avoid matching
    // unrelated chorus lines, extra credits, covers and remixes with a shifted timeline.
    internal static List<(int Base, int Donor)> Anchors(IReadOnlyList<LyricLine> primary, IReadOnlyList<LyricLine> donor)
    {
        var byText = donor.Select((line,i) => (Key: Fingerprint(line.Text), i))
            .Where(p => p.Key.Length >= 2).ToLookup(p => p.Key, p => p.i);
        var pairs = new List<(int Base, int Donor)>();
        int previous = -1;
        for (int i = 0; i < primary.Count; i++)
        {
            var key = Fingerprint(primary[i].Text);
            int best = -1;
            double closest = 4.0;
            foreach (int j in byText[key])
            {
                if (j <= previous) continue;
                double gap = Math.Abs((donor[j].Start - primary[i].Start).TotalSeconds);
                if (gap < closest) { best = j; closest = gap; }
            }
            if (best < 0) continue;
            pairs.Add((i,best));
            previous = best;
        }
        return pairs;
    }

    internal static bool SameWords(IReadOnlyList<LyricLine> primary, IReadOnlyList<LyricLine> donor)
    {
        var hits = Anchors(primary, donor);
        var unique = hits.Select(p => Fingerprint(primary[p.Base].Text)).Distinct().ToList();
        return unique.Count >= 3 && unique.Sum(k => k.Length) >= 16 &&
            hits.Count >= Math.Min(primary.Count, donor.Count) * .22;
    }

    internal static LyricsResult MergeTranslation(LyricsResult primary, LyricsResult donor)
    {
        if (!HasTranslations(donor) || !SameWords(primary.Lines, donor.Lines)) return primary;
        LyricLine[] lines = primary.Lines.ToArray();
        bool changed = false;
        var anchors = Anchors(lines, donor.Lines);
        foreach (var (i, j) in anchors)
        {
            var line = lines[i];
            string? translation = donor.Lines[j].Translation;
            if (!string.IsNullOrWhiteSpace(line.Translation) || !Useful(line.Text, translation)) continue;
            lines[i] = line with { Translation = translation };
            changed = true;
        }
        // A sentence is sometimes split in just one provider. Require the entire
        // sentence to match within the gap between two verified lines.
        for (int n = 1; n < anchors.Count; n++)
        {
            var before = anchors[n-1];
            var after = anchors[n];
            int i = before.Base + 1, j = before.Donor + 1;
            while (i < after.Base && j < after.Donor)
            {
                var a = lines[i];
                var b = donor.Lines[j];
                if (Math.Abs((a.Start - b.Start).TotalSeconds) >= 4) break;
                int x = i, y = j;
                string left = Fingerprint(a.Text), right = Fingerprint(b.Text);
                while (left.Length < right.Length && x+1 < after.Base && x-i < 2)
                    left += Fingerprint(lines[++x].Text);
                while (right.Length < left.Length && y+1 < after.Donor && y-j < 2)
                    right += Fingerprint(donor.Lines[++y].Text);
                if (left != right || left.Length < 2) break;
                var parts = donor.Lines.Skip(j).Take(y-j+1).ToArray();
                if (parts.All(l => Useful(l.Text, l.Translation)) &&
                    lines[i..(x+1)].All(l => string.IsNullOrWhiteSpace(l.Translation)))
                {
                    lines[i] = a with { Translation = string.Join(" ", parts.Select(l => l.Translation)) };
                    changed = true;
                }
                i = x + 1;
                j = y + 1;
            }
        }
        return changed ? primary with { Lines = lines, TranslationSource = donor.Source ?? "本地缓存" } : primary;
    }

    internal static List<LyricLine> CollapseBilingual(List<LyricLine> input)
    {
        var output = new List<LyricLine>();
        foreach (var group in input.GroupBy(l => l.Start))
        {
            var rows = group.ToArray();
            if (rows.Length == 1) { output.Add(rows[0]); continue; }
            var native = rows.FirstOrDefault(l => NativeScript(l.Text));
            var chinese = rows.FirstOrDefault(l => Han(l.Text) && !NativeScript(l.Text));
            if (native != null && rows.Any(l => !NativeScript(l.Text)))
                output.Add(native with { Translation = chinese?.Text ?? native.Translation });
            else if (rows.Length == 2 && !ContainsCjk(rows[0].Text) && chinese != null)
                output.Add(rows[0] with { Translation = chinese.Text });
            else output.AddRange(rows);
        }
        return output;
    }

    // Prior builds may have saved a translation under a shorter artist credit.
    // Never attach by song title alone. MergeTranslation also checks ordered text and timings.
    private LyricsResult RecoverTranslation(string key, LyricsResult result)
    {
        if (!NeedsTranslations(result)) return result;
        var parts = key.Split('\n');
        if (parts.Length != 2) return result;
        var rejected = GetRejectedSources(key);
        var lead = Billing(parts[1], "").Artist;
        LyricsResult[] related;
        lock (_cacheGate)
            related = _lyricsCache.Where(entry => entry.Key.StartsWith(parts[0] + "\n", StringComparison.Ordinal) &&
                entry.Value != result && HasTranslations(entry.Value) &&
                (entry.Value.Source == null ? rejected.Count == 0 : !rejected.Contains(entry.Value.Source)) &&
                ArtistMatches(lead, Billing(entry.Value.Artist, "").Artist))
                .Select(entry => entry.Value).Take(6).ToArray();
        foreach (var donor in related)
            result = MergeTranslation(result, donor);
        return result;
    }

    internal static string Policy(string? priority, string album, TimeSpan duration) =>
        string.Join('|', Order(priority)) + ":v3:" + NormalizeKeepingBrackets(album) + ":" + Math.Round(duration.TotalSeconds);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LyricsResult> _translations = new();
    private void KeepTranslation(string key, LyricsResult donor)
    {
        if (_translations.Count >= 64) _translations.Clear();
        _translations[key] = donor;
    }

    internal async Task<LyricsResult> SupplementAsync(PlaybackSnapshot song, LyricsResult primary,
        string priority, CancellationToken token)
    {
        if (!NeedsTranslations(primary) || primary.Placeholder) return primary;
        string key = CacheKeyFor(song.Title, song.Artist);
        var initial = primary;
        LyricsResult SaveSupplement(LyricsResult updated)
        {
            token.ThrowIfCancellationRequested();
            if (updated == initial) return updated;
            lock (_cacheGate)
            {
                if (!_lyricsCache.TryGetValue(key, out var current) || !ReferenceEquals(current, initial))
                    return updated;
                _lyricsCache[key] = updated;
            }
            SaveCacheToDisk();
            return updated;
        }
        var excluded = GetRejectedSources(key);
        if (_translations.TryGetValue(key, out var known) && !excluded.Contains(known.Source ?? ""))
        {
            var reused = MergeTranslation(primary, known);
            if (!NeedsTranslations(reused)) return SaveSupplement(reused);
            primary = reused;
        }
        var (artist,album) = Billing(song.Artist, song.Album);
        var candidates = BuildCandidates(song.Title, artist).ToList();
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(artist)) return primary;
        var order = Order(priority).Where(name => (name != primary.Source || name == "netease") && !excluded.Contains(name)
            && name != "lyricsovh").ToArray();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancel.CancelAfter(TimeSpan.FromSeconds(6));
        async Task<LyricsResult?> Donor(string name)
        {
            try
            {
                var ct = cancel.Token;
                var response = name switch
                {
                    "netease" => await TryNeteaseCandidatesAsync(candidates, album, song.Duration, true, ct),
                    "lrclib" => await TryLrclibCandidatesAsync(candidates, album, song.Duration, ct),
                    "kugou" => await TryKugouAsync(song.Title, artist, song.Duration, ct),
                    _ => await TryKuwoAsync(candidates, song.Duration, ct)
                };
                var parsed = TryBuild(song.Title, artist, song.Duration, response)?.Lyrics;
                return parsed == null ? null : parsed with { Source = name };
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) { CrashLog.Write(ex, "Translation provider"); return null; }
        }
        var tasks = order.Select(Donor).ToList();
        while (tasks.Count > 0)
        {
            var task = await Task.WhenAny(tasks);
            tasks.Remove(task);
            token.ThrowIfCancellationRequested();
            if (await task is not { } donor) continue;
            var merged = MergeTranslation(primary, donor);
            if (merged == primary) continue;
            KeepTranslation(key, donor);
            primary = merged;
            if (!NeedsTranslations(primary)) { cancel.Cancel(); break; }
        }
        return SaveSupplement(primary);
    }
}
