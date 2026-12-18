using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorldLyrics.Media;

namespace WorldLyrics.Lyrics;

public sealed record SongPreference(string Provider = "", string Id = "", int OffsetMs = 0)
{
    internal static readonly SongPreference Default = new();
    internal SongPreference Checked()
    {
        bool valid = Provider switch
        {
            "" or "本地 LRC" => Id == "",
            "LRCLIB" or "网易云" => Id is { Length: > 0 and <= 19 } &&
                long.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0,
            "QQ 音乐" => Id is { Length: > 0 and <= 32 } && Id.All(char.IsAsciiLetterOrDigit),
            _ => false,
        };
        int offset = Math.Clamp(OffsetMs, -5000, 5000);
        return !valid ? new(OffsetMs: offset) : offset == OffsetMs ? this : this with { OffsetMs = offset };
    }
}

internal sealed record LyricVersion(Track Track, string Provider, string Id, Sheet Sheet, Stored? Data)
{
    internal string Preview { get; } = MakePreview(Sheet);

    private static string MakePreview(Sheet sheet)
    {
        if (sheet.Instrumental) return "纯音乐";
        return string.Join("  /  ", sheet.Lines.Where(l => l.Original.Length != 0).Take(2)
            .Select(l => $"[{l.Ms / 60000:00}:{l.Ms / 1000 % 60:00}.{l.Ms % 1000 / 100}] " +
                         MediaMonitor.Truncate(l.Original.Replace('\n', ' '), 36)));
    }
}

