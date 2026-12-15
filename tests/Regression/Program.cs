using System.Diagnostics;
using System.Text.Json;
using AppleMusicOverlay.Models;
using AppleMusicOverlay.Services;

int passed = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine($"OK {++passed}: {label}");
}

try
{
    var storage = new OverlaySettingsService();
    File.WriteAllText(AppPaths.SettingsFilePath, """{"RecoveryWaitSeconds":17,"RecoverySongMethod":"Keyboard","OldKey":true}""");
    var settings = storage.Load();
    Check(settings.RecoveryDoubleClickMilliseconds == 120 && settings.RecoveryWaitSeconds == 17, "legacy settings");
    var draft = settings with { RecoveryDoubleClickMilliseconds = 205 };
    Check(settings != draft && settings.RecoveryDoubleClickMilliseconds == 120, "independent draft");
    storage.Save(draft);
    Check(storage.Load() == draft && draft.RecoverySongMethod == "Keyboard", "round trip");
    foreach (var (input, expected) in new[] { (-1, 50), (50, 50), (1000, 1000), (int.MaxValue, 1000) })
    {
        File.WriteAllText(AppPaths.SettingsFilePath, JsonSerializer.Serialize(new { RecoveryDoubleClickMilliseconds = input }));
        Check(storage.Load().RecoveryDoubleClickMilliseconds == expected, $"interval {input}");
    }

    int clicks = 0;
    await StartupPlaybackRecoveryService.SendClicksAsync(() => clicks++, null, default);
    Check(clicks == 1, "queue uses a single click");
    var watch = Stopwatch.StartNew();
    await StartupPlaybackRecoveryService.SendClicksAsync(() => clicks++, draft.RecoveryDoubleClickMilliseconds, default);
    Check(clicks == 3 && watch.ElapsedMilliseconds >= 185, $"double click ({watch.ElapsedMilliseconds} ms)");
    using var stop = new CancellationTokenSource();
    try
    {
        await StartupPlaybackRecoveryService.SendClicksAsync(() => { clicks++; stop.Cancel(); }, 500, stop.Token);
        throw new InvalidOperationException("cancellation ignored");
    }
    catch (OperationCanceledException) { Check(clicks == 4, "cancel before second click"); }
    var duplicate = KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Shift+Control+Left");
    Check(!duplicate.Success && draft.KeyboardNext == settings.KeyboardNext, "alias conflict preserves draft");
    Check(!KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Ctrl+BadKey").Success, "invalid binding");
    Check(KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "Ctrl+0").Success, "digit binding");
    Check(KeyboardHotkeyBindingManager.Apply(draft, AppAction.NextTrack, "").Success, "clear binding");

    string cache = Path.Combine(AppPaths.SettingsDirectory, "lyrics-cache.json");
    string key = LyricsService.CacheKeyFor("First  \u200Bsong", "Artist");
    Check(key == LyricsService.CacheKeyFor("first song", "Artist"), "metadata normalization");
    File.WriteAllText(cache, JsonSerializer.Serialize(new[]
    {
        new { Schema = 5, Key = key, Title = "First song", Artist = "Artist", Source = "lrclib",
            Lines = new[] { new { Start = 12, Text = "Second line" }, new { Start = 2, Text = "First line" } } },
        new { Schema = 5, Key = "other\nartist", Title = "Other", Artist = "Artist", Source = "kuwo",
            Lines = new[] { new { Start = 1, Text = "Some other lyrics" } } }
    }));
    var lyrics = new LyricsService(new());
    var playlist = new PlaylistCacheService(lyrics);
    var songs = await playlist.ScanAsync("First song - Artist\nFIRST  SONG | Artist");
    Check(songs.Count == 1 && lyrics.GetCachedKeys().Count == 2, "playlist de-duplication and cache loading");
    Check(playlist.Prune(songs) == 1, "prune only entries outside playlist");
    lyrics.FlushCache();
    var reloaded = new LyricsService(new());
    Check(reloaded.GetCachedKeys().SequenceEqual(new[] { key }), "prune survives immediate restart");
    var hit = await reloaded.GetLyricsAsync("First song", "Artist", null, TimeSpan.Zero);
    Check(hit.Lyrics?.Source == "lrclib" && hit.Lyrics.Lines[0].Text == "First line", "source and ordering survive restart");
    Check(!reloaded.BlockSource("First song", "Artist", "lrclib") && reloaded.GetCachedKeys().Count == 0, "reject one provider");
    reloaded.ClearCache();
    await Task.Delay(650);
    Check(!File.Exists(cache), "pending writes cannot resurrect cache");
    var rows = AppleMusicWindowService.ParseOutput("Song\tArtist\tAlbum\t1:02:03\r\nMissing fields\n");
    Check(rows.Count == 1 && rows[0].Seconds == 3723, "window scan parser");
    Check(LyricsService.Billing("Artist — Record - Single","") == ("Artist","Record - Single"), "SMTC artist + album suffix");
    Check(!LyricsService.SameCandidate("Song","One","Song","Someone",0)
        && !LyricsService.SameCandidate("Song","One","Song Again","One",0), "same title wrong artist or title prefix");
    foreach (var version in new[] {"Live", "Acoustic", "DJ Remix", "Speed Up", "2024 Remaster", "伴奏"})
        Check(!LyricsService.SameCandidate("Song","One",$"Song ({version})","One",0)
            && !LyricsService.SameCandidate($"Song ({version})","One","Song","One",0), $"reject version {version}");
    Check(LyricsService.Instrumental("Song (Off Vocal)") && LyricsService.Instrumental("歌（伴奏）")
        && !LyricsService.Instrumental("Song (Live)"), "instrumental titles");
    Check(LyricsService.Order("kuwo|kuwo|bad").Length == 5 &&
        LyricsService.Order("kuwo")[0]=="kuwo" && LyricsService.Order("")[0]=="lrclib","priority rules");
    var texts = new[] {"First sentence","Second sentence","Third sentence","Last sentence"};
    var raw = texts.Select((t,i) => new LyricLine(TimeSpan.FromSeconds(1 + i*5),t)).ToArray();
    var translated = raw.Select((l,i) => l with { Start = l.Start+TimeSpan.FromMilliseconds(500),Translation=$"译文{i}" }).ToArray();
    translated[2] = translated[2] with { Text = "Not the same" };
    var originalLyrics = new LyricsResult("Test","Singer",raw,false,"lrclib");
    var translationLyrics = new LyricsResult("Test","Singer",translated,false,"netease");
    var merged=LyricsService.MergeTranslation(originalLyrics,translationLyrics);
    Check(merged.Lines[2].Translation==null && merged.Lines[1].Translation=="译文1" &&
        merged.Lines[1].Start==raw[1].Start && merged.Source=="lrclib" && merged.TranslationSource=="netease",
        "translation aligns text and preserves source timing");
    Check(LyricsService.MergeTranslation(originalLyrics,translationLyrics with
        { Lines=translated.Select(l=>l with{Start=l.Start+TimeSpan.FromSeconds(10)}).ToList() }) == originalLyrics,
        "reject mismatched timeline");
    Check(LyricsService.AlbumMatch("Record - Single", "Ｒｅｃｏｒｄ"), "full-width and release suffix");
    Check(LyricsService.ScoreCandidate("Song","One","Song","One",1.1,"Record","Record") <
        LyricsService.ScoreCandidate("Song","One","Song","One",0,"Record","Collection"), "same album ranks above compilation");
    Check(LyricsService.ScoreCandidate("Song","One","Song","One",0,"Record","Live in Paris")==null,
        "exclude album-only live variant");
    Check(LyricsService.SameCandidate("ＡＢＣ","One","ABC","One",0), "width normalization");
    Check(LyricsService.HeaderMatches("Song","One","[ti:Song]\n[ar:One]\n[00:01]a") &&
        !LyricsService.HeaderMatches("Song","One","[ti:Song (Live)]\n[00:01]a") &&
        !LyricsService.HeaderMatches("Song","One","[ar:Other]\n[00:01]a"), "LRC metadata conflicts");
    var third=originalLyrics with { Source="kuwo", Lines=raw.Select(l=>l with { Start=l.Start+TimeSpan.FromMilliseconds(300) }).ToList() };
    var outlier=originalLyrics with { Source="kugou", Lines=raw.Select(l=>l with { Text="replacement"+l.Text }).ToList() };
    Check(LyricsService.ChooseTranscript([(outlier,true),(originalLyrics,true),(third,true)])==originalLyrics,
        "two independent time-aligned sources outweigh one outlier");
    Check(LyricsService.ChooseTranscript([(outlier,true),(originalLyrics,true),(third,false)])==outlier,
        "synthetic timelines do not vote");
    Check(LyricsService.ChooseTranscript([(third,true),(originalLyrics,true)])==third, "tie uses configured priority");
    var chorus=originalLyrics with { Lines=raw.Select(l=>l with {Text="Same repeated chorus"}).ToList() };
    Check(LyricsService.ChooseTranscript([(outlier,true),(chorus,true),(chorus with { Source="kuwo" },true)])==outlier,
        "repeated chorus cannot outvote another source");
    Check(!LyricsService.SameCandidate("Song (feat. Alex)","Artist","Song (feat. Ben)","Artist",0) &&
        LyricsService.SameCandidate("Song (feat. Alex)","Artist","Song ft. Alex","Artist",0), "featured artist comparison");
    Check(!LyricsService.SameCandidate("Song","Artist","Song feat. Alex - Live","Artist",0),
        "guest credit cannot erase version suffix");
    var fake = new FixtureHandler();
    var demo = new LyricsService(new SmtcMediaSessionService(), fake);
    var demoSong = new PlaybackSnapshot("Example","Artist — Example - Single","",default,TimeSpan.FromSeconds(210),true);
    Task<LyricsLookupResult> Lookup(string priority) => demo.GetLyricsAsync(demoSong.Title,demoSong.Artist,
        demoSong.Album,demoSong.Duration, wantTranslation:true, priority:priority);
    var pref = await Lookup("netease|lrclib");
    Check(pref.Lyrics?.Source=="netease", "custom priority beats LRCLIB");
    var pref2 = await Lookup("lrclib");
    Check(pref2.Lyrics?.Source=="lrclib", "priority change invalidates prior match");
    var supplemented=await demo.SupplementAsync(demoSong,pref2.Lyrics!,"",default);
    Check(supplemented.Source=="lrclib" && supplemented.Lines[0].Translation=="中文一", "secondary provider translation lookup");
    var quiet=await demo.GetLyricsAsync("Quiet","Artist","",TimeSpan.FromSeconds(210),priority:"");
    Check(quiet.Instrumental && quiet.Lyrics==null,"explicit instrumental response overrides weak candidates");
    var albumHit=await demo.GetLyricsAsync("AlbumTest","Artist","Original",TimeSpan.FromSeconds(210),priority:"");
    Check(albumHit.Lyrics?.Lines[0].Text=="Album recording", "search replaces wrong album direct hit");
    Check(LyricsService.LooksRomanized("boku wa kimi no sora ni hana ga saku kono yoru wa kimi no tame ni") &&
        !LyricsService.LooksRomanized("You and I are standing by the river and the stars are shining in the sky"),"romanization vs English");
    var mixed = LyricsService.CollapseBilingual([new(default,"sora"),new(default,"そら"),new(default,"天空")]);
    Check(mixed.Count==1 && mixed[0].Text=="そら" && mixed[0].Translation=="天空","same-time phonetic line excluded");
    var split = originalLyrics with { Lines=[raw[0],raw[1],raw[2] with {Text="Third"},new(TimeSpan.FromSeconds(12),"sentence"),raw[3]] };
    var donor = translationLyrics with { Lines=raw.Select((l,i)=>l with {Translation=$"译文{i}"}).ToArray() };
    Check(LyricsService.MergeTranslation(split,donor).Lines[2].Translation=="译文2","split sentence between anchors");
    Check(LyricsService.NeedsTranslations(merged) && LyricsService.MergeTranslation(merged,donor).Lines[2].Translation=="译文2","partial translations filled");
    const string credits="重音テト/原口沙輔/nezunami";
    Check(LyricsService.SameCandidate("Medicine",credits,"Medicine","Sasuke Haraguchi, Kasane Teto",0.4)
        && !LyricsService.SameCandidate("Medicine",credits,"Medicine","Unrelated",0)
        && !LyricsService.SameCandidate("Medicine",credits,"Medicine (Live)",credits,0),"multi-artist credits and edition checks");
    var medicine = await demo.GetLyricsAsync("Medicine",credits+" — Medicine","",TimeSpan.FromSeconds(118),wantTranslation:true,priority:"netease");
    Check(medicine.Lyrics?.Source=="netease" && medicine.Lyrics.Lines[0].Translation=="中文一","second translated album candidate with catalog alias");
    demo.FlushCache();
    var restart = new LyricsService(new());
    var again = await restart.GetLyricsAsync("Medicine",credits+" — Medicine","",TimeSpan.FromSeconds(118),wantTranslation:true,priority:"netease");
    Check(again.Lyrics?.Lines[0].Translation=="中文一","translated lookup after restart");
    Console.WriteLine($"Passed {passed} checks.");
}
finally
{
    Directory.Delete(AppPaths.SettingsDirectory, recursive: true);
}

