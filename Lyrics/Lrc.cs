using System.Globalization;
using System.Text.RegularExpressions;

namespace WorldLyrics.Lyrics;

internal sealed record Line(int Ms, string Original, string Translation);
internal sealed record Sheet(string Source, Line[] Lines, bool Instrumental = false)
{
    public int At(double seconds)
    {
        int lo = 0, hi = Lines.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Lines[mid].Ms <= seconds * 1000) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }
}

internal static partial class Lrc
{
    private const int MaxRows = 16384;
    private const int MaxTimestamps = 32768;

    [GeneratedRegex(@"\[([0-9]{1,3}):([0-5][0-9])(?:[.:]([0-9]{1,3}))?\]")]
    private static partial Regex Timestamp();
    [GeneratedRegex(@"\[offset:\s*([+-]?[0-9]{1,8})\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex Offset();
    [GeneratedRegex(@"<[0-9]{1,3}:[0-5][0-9](?:[.:][0-9]{1,3})?>")]
    private static partial Regex WordTime();
    [GeneratedRegex(@"^(?:纯音乐(?:，?请(?:您)?欣赏)?|純音樂(?:，?請(?:您)?欣賞)?|instrumental(?: version)?|无歌词|無歌詞|暂无歌词|no lyrics)[。.!！]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Instrumental();
    [GeneratedRegex(@"^[\p{L}\p{N} /·._-]{1,16}\s*[:：]\s*\S.*$")]
    private static partial Regex GenericCreditLine();
    [GeneratedRegex(@"^(?:作词|作詞|作曲|编曲|編曲|制作人|製作人|词|詞|曲|词曲|詞曲|原曲|演奏|混音|母带|母帶|Composer|Lyricist|Arranger|Producer|Composed by|Arranged by|Music by|Lyrics by|Produced by)\s*[:：]\s*\S.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StrictCreditLine();

    public static Sheet Parse(string source, string original, string? translated = null, CancellationToken token = default)
    {
        var entries = Read(original, out var marker, token);
        var nonEmpty = entries.Values.Where(text => text.Length != 0);
        if (!nonEmpty.Any()) return new(source, [], Instrumental: marker);
        var credit = marker ? GenericCreditLine() : StrictCreditLine();
        if (nonEmpty.All(block => block.Split('\n').All(line => credit.IsMatch(line))))
            return new(source, [], Instrumental: true);

        var translations = Read(translated ?? "", out _, token);
        var lines = entries.Select(p => new Line(p.Key, p.Value,
            translations.TryGetValue(p.Key, out var text) && text != p.Value ? text : "")).ToArray();
        return new(source, lines);
    }

    private static SortedDictionary<int, string> Read(string raw, out bool marker, CancellationToken token)
    {
        var grouped = new SortedDictionary<int, List<string>>();
        marker = false;
        int.TryParse(Offset().Match(raw).Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset);
        int pos = 0, rows = 0, totalStamps = 0;
        while (pos <= raw.Length && rows < MaxRows && totalStamps < MaxTimestamps)
        {
            token.ThrowIfCancellationRequested();
            int nl = raw.IndexOf('\n', pos);
            string row = nl < 0 ? raw[pos..] : raw[pos..nl];
            pos = nl < 0 ? raw.Length + 1 : nl + 1;
            rows++;

            var stamps = Timestamp().Matches(row);
            string text = WordTime().Replace(Timestamp().Replace(row, ""), "").Trim().Trim('\uFEFF');
            if (Instrumental().IsMatch(text.Trim('[', ']', '【', '】', '(', ')')))
            {
                marker = true;
                continue;
            }
            foreach (Match stamp in stamps)
            {
                if (totalStamps >= MaxTimestamps) break;
                token.ThrowIfCancellationRequested();
                totalStamps++;
                if (!int.TryParse(stamp.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
                    !int.TryParse(stamp.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int second))
                    continue;
                int fraction = 0;
                if (stamp.Groups[3].Length > 0 &&
                    !int.TryParse(stamp.Groups[3].Value.PadRight(3, '0'), NumberStyles.None, CultureInfo.InvariantCulture, out fraction))
                    continue;
                int ms = Math.Max(0, (minute * 60 + second) * 1000 + fraction - offset);
                if (grouped.TryGetValue(ms, out var list))
                {
                    if (text.Length != 0 && !(list.Count == 1 && list[0] == text))
                        list.Add(text);
                }
                else
                {
                    grouped[ms] = text.Length == 0 ? [] : [text];
                }
            }
        }
        var result = new SortedDictionary<int, string>();
        foreach (var pair in grouped)
        {
            token.ThrowIfCancellationRequested();
            var list = pair.Value;
            result[pair.Key] = list.Count switch
            {
                0 => "",
                1 => list[0],
                _ => string.Join('\n', list),
            };
        }
        return result;
    }
}