internal sealed partial class LyricLibrary
{
    // Only a manual request enumerates other recordings. Publish previews as they arrive.
    internal async Task<int> FindVersions(Track track, double duration, Sources sources,
        Action<LyricVersion> publish, CancellationToken token)
    {
        int failed = 0;
        long generation = Volatile.Read(ref cacheGeneration);
        var local = await ReadVersion(track, duration, sources, "本地 LRC", "", generation, token).ConfigureAwait(false);
        if (local != null) publish(new(track, "本地 LRC", "", local, null));
        foreach (string provider in Ordered(track))
        {
            token.ThrowIfCancellationRequested();
            if (!sources.Enabled(provider)) continue;
            try
            {
                int count = 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                void Offer(string id, Stored? data)
                {
                    token.ThrowIfCancellationRequested();
                    if (!seen.Add(id) || new SongPreference(provider, id).Checked().Provider == "") return;
                    if (ParseStored(provider, data, token) is not { } sheet) return;
                    publish(new(track, provider, id, sheet, data));
                    count++;
                }

                if (provider == "LRCLIB")
                {
                    foreach (var (title, artist) in Searches(track, new(track.Artist), lrclib: true))
                    {
                        using var list = await Fetch("https://lrclib.net/api/search?" + LrclibQuery(title, artist), token)
                            .ConfigureAwait(false);
                        if (list?.RootElement.ValueKind != JsonValueKind.Array) break;
                        foreach (var hit in RankLrclib(list.RootElement, track, duration, artist, !Match(title, track.Title)))
                        {
                            if (hit.TryGetProperty("id", out var id)) Offer(id.ToString(), LrclibEntry(hit));
                            if (count >= 3) break;
                        }
                        if (count > 0) break;
                    }
                    continue;
                }
                IEnumerable<string> ids = provider == "网易云"
                    ? (await SearchNetEase(track, duration, token).ConfigureAwait(false))
                        .Where(id => id > 0).Select(id => id.ToString(CultureInfo.InvariantCulture))
                    : await SearchQqMusic(track, duration, token).ConfigureAwait(false);
                foreach (string id in ids.Take(6))
                {
                    Offer(id, await ById(provider, id, token).ConfigureAwait(false));
                    if (count >= 3) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) when (SourceFailure(e)) { failed++; }
        }
        return failed;
    }

    private static readonly string[] Providers = ["LRCLIB", "网易云", "QQ 音乐"];
    private static readonly string[] QqFirst = ["QQ 音乐", "LRCLIB", "网易云"];
    private static string[] Ordered(Track track) => IsQqMusicApp(track.App) ? QqFirst : Providers;

    private static bool SourceFailure(Exception e) => e is HttpRequestException or OperationCanceledException
        or IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or FormatException
        or ArgumentException or NotSupportedException;

    private static string LegacyName(Track track, double duration, string provider)
    {
        var key = JsonSerializer.SerializeToUtf8Bytes(new
            { track.Title, track.Artist, track.Album, Seconds = Math.Round(duration), provider });
        return Convert.ToHexString(SHA256.HashData(key)) + ".json";
    }

    // The first half groups all durations and explicitly selected versions of the same recording.
    private string CachePath(Track track, double duration, string provider, string id)
    {
        string variant = id.Length == 0 ? LegacyName(track, duration, provider)
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "/" + id)));
        return Path.Combine(cache, track.SongKey[..32] + variant[..32] + ".json");
    }

    internal int ClearTrackCache(Track track, double duration)
    {
        string prefix = track.SongKey[..32];
        var oldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in Providers)
        {
            oldNames.Add(LegacyName(track, duration, provider));
            oldNames.Add(LegacyName(track, 0, provider));
        }
        return ClearFiles(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                                  oldNames.Contains(name[..69]));
    }

    private static Sheet? ParseStored(string label, Stored? stored, CancellationToken token)
    {
        if (stored == null) return null;
        var sheet = stored.Instrumental ? new Sheet(label, [], true) :
            Lrc.Parse(label, stored.Original, stored.Translation, token);
        return sheet.Lines.Length != 0 || sheet.Instrumental ? sheet : null;
    }

    private async Task<Stored?> ById(string provider, string id, CancellationToken token)
    {
        switch (provider)
        {
            case "网易云":
                return await FetchNetEaseLyric(long.Parse(id, CultureInfo.InvariantCulture), token).ConfigureAwait(false);
            case "QQ 音乐":
                return await FetchQqMusicLyric(id, token).ConfigureAwait(false);
            case "LRCLIB":
                using (var doc = await Fetch($"https://lrclib.net/api/get/{id}", token).ConfigureAwait(false))
                    return doc != null && doc.RootElement.ValueKind == JsonValueKind.Object &&
                           doc.RootElement.TryGetProperty("id", out var key) && key.ToString() == id
                        ? LrclibEntry(doc.RootElement) : null;
            default: return null;
        }
    }

    private async Task<Sheet?> ReadVersion(Track track, double duration, Sources sources, string provider,
        string id, long generation, CancellationToken token, LyricVersion? selection = null)
    {
        token.ThrowIfCancellationRequested();
        if (!sources.Enabled(provider)) return null;
        try
        {
            if (provider == "本地 LRC") return await Local(track, sources.Directory, token).ConfigureAwait(false);
            var path = CachePath(track, duration, provider, id);
            var chosen = selection != null && selection.Track == track && selection.Provider == provider &&
                         selection.Id == id ? selection.Data : null;
            var stored = chosen ?? await Cached(path, token).ConfigureAwait(false);
            if (stored == null && id.Length == 0)
                stored = await Cached(Path.Combine(cache, LegacyName(track, duration, provider)), token).ConfigureAwait(false);
            bool cached = stored != null && chosen == null;
            if (stored == null)
            {
                stored = id.Length > 0 ? await ById(provider, id, token).ConfigureAwait(false) : provider switch
                {
                    "LRCLIB" => await FromLrclib(track, duration, token).ConfigureAwait(false),
                    "网易云" => await FromNetEase(track, duration, token).ConfigureAwait(false),
                    _ => await FromQqMusic(track, duration, token).ConfigureAwait(false),
                };
            }
            var sheet = ParseStored(provider + (cached ? " · 缓存" : ""), stored, token);
            if (sheet != null && !cached) Store(path, stored!, generation, token);
            return sheet;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (SourceFailure(e)) { return null; }
    }

    public async Task<Sheet> Find(Track track, double duration, Sources sources, CancellationToken token,
        SongPreference? preference = null, Action<Sheet>? first = null, LyricVersion? selection = null)
    {
        long generation = Volatile.Read(ref cacheGeneration);
        var pin = preference?.Checked() ?? SongPreference.Default;
        bool pinned = pin.Provider.Length != 0;
        if (pinned)
        {
            var exact = await ReadVersion(track, duration, sources, pin.Provider, pin.Id, generation, token, selection)
                .ConfigureAwait(false);
            if (exact != null) return exact with { Source = exact.Source + " · 已指定" };
        }
        Sheet Label(Sheet sheet) => pinned ? sheet with { Source = sheet.Source + " · 指定版本不可用，临时自动匹配" } : sheet;
        // A user's local LRC stays authoritative and does not trigger unsolicited network lookups.
        if (pin.Provider != "本地 LRC")
        {
            var local = await ReadVersion(track, duration, sources, "本地 LRC", "", generation, token).ConfigureAwait(false);
            if (local != null) return Label(local);
        }

        Sheet? original = null;
        foreach (var provider in Ordered(track))
        {
            if (!sources.Enabled(provider) || original != null && provider == "LRCLIB") continue;
            var sheet = await ReadVersion(track, duration, sources, provider, "", generation, token).ConfigureAwait(false);
            if (sheet == null) continue;
            if (original == null)
            {
                if (!sources.PreferBilingual || sheet.Instrumental || sheet.HasTranslation) return Label(sheet);
                original = sheet;
                first?.Invoke(Label(original));
            }
            else if (sheet.HasTranslation && WithTranslations(original, sheet, token) is { } enriched)
                return Label(enriched);
        }
        return Label(original ?? new Sheet("未找到同步歌词", []));
    }

    // Providers can split the same passage at different word boundaries. Match contiguous
    // spans, never by row number alone. Keep the first provider's positions and timestamps.
    internal static Sheet? WithTranslations(Sheet original, Sheet translated, CancellationToken token)
    {
        static string Normalize(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
                if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c)) sb.Append(char.ToUpperInvariant(c));
            return sb.ToString();
        }

        var lines = (Line[])original.Lines.Clone();
        var other = translated.Lines;
        string[] left = lines.Select(l => Normalize(l.Original)).ToArray();
        string[] right = other.Select(l => Normalize(l.Original)).ToArray();
        int comparable = left.Count(k => k.Length != 0);
        int j = 0, hits = 0, filled = 0;
        for (int i = 0; i < lines.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            if (left[i].Length == 0) continue;
            int start = lines[i].Ms;
            while (j < other.Length && other[j].Ms < start - 1200) j++;
            int best = -1, take = 0, give = 0, cost = int.MaxValue;
            string span = "";
            for (int n = 1; n <= 3 && i + n <= lines.Length; n++)
            {
                if (left[i + n - 1].Length == 0 || lines[i + n - 1].Ms - start > 7000) break;
                span += left[i + n - 1];
                for (int k = j; k < other.Length && k < j + 32 && other[k].Ms <= start + 1200; k++)
                {
                    int length = 0;
                    for (int m = 1; m <= 3 && k + m <= other.Length; m++)
                    {
                        string part = right[k + m - 1];
                        if (part.Length == 0 || other[k + m - 1].Ms - other[k].Ms > 7000 ||
                            !span.AsSpan(length).StartsWith(part, StringComparison.Ordinal)) break;
                        length += part.Length;
                        if (length != span.Length) continue;
                        int score = 1500 * (m + n) + Math.Abs(other[k].Ms - start);
                        if (score < cost) (best, take, give, cost) = (k, n, m, score);
                        break;
                    }
                }
                if (best >= 0 && take + give <= n + 1) break;
            }
            if (best < 0) continue;
            hits += take;
            // A translation spanning several original rows belongs to the passage once.
            string text = other[best].Translation;
            for (int m = 1; m < give; m++)
                if (other[best + m].Translation.Length != 0)
                    text = (text + " " + other[best + m].Translation).Trim();
            if (text.Length is > 0 and <= Lrc.MaxLineChars && lines[i].Translation.Length == 0)
            {
                lines[i] = lines[i] with { Translation = text };
                filled++;
            }
            i += take - 1;
            j = best + give;
        }
        if (filled == 0 || hits * 2 < comparable) return null;
        return new(original.Source + " + " + translated.Source + " 译文", lines);
    }
}
