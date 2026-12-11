using System.Net;
using System.Text.Json;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;

internal static class LyricLookupTests
{
    private static readonly Track Machine = new("QQMusic.exe", "Machine (Chinese ver.)", "EXO-M (엑소엠)", "");
    private const string Lyric = "[00:01]Machine";
    private const string NetEasePath = "/api/search/get/web?type=1&limit=12&s=";

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    internal static void Run()
    {
        LocalLyrics();
        ArtistsAndTitles();
        LrclibRequests();
        NetEaseRequests();
        QqMusicRequests();
        AppleMusicCompatibility();
    }

    private static void LocalLyrics()
    {
        var root = Directory.CreateTempSubdirectory("WorldLyrics-local-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, Machine.Title + ".lrc"), "[00:01]First\r[00:02]Second");
            File.WriteAllText(Path.Combine(root.FullName, Machine.Title + ".zh.lrc"), "[00:01]一\r[00:02]二");
            using var library = new LyricLibrary(root.FullName, new FixtureHttp());
            Sheet Read(string path) => library.Find(Machine, 204, new Sources(path, false, false), default)
                .GetAwaiter().GetResult();
            Check(Read(root.FullName).Lines.SequenceEqual([new Line(1000, "First", "一"), new Line(2000, "Second", "二")]),
                "local CR-only lyrics and translation preserve each timestamp");
            string unc = $@"\\localhost\{root.FullName[0]}$" + root.FullName[2..];
            foreach (string path in new[] { unc, @"\\?\" + root.FullName, @"\\.\" + root.FullName })
                Check(Read(path).Lines.Length == 0, "local lookup rejects UNC and device paths: " + path);
        }
        finally { root.Delete(true); }
    }

    private static object Song(long id, string name, object artist, int seconds = 204) =>
        new { id, name, duration = seconds * 1000, artists = new[] { artist } };

    private static void ArtistsAndTitles()
    {
        bool Matches(string input, object artist, string? title = null)
        {
            var songs = JsonSerializer.SerializeToElement(new[] { Song(7, title ?? Machine.Title, artist) });
            return LyricLibrary.NetEaseCandidates(songs, Machine with { Artist = input }, 204).SequenceEqual([7L]);
        }
        foreach (string input in new[] { "A/B", "A / B", "A、B", "A, B", "A & B", "A Feat. B", "A (feat. B)", "A ft. B" })
            Check(Matches(input, new { name = "A" }) && Matches(input, new { name = "B" }) &&
                  !Matches(input, new { name = "AB" }), "whole artist tokens in " + input);
        foreach (string input in new[] { "EXO-M (엑소엠)", "EXO-M（엑소엠）", "EXO-M【엑소엠】", "EXO-M[엑소엠]" })
            Check(Matches(input, new { name = "EXO-M" }) && Matches(input, new { name = "엑소엠" }),
                  "artist and translated alias in " + input);
        Check(Matches("엑소엠", new { name = "other", alias = new[] { "EXO-M", "엑소엠" } }) &&
              Matches("EXO-M", new { name = "other", trans = "EXO-M" }) &&
              Matches("B", new { name = "other", alias = "A / B" }) &&
              Matches("B", new { name = "other", trans = new[] { "A", "B" } }) &&
              Matches("엑소엠", new { name = "EXO-M (엑소엠)" }), "NetEase name, alias and trans");
        Check(Matches("A (B【C】) / D", new { name = "C" }) && Matches("A (B【C】) / D", new { name = "B" }) &&
              Matches("A (B【C】) / D", new { name = "D" }), "nested bracket aliases and second artist");
        Check(!Matches("A (B", new { name = "B" }) && Matches("A (B", new { name = "A (B" }),
              "unfinished annotation stays literal");
        Check(!Matches("()【】[]（）", new { name = "" }) && Matches("(엑소엠)", new { name = "엑소엠" }) &&
              Matches("", new { name = "EXO-M" }), "empty artist, empty groups and alias-only artist");
        string deep = "A" + new string('(', 255) + "B" + new string(')', 255);
        Check(deep.Length == 512 && Matches(deep, new { name = "B" }) &&
              Matches(new string('歌', 512), new { name = new string('歌', 512) }) &&
              !Matches(new string('(', 512), new { name = "unrelated" }), "512 UTF-16 units and 255 nested groups");

        var fixture = JsonSerializer.SerializeToElement(new[] {
            Song(1, "Machine (Korean Ver.)", new { name = "EXO-M" }),
            Song(2, "Machine", new { name = "EXO-M" }),
            Song(3, "Machine (Live)", new { name = "EXO-M" }),
            Song(25779047, "MACHINE (Chinese Ver.)", new { name = "EXO-M" }),
            Song(4, Machine.Title, new { name = "EXO-M" }, 220) });
        Check(LyricLibrary.NetEaseCandidates(fixture, Machine, 204).SequenceEqual([25779047L]),
              "only the Chinese recording at the allowed duration");
        var translated = Machine with { Title = "Machine（机器）" };
        var titles = JsonSerializer.SerializeToElement(new[] { Song(1, "Machine", new { name = "EXO-M" }),
            Song(2, translated.Title, new { name = "EXO-M" }), Song(3, "Machine (Korean Ver.)", new { name = "EXO-M" }) });
        Check(LyricLibrary.NetEaseCandidates(titles, translated, 204).SequenceEqual([2L, 1L]),
              "full translated title wins within strict window");

        var believer = new Track("Tencent.QQMusic", "Believer (Live|典藏)", "Grace Kinstler", "歌手2025 第4期");
        var liveCandidates = JsonSerializer.SerializeToElement(new[] {
            Song(10, "Believer", new { name = "Grace Kinstler" }, 206),
            Song(11, "Believer (Remix)", new { name = "Grace Kinstler" }, 206),
            Song(12, "Believer (Live)", new { name = "Grace Kinstler" }, 206),
            Song(13, "Believer (live │ 典藏)", new { name = "Grace Kinstler" }, 206),
            Song(14, "Believer [Live版]", new { name = "Grace Kinstler" }, 206),
            Song(15, "Believer (Live|典藏)", new { name = "Grace Kinstler" }, 206) });
        Check(LyricLibrary.NetEaseCandidates(liveCandidates, believer, 206).SequenceEqual([15L, 12L, 13L, 14L]),
              "QQ Music Live|典藏 matches normalized live variants while still rejecting bare studio and remix");
        Check(LyricLibrary.CompatibleTitle("晴天 (臻品母带)", "晴天") &&
              LyricLibrary.CompatibleTitle("晴天 (典藏|全景声)", "晴天 (Hi-Res)") &&
              !LyricLibrary.CompatibleTitle("晴天 (Live|臻品母带)", "晴天"),
              "pure audio-edition tags strip cleanly without weakening live/version guards");
        Check(LyricLibrary.CompatibleTitle("Song (Clean)", "Song") &&
              LyricLibrary.CompatibleTitle("Song (Explicit)", "Song") &&
              !LyricLibrary.CompatibleTitle("Song (Clean)", "Song (Explicit)"), "clean and explicit editions stay distinct");
        Check(LyricLibrary.CompatibleTitle("Song - 2011 Remaster", "Song") &&
              !LyricLibrary.CompatibleTitle("Song (feat. Guest - Live)", "Song"), "dash remaster and featured live version");
        string oversized = new('a', 513);
        Check(!LyricLibrary.CompatibleTitle(oversized, oversized), "exact titles over 512 units are rejected");
        Console.WriteLine("PASS  Artist separators, nested aliases, alias/trans, blank and 512-unit metadata, version and duration guards");
    }

    private sealed class FixtureHttp(params string[] responses) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            Check(Paths.Count <= responses.Length, "unexpected HTTP request " + Paths[^1]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responses[Paths.Count - 1]) });
        }
    }

    private static Sheet Find(Track track, bool lrclib, FixtureHttp http)
    {
        var root = Directory.CreateTempSubdirectory("WorldLyrics-lookup-");
        try
        {
            using var library = new LyricLibrary(root.FullName, http);
            return library.Find(track, 204, new Sources(root.FullName, lrclib, !lrclib), default).GetAwaiter().GetResult();
        }
        finally { root.Delete(true); }
    }

    private static object LrSong(string title, string artist, string lyrics = Lyric) =>
        new { trackName = title, artistName = artist, duration = 204, syncedLyrics = lyrics };
    private static string LrResults(params object[] songs) => JsonSerializer.Serialize(songs);
    private static string NeResults(params object[] songs) => JsonSerializer.Serialize(new { result = new { songs } });

    private static void LrclibRequests()
    {
        string Query(string title, string artist) =>
            "track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist);
        string raw = Query(Machine.Title, Machine.Artist);
        string clean = Query(Machine.Title, "EXO-M");
        string chinese = LrResults(LrSong("MACHINE (Chinese Ver.)", "EXO-M"));
        var http = new FixtureHttp("[]", chinese);
        Check(Find(Machine, true, http).Lines.Single().Original == "Machine" &&
              http.Paths.SequenceEqual(["/api/search?" + raw, "/api/search?" + clean]),
              "QQ Music hits cleaned LRCLIB full title before any base query");

        var album = Machine with { Album = "专辑 & #1" };
        object[] wrong = [LrSong("Machine", "EXO-M", "wrong"), LrSong("Machine (Korean Ver.)", "EXO-M", "wrong")];
        http = new FixtureHttp("{}", "[]", "[]", LrResults([.. wrong, LrSong("Machine (Chinese Ver.)", "EXO-M")]));
        Check(Find(album, true, http).Lines.Single().Original == "Machine" &&
              http.Paths.SequenceEqual(["/api/get?" + raw + "&album_name=" + Uri.EscapeDataString(album.Album) + "&duration=204",
                  "/api/search?" + raw, "/api/search?" + clean, "/api/search?" + Query("Machine", "EXO-M")]),
              "original exact/get, full/raw, full/clean, base/clean; same-duration wrong versions rejected");
        http = new FixtureHttp(JsonSerializer.Serialize(LrSong(album.Title, album.Artist)));
        Check(Find(album, true, http).Lines.Length == 1 && http.Paths.Count == 1, "exact LRCLIB hit stops immediately");
        http = new FixtureHttp("[]", LrResults(LrSong("Q & A?", "A#B")));
        var translated = Machine with { Title = "Q & A?（问答）", Artist = "A#B" };
        Check(Find(translated, true, http).Lines.Length == 1 &&
              http.Paths.SequenceEqual(["/api/search?" + Query(translated.Title, "A#B"), "/api/search?" + Query("Q & A?", "A#B")]),
              "equivalent full query skipped, translated base title and reserved characters encoded");
        string longBase = new('歌', 509);
        var longTitle = Machine with { Title = longBase + "（译）", Artist = "A" };
        http = new FixtureHttp("[]", LrResults(LrSong(longBase, "A")));
        Check(longTitle.Title.Length == 512 && Find(longTitle, true, http).Lines.Length == 1 &&
              http.Paths.SequenceEqual(["/api/search?" + Query(longTitle.Title, "A"), "/api/search?" + Query(longBase, "A")]),
              "512-unit title and UTF-8 encoded base fallback");
        http = new FixtureHttp();
        Check(Find(Machine with { Title = " " }, true, http).Lines.Length == 0 && http.Paths.Count == 0, "blank title makes no request");
        Console.WriteLine("PASS  LRCLIB exact and cleaned QQ Music lookup, encoded fallback order, version filtering and four-request limit");
    }

    private static void NetEaseRequests()
    {
        string Query(string title, string artist) => NetEasePath + Uri.EscapeDataString(title + " " + artist);
        const string lyricPath = "/api/song/lyric?id=";
        string result = NeResults(Song(1, "Machine (Korean Ver.)", new { name = "EXO-M" }),
            Song(25779047, "MACHINE (Chinese Ver.)", new { name = "EXO-M" }));
        var http = new FixtureHttp(result, JsonSerializer.Serialize(new { lrc = new { lyric = Lyric } }));
        Check(Find(Machine, false, http).Lines.Single().Original == "Machine" &&
              http.Paths.SequenceEqual([Query(Machine.Title, Machine.Artist), lyricPath + "25779047&lv=-1&tv=-1"]),
              "raw QQ Music query finds 25779047 with no fallback search");
        http = new FixtureHttp(NeResults(Song(1, Machine.Title, new { name = "EXO-M" }),
                Song(2, Machine.Title, new { name = "EXO-M" })),
            JsonSerializer.Serialize(new { lrc = new { lyric = "Untimed text" } }),
            JsonSerializer.Serialize(new { lrc = new { lyric = Lyric } }));
        Check(Find(Machine, false, http).Lines.Single().Original == "Machine" &&
              http.Paths.SequenceEqual([Query(Machine.Title, Machine.Artist), lyricPath + "1&lv=-1&tv=-1", lyricPath + "2&lv=-1&tv=-1"]),
              "NetEase skips an untimed first candidate and returns the next timed lyric");

        var track = Machine with { Title = "Q & A? (Chinese ver.)", Artist = "A#B（译名）" };
        var songs = Enumerable.Range(1, 13).Select(i => Song(i, track.Title, new { name = "A#B" })).ToArray();
        http = new FixtureHttp([NeResults(), NeResults(), NeResults(songs), .. Enumerable.Repeat("{}", 12)]);
        List<string> expected = [Query(track.Title, track.Artist), Query(track.Title, "A#B"), Query("Q & A?", "A#B")];
        expected.AddRange(Enumerable.Range(1, 12).Select(i => lyricPath + i + "&lv=-1&tv=-1"));
        Check(Find(track, false, http).Lines.Length == 0 && http.Paths.SequenceEqual(expected),
              "three encoded searches and twelve lyric requests even when service returns thirteen rows");
        http = new FixtureHttp(NeResults(Song(4, Machine.Title, new { name = "EXO-M" }),
            Song(4, Machine.Title, new { name = "EXO-M" })), "{}");
        Check(Find(Machine, false, http).Lines.Length == 0 && http.Paths.Count == 2,
              "candidate with no lyrics stops fallback, duplicate ID fetched once");
        http = new FixtureHttp(NeResults());
        Check(Find(Machine with { Artist = "【】" }, false, http).Lines.Length == 0 && http.Paths.Count == 1,
              "empty primary artist never widens to an artist-free fallback");
        Console.WriteLine("PASS  NetEase QQ Music ID, encoded fallback order, duplicate IDs and fifteen-request limit");
    }

    private static void QqMusicRequests()
    {
        static string B64(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        static string QqSearch(params object[] list) =>
            JsonSerializer.Serialize(new { req = new { data = new { body = new { song = new { list } } } } });
        static object QqSong(string mid, string title, string artist, int interval = 206) =>
            new { mid, name = "Believer", title, interval, singer = new[] { new { name = artist } } };

        var believer = new Track("Tencent.QQMusic", "Believer (Live|典藏)", "Grace Kinstler", "歌手2025 第4期");
        string lrc = "[00:01.00]First things first\n[00:03.50]I'mma say all the words";
        string trans = "[00:01.00]//\n[00:03.50]我要把心里话全说出来";
        var http = new FixtureHttp(
            QqSearch(
                QqSong("bad/mid?x=1", "Believer (Live|典藏)", "Grace Kinstler"),
                QqSong("untimed", "Believer (Live|典藏)", "Grace Kinstler"),
                QqSong("003GfHCJ1LDwXU", "Believer (Live)", "Grace Kinstler")),
            JsonSerializer.Serialize(new { retcode = 0, lyric = B64("Untimed text") }),
            JsonSerializer.Serialize(new { retcode = 0, lyric = B64(lrc), trans = B64(trans) }));

        var root = Directory.CreateTempSubdirectory("WorldLyrics-qqlookup-");
        try
        {
            using var library = new LyricLibrary(root.FullName, http);
            var sheet = library.Find(believer, 206, new Sources(root.FullName, Lrclib: true, NetEase: true, QqMusic: true), default)
                .GetAwaiter().GetResult();
            Check(sheet.Source == "QQ 音乐" && sheet.Lines.Length == 2 &&
                  sheet.Lines[0].Translation == "" && sheet.Lines[1].Translation == "我要把心里话全说出来" &&
                  http.Paths.SequenceEqual(["/cgi-bin/musicu.fcg",
                      "/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=untimed&format=json&g_tk=5381",
                      "/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=003GfHCJ1LDwXU&format=json&g_tk=5381"]),
                  "QQ Music skips unsafe mids and untimed lyrics, decodes the next match and strips // placeholders");
        }
        finally { root.Delete(true); }

        var instHttp = new FixtureHttp(
            QqSearch(QqSong("002WFXai3iFxvy", "Summer (PIANO VER.)", "Joe Hisaishi", 200)),
            JsonSerializer.Serialize(new { retcode = 0, lyric = B64("[00:00:00]此歌曲为没有填词的纯音乐，请您欣赏") }));
        var instRoot = Directory.CreateTempSubdirectory("WorldLyrics-qqinst-");
        try
        {
            using var library = new LyricLibrary(instRoot.FullName, instHttp);
            var sheet = library.Find(new Track("QQMusic.exe", "Summer (PIANO VER.)", "Joe Hisaishi", ""), 200,
                new Sources(instRoot.FullName, Lrclib: false, NetEase: false, QqMusic: true), default).GetAwaiter().GetResult();
            Check(sheet.Instrumental && sheet.Lines.Length == 0 && sheet.Source == "QQ 音乐",
                  "QQ Music instrumental notice parses as pure instrumental");
        }
        finally { instRoot.Delete(true); }

        var spotifyHttp = new FixtureHttp(LrResults(LrSong("Believer", "Imagine Dragons")));
        var spRoot = Directory.CreateTempSubdirectory("WorldLyrics-sporder-");
        try
        {
            using var library = new LyricLibrary(spRoot.FullName, spotifyHttp);
            var sheet = library.Find(new Track("Spotify.exe", "Believer", "Imagine Dragons", ""), 204,
                new Sources(spRoot.FullName, Lrclib: true, NetEase: false, QqMusic: true), default).GetAwaiter().GetResult();
            Check(sheet.Source == "LRCLIB" && spotifyHttp.Paths.Count == 1,
                  "non-QQMusic players still query LRCLIB before QQ Music");
        }
        finally { spRoot.Delete(true); }

        Console.WriteLine("PASS  QQ Music search/Base64 lyrics, // placeholder stripping, instrumental notice and player-aware priority");
    }

    private static void AppleMusicCompatibility()
    {
        var split = MediaMonitor.BuildTrack("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App",
            "Stay (feat. Justin Bieber)", "The Kid LAROI \u2014 F*CK LOVE 3: OVER YOU", "");
        Check(split is { Artist: "The Kid LAROI", Album: "F*CK LOVE 3: OVER YOU" },
              "Apple Music Windows SMTC Artist — Album split into dedicated fields");

        var dedup = MediaMonitor.BuildTrack("AppleMusic.exe",
            "Cruel Summer", "Taylor Swift \u2014 Lover", "Lover");
        Check(dedup is { Artist: "Taylor Swift", Album: "Lover" },
              "Apple Music redundant Artist — Album suffix stripped when AlbumTitle is also set");

        var nonApple = MediaMonitor.BuildTrack("Spotify.exe",
            "Song", "Artist \u2014 Project", "");
        Check(nonApple is { Artist: "Artist \u2014 Project", Album: "" },
              "non-Apple-Music players keep literal em-dash artist strings untouched");

        Check(LyricLibrary.CompatibleTitle("Stay (feat. Justin Bieber)", "Stay") &&
              LyricLibrary.CompatibleTitle("Stay (feat. A / B)", "Stay [ft. A / B]") &&
              LyricLibrary.CompatibleTitle("Bohemian Rhapsody (2011 Remaster)", "Bohemian Rhapsody") &&
              LyricLibrary.CompatibleTitle("Let It Be [Remastered 2009]", "Let It Be (2015 Digital Remaster)") &&
              !LyricLibrary.CompatibleTitle("Bohemian Rhapsody (Live) [2011 Remaster]", "Bohemian Rhapsody") &&
              !LyricLibrary.CompatibleTitle("Song (Japanese Remaster)", "Song"),
              "feat. and pure Remaster tags match base titles without weakening live or language guards");

        var http = new FixtureHttp("{}", "[]", LrResults(LrSong("Stay", "The Kid LAROI, Justin Bieber", "[00:01]Stay")));
        var root = Directory.CreateTempSubdirectory("WorldLyrics-apple-");
        try
        {
            using var library = new LyricLibrary(root.FullName, http);
            var sheet = library.Find(split!, 204, new Sources(root.FullName, Lrclib: true, NetEase: false, QqMusic: false), default)
                .GetAwaiter().GetResult();
            Check(sheet.Source == "LRCLIB" && sheet.Lines.Single().Original == "Stay",
                  "cleaned Apple Music track matches multi-artist bare-title LRCLIB entry");
        }
        finally { root.Delete(true); }

        Console.WriteLine("PASS  Apple Music SMTC Artist—Album split, feat./Remaster compatibility and multi-artist LRCLIB lookup");
    }
}
