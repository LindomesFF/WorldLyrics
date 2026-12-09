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
        ArtistsAndTitles();
        LrclibRequests();
        NetEaseRequests();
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
}
