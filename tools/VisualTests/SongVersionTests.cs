using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using Json = System.Text.Json.JsonSerializer;

internal static class SongVersionTests
{
    private static readonly Track Song = new("Test Player", "Fixture", "Test Artist", "");
    private const string Lyrics = "[00:01]One\n[00:03]Two!\n[00:05]Three";
    private const string Translated = "[00:01.10]一\n[00:03.10]二\n[00:05.10]三";
    private static readonly string Lr = Json.Serialize(new[]
    {
        new { id = 7, trackName = Song.Title, artistName = Song.Artist, duration = 180, syncedLyrics = Lyrics },
        new { id = 8, trackName = Song.Title, artistName = Song.Artist, duration = 181, syncedLyrics = "[00:02]Alternate" },
    });
    private static readonly string Search = Json.Serialize(new
    {
        result = new { songs = new[] { new { id = 123, name = Song.Title, duration = 180000, artists = new[] { new { name = Song.Artist } } } } },
    });
    private static readonly string Bilingual = Json.Serialize(new
    {
        lrc = new { lyric = "[00:01.10]ONE\n[00:03.10]Two\n[00:05.10]Three" }, tlyric = new { lyric = Translated },
    });

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Song versions: " + label);
    }

    private sealed class Http(params string[] payloads) : HttpMessageHandler
    {
        public readonly List<string> Paths = [];
        public Action<int>? Before;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            Before?.Invoke(Paths.Count);
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(payloads[Paths.Count - 1]) });
        }
    }

    internal static void Run()
    {
        var c = JsonConvert.DeserializeObject<Configuration>("""{"Version":13,"OffsetMs":-200}""")!;
        c.Migrate();
        var variant = Song with { Title = "Fixture (Live)" };
        var otherApp = Song with { App = "Test Player 2" };
        var p = new SongPreference("LRCLIB", "8", 500);
        string style = StyleShare.Export(c);
        c.Remember(Song, p);
        c = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(c))!;
        Check(!c.Migrate() && c.PreferenceFor(otherApp) == p && c.OffsetFor(Song) == 300 &&
              c.OffsetFor(variant) == -200 && c.OffsetFor(Song with { Album = "Live" }) == -200 &&
              StyleShare.Export(c) == style && c.PreferBilingual, "settings round trip, album, app and style isolation");
        c.Remember(Song, new("QQ 音乐", "../invalid", -8000));
        Check(c.PreferenceFor(Song) == new SongPreference(OffsetMs: -5000), "invalid ID, clamped offset");
        c.Remember(Song, SongPreference.Default);
        Check(c.SongPreferences.Count == 0 && c.OffsetFor(Song) == -200, "clear preference");
        c.Translation = false;
        Check(!Sources.From(c).PreferBilingual, "disabled translation stops secondary search");
        Console.WriteLine("PASS  Per-song selection and offsets, JSON persistence, defaults, version isolation and reset");

        var temp = Directory.CreateTempSubdirectory("WorldLyrics-song-");
        try { RunAsync(temp.FullName).GetAwaiter().GetResult(); }
        finally { temp.Delete(true); }
    }

    private static async Task RunAsync(string dir)
    {
        var enabled = new Sources(dir, true, true, false, true);
        var offline = new Sources(dir, false, false, false, true);
        var blocked = new Http();
        using (var localOnly = new LyricLibrary(dir, blocked))
        {
            foreach (var provider in new[] { "LRCLIB", "网易云", "QQ 音乐" })
                await localOnly.Find(Song, 180, offline, default, new SongPreference(provider, "8"));
            await localOnly.FindVersions(Song, 180, offline, _ => throw new Exception("unexpected result"), default);
            Check(blocked.Paths.Count == 0, "local-only blocks online pins, translation and version search");
            Console.WriteLine("PASS  Offline mode sends no requests, including pinned versions and manual search");
        }
        var http = new Http(Lr, Search, Bilingual);
        Sheet? partial = null;
        http.Before = n =>
        {
            if (n == 2) Check(partial?.Lines[1].Original == "Two!", "original published before second request");
        };
        using var library = new LyricLibrary(dir, http);
        var result = await library.Find(Song, 180, enabled, default, first: s => partial = s);
        Check(partial != null && !partial.HasTranslation && result.HasTranslation && result.Lines.Length == 3 &&
            result.Lines[1] == new Line(3000, "Two!", "二") && http.Paths.Count == 3, "two sources preserve original clock");
        var mismatch = Lrc.Parse("other", "[00:01]One\n[00:03]Wrong\n[00:05]Text", "[00:01]一\n[00:03]二");
        Check(LyricLibrary.WithTranslations(partial!, mismatch, default) == null &&
              LyricLibrary.WithTranslations(partial!, Lrc.Parse("late", "[00:22]One", "[00:22]一"), default) == null,
              "unrelated and late versions rejected");
        var repeat = await library.Find(Song, 180, enabled, default);
        Check(repeat.HasTranslation && http.Paths.Count == 3, "supplement and original cached");
        var plain = await library.Find(Song, 180, enabled with { PreferBilingual = false }, default);
        Check(!plain.HasTranslation, "original only by preference");
        var whole = Lrc.Parse("one", "[00:01]Fast blue sky\n[00:06]Bright\n[00:07]stars");
        var split = Lrc.Parse("two", "[00:01.30]Fast\n[00:02]blue sky\n[00:06.10]Bright stars",
            "[00:01.30]飞速\n[00:02]蓝天\n[00:06.10]明亮的星");
        var merged = LyricLibrary.WithTranslations(whole, split, default);
        Check(merged?.Lines[0] == new Line(1000, "Fast blue sky", "飞速 蓝天") &&
              merged.Lines[1].Translation == "明亮的星" && merged.Lines[2].Translation == "" &&
              whole.Lines.All(l => l.Translation == ""), "uneven splits preserve timing and never duplicate translations");
        Check(LyricLibrary.WithTranslations(Lrc.Parse("one", "[00:01]Fast blue sky"),
              Lrc.Parse("two", "[00:01]Fast\n[00:01.50]\n[00:02]blue sky", "[00:01]一\n[00:02]二"), default)
              == null, "a blank time marker separates passages");
        Console.WriteLine("PASS  Progressive bilingual lookup, matching clocks, rejection of unrelated versions and cache reuse");

        var options = new List<LyricVersion>();
        var versions = new Http(Lr, Search, Bilingual);
        using var manual = new LyricLibrary(dir, versions);
        await manual.FindVersions(Song, 180, enabled, options.Add, default);
        Check(options.Select(v => v.Id).SequenceEqual(["7", "8", "123"]) && options[2].Sheet.HasTranslation &&
              options[1].Preview.Contains("Alternate"), "manual version previews and stable IDs");
        var pin = new SongPreference("LRCLIB", "8");
        var chosen = await manual.Find(Song, 180, enabled, default, pin, selection: options[1]);
        var replay = await manual.Find(Song, 181, enabled, default, pin);
        Check(chosen.Lines[0].Original == "Alternate" && replay.Lines.SequenceEqual(chosen.Lines) &&
              versions.Paths.Count == 3, "selected recording survives duration jitter without extra request");
        var fallback = await manual.Find(Song, 180, enabled with { Lrclib = false }, default, pin);
        Check(fallback.HasTranslation && fallback.Source.Contains("临时") && versions.Paths.Count == 3,
              "disabled pinned source uses enabled fallback");
        File.WriteAllText(Path.Combine(dir, "Fixture.lrc"), "[00:01]Custom");
        Check((await manual.Find(Song, 180, enabled, default)).Source == "本地 LRC" &&
              (await manual.Find(Song, 180, enabled, default, pin)).Lines[0].Original == "Alternate",
              "local wins in automatic mode, explicit pin wins in manual mode");
        Console.WriteLine("PASS  Manual candidates, cached version choice, disabled source fallback and local priority");

        var cache = Path.Combine(dir, "lyrics-cache");
        var second = Song with { Title = "Other" };
        using var alt = new LyricLibrary(dir, new Http(Json.Serialize(new[] {
            new { id = 9, trackName = second.Title, artistName = Song.Artist, duration = 180, syncedLyrics = Lyrics } })));
        Check((await alt.Find(second, 180, enabled with { PreferBilingual = false }, default)).Lines.Length == 3, "cache unrelated track");
        string legacy = Json.Serialize(new { Song.Title, Song.Artist, Song.Album, Seconds = 180d, provider = "QQ 音乐" });
        File.WriteAllText(Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacy))) + ".json"), "{}");
        File.WriteAllText(Path.Combine(cache, "other.json"), "{}");
        Check(manual.ClearTrackCache(Song, 180) == 4 && Directory.GetFiles(cache).Length == 2 &&
              File.Exists(Path.Combine(dir, "Fixture.lrc")) && File.Exists(Path.Combine(cache, "other.json")) &&
              (await alt.Find(second, 180, enabled with { PreferBilingual = false }, default)).Source.Contains("缓存"),
              "targeted eviction preserves another recording, non-cache files and LRC");
        var byId = new Http("""{"id":8,"syncedLyrics":"[00:01]By ID"}""");
        using var online = new LyricLibrary(dir, byId);
        Check((await online.Find(Song, 180, enabled, default, pin)).Lines.Single().Original == "By ID" &&
              byId.Paths.Single() == "/api/get/8", "pin reloaded by ID after eviction");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await online.FindVersions(Song, 180, enabled, _ => throw new Exception("stale candidate"), cancel.Token); }
        catch (OperationCanceledException)
        {
            Console.WriteLine("PASS  Single-song cache eviction, legacy key, by-ID refetch, cancellation and local LRC safety");
            return;
        }
        throw new InvalidOperationException("expected cancelled search");
    }
}