namespace AppleMusicOverlay.Services
{
    // Test-only client. No network requests or access to the real settings directory.
    public sealed partial class LyricsService
    {
        internal LyricsService(SmtcMediaSessionService media, HttpMessageHandler handler) : this(media)
        {
            _client = new HttpClient(handler);
        }
    }
    internal sealed class FixtureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var url = request.RequestUri!;
            const string lrc="[00:01.00]First sentence\n[00:20.00]Second sentence\n[01:30.00]Third sentence\n[03:10.00]Last sentence";
            string name=url.Query.Contains("Quiet")?"Quiet":"Example";
            if(url.Query.Contains("AlbumTest")) name="AlbumTest";
            object payload=url.Host switch
            {
                "lrclib.net" when name=="AlbumTest" && url.AbsolutePath.EndsWith("/search") => new[]{
                    new {trackName=name, artistName="Artist",albumName="Original",duration=211,syncedLyrics=lrc.Replace("First sentence","Album recording")}},
                "lrclib.net" when name=="AlbumTest" => new {trackName=name,artistName="Artist",albumName="Collection",duration=210,syncedLyrics=lrc},
                "lrclib.net" => new {trackName=name,artistName="Artist",duration=210, syncedLyrics=lrc,instrumental=name=="Quiet"},
                "music.163.com" when url.Query.Contains("Medicine") => new { code=200,result=new {songs=new[]{81,82}.Select(id=>new {
                    id,name="仮の曲名",tns=new[]{"Medicine"},dt=118000,al=new {name="Medicine"},ar=new[]{new {name="Sasuke Haraguchi"},new {name="Kasane Teto"}}})}},
                "music.163.com" when url.Query.Contains("id=81&") => new {lrc=new {lyric=lrc.Replace("03:10","01:55")}},
                "music.163.com" when url.Query.Contains("id=82&") => new {lrc=new {lyric=lrc.Replace("03:10","01:55")},tlyric=new {lyric="[00:01.00]中文一\n[00:20.00]中文二\n[01:30.00]中文三\n[01:55.00]中文四"}},
                "music.163.com" when url.AbsolutePath.Contains("lyric") => new {lrc=new {lyric=lrc},tlyric=new {lyric="[00:01.00]中文一\n[00:20.00]中文二\n[01:30.00]中文三\n[03:10.00]中文四"}},
                "music.163.com" => new {code=200,result=new {songs=new[]{new {id=5,name,dt=210000,ar=new[]{new {name="Artist"}}}}}},
                _ => new {}
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content= new StringContent(JsonSerializer.Serialize(payload),System.Text.Encoding.UTF8,"application/json") });
        }
    }

    internal static class AppPaths
    {
        public static string SettingsDirectory { get; } = Directory.CreateTempSubdirectory("MusicFloatTests-").FullName;
        public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");
    }
}
