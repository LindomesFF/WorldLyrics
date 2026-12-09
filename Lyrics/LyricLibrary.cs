using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WorldLyrics.Media;
using static WorldLyrics.Rendering.LocalFiles;

namespace WorldLyrics.Lyrics;

internal sealed record Sources(string Directory, bool Lrclib, bool NetEase);
internal sealed record Stored(string Original, string? Translation, bool Instrumental);

internal sealed class LyricLibrary : IDisposable
{
    private const int Limit = 1024 * 1024;
    private readonly HttpClient http;
    private readonly SemaphoreSlim requests = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> backoff = [];
    private long lastRequest;
    private readonly string cache;
    private readonly object cacheLock = new();
    private long cacheGeneration;
    public string DefaultDirectory { get; }

    public LyricLibrary(string root, HttpMessageHandler? handler = null)
    {
        DefaultDirectory = Path.Combine(root, "lrc");
        cache = Path.Combine(root, "lyrics-cache");
        http = new(handler ?? new HttpClientHandler { UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = Limit };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WorldLyrics/0.1 (Dalamud)");
    }

    public async Task<Sheet> Find(Track track, double duration, Sources sources, CancellationToken token)
    {
        long generation = Volatile.Read(ref cacheGeneration);
        try
        {
            var local = await Local(track, sources.Directory, token).ConfigureAwait(false);
            if (local != null) return local;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }

        string[] providers = ["LRCLIB", "网易云"];
        foreach (string provider in providers)
        {
            if (provider == "LRCLIB" ? !sources.Lrclib : !sources.NetEase) continue;
            try
            {
                var key = JsonSerializer.Serialize(new { track.Title, track.Artist, track.Album, Seconds = Math.Round(duration), provider });
                string file = Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
                Stored? stored = await Cached(file, token).ConfigureAwait(false);
                bool fromCache = stored != null;
                if (stored == null)
                {
                    if (provider == "LRCLIB")
                        stored = await FromLrclib(track, duration, token).ConfigureAwait(false);
                    else
                        stored = await FromNetEase(track, duration, token).ConfigureAwait(false);
                }
                if (stored == null) continue;
                string label = provider + (fromCache ? " · 缓存" : "");
                var sheet = stored.Instrumental
                    ? new Sheet(label, [], true)
                    : Lrc.Parse(label, stored.Original, stored.Translation, token);
                if (sheet.Lines.Length == 0 && !sheet.Instrumental) continue;
                if (!fromCache) Store(file, stored, generation, token);
                return sheet;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException
                                          or UnauthorizedAccessException or InvalidOperationException or FormatException) { }
        }
        return new("未找到同步歌词", []);
    }

    private async Task<Sheet?> Local(Track track, string directory, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = DefaultDirectory;
            Directory.CreateDirectory(directory);
        }
        string[] stems = [$"{track.Artist} - {track.Title}", track.Title];
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var stem in stems)
        {
            string safe = string.Concat(stem.Select(c => invalid.Contains(c) ? '_' : c)).TrimEnd('.', ' ');
            if (safe.Length == 0 || safe.Length > 240) continue;
            string path = Path.Combine(directory, safe + ".lrc");
            if (!SmallFile(path)) continue;
            string zh = Path.Combine(directory, safe + ".zh.lrc");
            var sheet = Lrc.Parse("本地 LRC", await File.ReadAllTextAsync(path, token).ConfigureAwait(false),
                SmallFile(zh) ? await File.ReadAllTextAsync(zh, token).ConfigureAwait(false) : null, token);
            if (sheet.Lines.Length != 0 || sheet.Instrumental) return sheet;
        }
        return null;
    }

    internal static bool IsCacheFile(string name, bool includeTemp = false)
    {
        if (name.Length == 69 && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return AllHex(name.AsSpan(0, 64));
        if (includeTemp && name.Length == 106 &&
            name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
            name.AsSpan(64, 6).Equals(".json.", StringComparison.OrdinalIgnoreCase))
            return AllHex(name.AsSpan(0, 64)) && AllHex(name.AsSpan(70, 32));
        return false;

        static bool AllHex(ReadOnlySpan<char> span)
        {
            foreach (char c in span)
                if (!char.IsAsciiHexDigit(c)) return false;
            return true;
        }
    }

    private static bool SmallFile(string file) => new FileInfo(file) is { Exists: true, Length: <= Limit };

    private async Task<Stored?> Cached(string file, CancellationToken token)
    {
        try
        {
            if (!IsCacheFile(Path.GetFileName(file)) || !Directory.Exists(cache)) return null;
            using var chain = new DirectoryChain(cache);
            using var handle = OpenEntry(file, directory: false);
            if (!IsPlain(handle, directory: false)) return null;
            if (RandomAccess.GetLength(handle) > Limit || File.GetLastWriteTimeUtc(handle) <= DateTime.UtcNow.AddDays(-30))
                return null;
            using var stream = new FileStream(handle, FileAccess.Read);
            var stored = await JsonSerializer.DeserializeAsync<Stored>(stream, cancellationToken: token).ConfigureAwait(false);
            return stored is { Original: not null } ? stored : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    // Disk writes and manual cleanup run on workers. A lookup started before a clear
    // may still supply the current line, but must not put the old entry back on disk.
    internal void Store(string file, Stored value, long generation, CancellationToken token)
    {
        lock (cacheLock)
        {
            token.ThrowIfCancellationRequested();
            if (generation != cacheGeneration || !IsCacheFile(Path.GetFileName(file))) return;
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool tmpCreated = false;
            try
            {
                using var parent = new DirectoryChain(Path.GetDirectoryName(cache)!);
                Directory.CreateDirectory(cache);
                using var directory = OpenEntry(cache, directory: true);
                if (!IsPlain(directory, directory: true)) throw new IOException("缓存目录指向其他位置");
                if (File.Exists(file))
                {
                    using var existing = OpenEntry(file, directory: false);
                    if (!IsPlain(existing, directory: false)) throw new IOException("缓存文件指向其他位置");
                }
                File.WriteAllText(tmp, JsonSerializer.Serialize(value));
                tmpCreated = true;
                File.Move(tmp, file, true);
                tmpCreated = false;
                foreach (var old in new DirectoryInfo(cache).EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                    .Where(f => IsCacheFile(f.Name) && (f.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(256))
                    old.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally
            {
                if (tmpCreated)
                    try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    public int ClearCache()
    {
        lock (cacheLock)
        {
            Interlocked.Increment(ref cacheGeneration);
            int count = 0;
            try
            {
                _ = File.GetAttributes(cache);
                using var chain = new DirectoryChain(cache);
                foreach (var file in new DirectoryInfo(cache).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                {
                    if (!IsCacheFile(file.Name, includeTemp: true)) continue;
                    if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                    file.Delete();
                    count++;
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            return count;
        }
    }

    private async Task<JsonDocument?> Fetch(string url, CancellationToken token)
    {
        var uri = new Uri(url);
        await requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (backoff.TryGetValue(uri.Host, out var until) && DateTimeOffset.UtcNow < until) return null;
            var delay = TimeSpan.FromMilliseconds(650) - Stopwatch.GetElapsedTime(lastRequest);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
            lastRequest = Stopwatch.GetTimestamp();
            using var response = await http.GetAsync(uri, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 429)
            {
                var retry = response.Headers.RetryAfter;
                backoff[uri.Host] = retry?.Date ?? DateTimeOffset.UtcNow + (retry?.Delta ?? TimeSpan.FromMinutes(1));
            }
            if (!response.IsSuccessStatusCode) return null;
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        }
        finally { requests.Release(); }
    }

    private static string Text(JsonElement obj, string field) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool Match(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string BaseTitle(string raw)
    {
        string s = raw.Trim();
        int cut = s.IndexOfAny(['〜', '～', '(', '（', '【', '[']);
        return (cut > 0 ? s[..cut] : s).Trim();
    }

    private sealed class ArtistNames
    {
        public string Primary { get; private set; } = "";
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Annotated { get; private set; }

        public ArtistNames(string raw)
        {
            var parents = new Stack<(char Closing, StringBuilder Text)>();
            var text = new StringBuilder();
            void FinishName()
            {
                string name = text.ToString().Trim();
                text.Clear();
                if (name.Length == 0) return;
                Names.Add(name);
                if (parents.Count == 0 && Primary.Length == 0) Primary = name;
            }

            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                char closing = c switch { '(' => ')', '（' => '）', '[' => ']', '【' => '】', _ => '\0' };
                if (closing != '\0')
                {
                    Annotated = true;
                    parents.Push((closing, text));
                    text = new();
                }
                else if (parents.TryPeek(out var parent) && c == parent.Closing)
                {
                    FinishName();
                    text = parents.Pop().Text;
                }
                else if (c is '/' or '／' or '、' or ',' or '，' or '&' or '＆')
                    FinishName();
                else if ((text.Length == 0 || char.IsWhiteSpace(raw[i - 1])) &&
                         (raw.AsSpan(i).StartsWith("feat.", StringComparison.OrdinalIgnoreCase) ||
                          raw.AsSpan(i).StartsWith("ft.", StringComparison.OrdinalIgnoreCase)))
                {
                    FinishName();
                    i = raw.IndexOf('.', i);
                }
                else text.Append(c);
            }
            // Truncated or malformed metadata can still be queried literally.
            if (parents.Count != 0)
            {
                Names.Clear();
                Primary = raw.Trim();
                Names.Add(Primary);
            }
            else FinishName();
        }
    }

    private static IEnumerable<(string Title, string Artist)> Searches(Track track, ArtistNames artist, bool lrclib)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) yield break;
        yield return (track.Title, track.Artist);
        string title = BaseTitle(track.Title);
        bool hasSubtitle = !Match(title, track.Title);
        if (artist.Primary.Length == 0 || (!lrclib && !artist.Annotated && !hasSubtitle)) yield break;
        if (!Match(track.Artist, artist.Primary)) yield return (track.Title, artist.Primary);
        if (hasSubtitle) yield return (title, artist.Primary);
    }

    // A base-title search can return several recordings with identical durations.
    // Use it to find candidates, then check the original SMTC title.
    private static bool CompatibleTitle(string requested, string candidate)
    {
        if (Match(requested, candidate)) return true;
        string title = BaseTitle(requested);
        if (!Match(title, BaseTitle(candidate))) return false;
        bool requestIsBare = Match(title, requested);
        bool candidateIsBare = Match(title, candidate);
        if (requestIsBare == candidateIsBare) return false;
        string annotated = (requestIsBare ? candidate : requested).Trim();
        return !VersionQualifier.IsMatch(annotated.AsSpan(title.Length));
    }

    private static readonly Regex VersionQualifier = new(
        @"\b(ver(sion)?|chinese|korean|japanese|english|mandarin|cantonese|chn?|cn|kr|kor|jp|jpn|en|eng|live|remix|mix|edit|acoustic|instrumental|inst|remaster(ed)?|demo|karaoke)\b|[版語语]|버전|バージョン",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string LrclibQuery(string title, string artist) => "track_name=" + Uri.EscapeDataString(title) +
        (string.IsNullOrWhiteSpace(artist) ? "" : "&artist_name=" + Uri.EscapeDataString(artist));

    private async Task<Stored?> FromLrclib(Track track, double duration, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return null;
        if (track.Album.Length != 0 && duration > 0 && !string.IsNullOrWhiteSpace(track.Artist))
        {
            string query = LrclibQuery(track.Title, track.Artist);
            using var exact = await Fetch($"https://lrclib.net/api/get?{query}&album_name={Uri.EscapeDataString(track.Album)}&duration={(int)Math.Round(duration)}", token).ConfigureAwait(false);
            if (exact != null && Match(Text(exact.RootElement, "trackName"), track.Title) &&
                Match(Text(exact.RootElement, "artistName"), track.Artist) && LrclibEntry(exact.RootElement) is { } hit) return hit;
        }
        foreach (var (title, artist) in Searches(track, new(track.Artist), lrclib: true))
        {
            using var list = await Fetch("https://lrclib.net/api/search?" + LrclibQuery(title, artist), token).ConfigureAwait(false);
            if (list?.RootElement.ValueKind != JsonValueKind.Array) return null;
            if (SelectLrclib(list.RootElement, track, duration, artist, !Match(title, track.Title)) is { } hit) return hit;
        }
        return null;
    }

    internal static Stored? SelectLrclib(JsonElement songs, Track track, double duration,
                                          string? queryArtist = null, bool allowBase = false)
    {
        string artist = queryArtist ?? track.Artist;
        bool hasArtist = !string.IsNullOrWhiteSpace(artist);
        var candidates = songs.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.Object && (!hasArtist || Match(Text(x, "artistName"), artist)))
            .Select(x => (Song: x, Exact: Match(Text(x, "trackName"), track.Title), Delta: DurationDelta(x, duration, 1)))
            .Where(c => (c.Exact || (allowBase && CompatibleTitle(track.Title, Text(c.Song, "trackName")))) &&
                        (c.Delta <= 4 || (c.Exact && hasArtist && c.Delta <= 15)))
            .OrderBy(c => c.Delta <= 4 ? 0 : c.Delta)
            .ThenByDescending(c => c.Exact)
            .ThenByDescending(c => Match(Text(c.Song, "albumName"), track.Album));
        return candidates.Select(c => LrclibEntry(c.Song)).FirstOrDefault(hit => hit != null);
    }

    private static double DurationDelta(JsonElement song, double duration, double unitsPerSecond)
    {
        if (duration <= 0) return 0;
        return song.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number &&
               d.TryGetDouble(out var value) && value > 0
            ? Math.Abs(value / unitsPerSecond - duration) : double.PositiveInfinity;
    }

    private static Stored? LrclibEntry(JsonElement item)
    {
        bool instrumental = item.TryGetProperty("instrumental", out var i) && i.ValueKind == JsonValueKind.True;
        string lyrics = Text(item, "syncedLyrics");
        return lyrics.Length > 0 || instrumental ? new(lyrics, null, instrumental) : null;
    }

    private async Task<Stored?> FromNetEase(Track track, double duration, CancellationToken token)
    {
        var names = new ArtistNames(track.Artist);
        foreach (var (title, artist) in Searches(track, names, lrclib: false))
        {
            string query = Uri.EscapeDataString((title + " " + artist).Trim());
            using var search = await Fetch($"https://music.163.com/api/search/get/web?type=1&limit={NetEaseLimit}&s=" + query, token).ConfigureAwait(false);
            if (search?.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!search.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("songs", out var songs) ||
                songs.ValueKind != JsonValueKind.Array) continue;
            var ids = NetEaseCandidates(songs, track, duration, names).Distinct().ToArray();
            if (ids.Length == 0) continue;
            foreach (long id in ids)
            {
                var fetched = await FetchNetEaseLyric(id, token).ConfigureAwait(false);
                if (fetched != null) return fetched;
            }
            break;
        }
        return null;
    }

    private const int NetEaseLimit = 12;

    private static bool ArtistMatches(JsonElement artist, ArtistNames wanted)
    {
        bool Matches(string value) => wanted.Names.Contains(value.Trim()) ||
                                      wanted.Names.Overlaps(new ArtistNames(value).Names);
        if (artist.ValueKind != JsonValueKind.Object) return false;
        if (Matches(Text(artist, "name"))) return true;
        foreach (var field in new[] { "alias", "trans" })
        {
            if (!artist.TryGetProperty(field, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String && Matches(value.GetString()!)) return true;
            if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(
                    x => x.ValueKind == JsonValueKind.String && Matches(x.GetString()!))) return true;
        }
        return false;
    }

    internal static IEnumerable<long> NetEaseCandidates(JsonElement songs, Track track, double duration) =>
        NetEaseCandidates(songs, track, duration, new ArtistNames(track.Artist));

    private static IEnumerable<long> NetEaseCandidates(JsonElement songs, Track track, double duration, ArtistNames wanted)
    {
        long? closest = null;
        double best = double.PositiveInfinity;
        bool hasArtist = !string.IsNullOrWhiteSpace(track.Artist);
        var baseMatches = new List<long>();
        foreach (var song in songs.EnumerateArray().Take(NetEaseLimit))
        {
            string name = Text(song, "name");
            if (name.Length == 0 || !CompatibleTitle(track.Title, name)) continue;
            if (!song.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array) continue;
            if (hasArtist && !artists.EnumerateArray().Any(a => ArtistMatches(a, wanted))) continue;
            if (!song.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long songId)) continue;
            double delta = DurationDelta(song, duration, 1000);
            bool exact = Match(name, track.Title);
            if (delta <= 5)
            {
                if (exact) yield return songId;
                else baseMatches.Add(songId);
            }
            else if (hasArtist && exact && delta <= 15 && delta < best)
            {
                best = delta;
                closest = songId;
            }
        }
        foreach (long id in baseMatches) yield return id;
        if (closest.HasValue) yield return closest.Value;
    }

    private async Task<Stored?> FetchNetEaseLyric(long songId, CancellationToken token)
    {
        using var doc = await Fetch($"https://music.163.com/api/song/lyric?id={songId}&lv=-1&tv=-1", token).ConfigureAwait(false);
        if (doc == null) return null;
        var root = doc.RootElement;
        if (root.TryGetProperty("nolyric", out var none) && none.ValueKind == JsonValueKind.True)
            return new("", null, true);
        if (root.TryGetProperty("lrc", out var lrc) && Text(lrc, "lyric") is { Length: > 0 } lyric)
            return new(lyric, root.TryGetProperty("tlyric", out var zh) ? Text(zh, "lyric") : null, false);
        return null;
    }

    public void Dispose() { http.Dispose(); requests.Dispose(); }
}
