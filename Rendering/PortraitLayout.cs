using System.Globalization;
using System.Text.RegularExpressions;

namespace WorldLyrics.Rendering;

internal readonly record struct PortraitLine(string Text, string? Translation = null);

internal static class PortraitLayout
{
    internal static PortraitLine[] Split(string text, PoseFormation formation, PoseSplit split, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (formation == PoseFormation.Multiline) return [new(text)];
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (split == PoseSplit.Lines || split == PoseSplit.Auto && lines.Length > 1)
            return GroupLines(lines.Select(s => new PortraitLine(s)).ToArray(), limit);

        // Slice the original string at grapheme or word starts so merged phrases retain their separators.
        string value = split == PoseSplit.Graphemes ? string.Join("\n", lines) : lines[0];
        int[] starts = split == PoseSplit.Auto && value.Trim().Any(char.IsWhiteSpace)
            ? Regex.Matches(value, @"\S+").Select(m => m.Index).ToArray()
            : StringInfo.ParseCombiningCharacters(value).Where(i => !char.IsWhiteSpace(value, i)).ToArray();
        int count = Math.Min(limit, starts.Length);
        var blocks = new PortraitLine[count];
        for (int i = 0; i < count; i++)
        {
            int first = i == 0 ? 0 : starts[i * starts.Length / count];
            int end = i+1 == count ? value.Length : starts[(i+1) * starts.Length / count];
            blocks[i] = new(value[first..end]);
        }
        return blocks;
    }

    internal static PortraitLine[] SplitSelected(IReadOnlyList<PortraitLine> lines, PoseFormation formation, PoseSplit split, int limit)
    {
        if (formation == PoseFormation.Multiline) return GroupLines(lines, 1);
        if (split == PoseSplit.Lines || split == PoseSplit.Auto && lines.Count != 1) return GroupLines(lines, limit);
        var all = new List<PortraitLine>();
        foreach (var line in lines)
        {
            var blocks = Split(line.Text, formation, split, limit);
            if (!string.IsNullOrWhiteSpace(line.Translation) && blocks.Length > 0)
            {
                // Keep the complete translation in its original order, partitioning only at word/grapheme boundaries.
                var translated = Split(line.Translation, formation, split, blocks.Length);
                for (int i = 0; i < translated.Length; i++)
                {
                    int at = i * blocks.Length / translated.Length;
                    blocks[at] = blocks[at] with { Translation = translated[i].Text };
                }
            }
            all.AddRange(blocks);
        }
        return all.Count <= limit ? all.ToArray() : GroupLines(all, limit);
    }

    internal static PortraitLine[] GroupLines(IReadOnlyList<PortraitLine> lines, int limit)
    {
        int count = Math.Min(lines.Count, limit);
        var blocks = new PortraitLine[count];
        for (int i = 0; i < count; i++)
        {
            var group = lines.Skip(i * lines.Count / count).Take((i+1)*lines.Count/count - i*lines.Count/count).ToArray();
            string? translation = group.Any(l => !string.IsNullOrEmpty(l.Translation))
                ? string.Join("\n", group.Select(l => l.Translation)).TrimEnd('\n') : null;
            blocks[i] = new(string.Join("\n", group.Select(l => l.Text)), translation);
        }
        return blocks;
    }
}
