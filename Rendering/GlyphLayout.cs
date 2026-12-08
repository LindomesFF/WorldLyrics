using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace WorldLyrics.Rendering;

// Coordinates here are in unscaled em pixels. Density changes texture resolution only.
internal sealed record GlyphLayer(byte[] Alpha, RectangleF Bounds);
internal sealed record GlyphLayout(int Width, int Height, Vector2 Size, RectangleF Content,
                                   GlyphLayer Main, GlyphLayer? Translation)
{
    private const int MaxWidth = 1400, MaxHeight = 320;
    private sealed record Row(string Text, float Width, float Top, string[]? Elements, float[]? Advances);
    private sealed record Block(List<Row> Rows, float Width, float Height, string? NativeText = null);

    internal static GlyphLayout Create(string original, string? translation, Font mainFont, Font translationFont,
                                        RasterStyle style, CancellationToken token)
    {
        using var surface = new Bitmap(1, 1);
        using var g = Graphics.FromImage(surface);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var format = StringFormat.GenericTypographic;
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        using var centered = new StringFormat
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.LineLimit, Trimming = StringTrimming.EllipsisCharacter,
        };
        float gap = style.LineSpacing;
        bool bilingual = !string.IsNullOrEmpty(translation);
        float mainLimit = bilingual
            ? MaxHeight - MathF.Ceiling(g.MeasureString("Ag", translationFont).Height) - Math.Max(0, gap) - 2
            : MaxHeight;
        var main = Arrange(original, mainFont, mainLimit);
        var second = bilingual ? Arrange(translation!, translationFont, MaxHeight - main.Height - gap) : null;
        float secondTop = main.Height + gap;
        float width = Math.Clamp(MathF.Ceiling(Math.Max(main.Width, second?.Width ?? 0)) + 2, 1, MaxWidth);
        float height = Math.Clamp(MathF.Ceiling(second == null ? main.Height : secondTop + second.Height) + 2, 1, MaxHeight);
        float adornment = style.Decoration == DecorationKind.None ? 0 : style.DecorationPadding + style.DecorationWidth + 5;
        float shadow = style.Shadow ? Math.Max(Math.Abs(style.ShadowX), Math.Abs(style.ShadowY)) + 10 : 0;
        int pad = (int)Math.Ceiling(Math.Max(20, Math.Max(adornment, shadow)));
        var size = new Vector2(width + 2 * pad, height + 2 * pad);
        float density = Math.Min(1, MathF.Sqrt((TextureCache.CardBudget / WorldScene.Capacity) / (8f * size.X * size.Y)));
        int w = Math.Max(1, (int)(size.X * density)), h = Math.Max(1, (int)(size.Y * density));
        var content = new RectangleF(pad, pad, width, height);
        return new(w, h, size, content, Paint(main, mainFont, 0),
                   second == null ? null : Paint(second, translationFont, secondTop));

        Block Arrange(string input, Font font, float limit)
        {
            var rows = new List<Row>();
            float rowHeight = font.GetHeight(g), top = 0, widest = 1;
            // Cap before Unicode segmentation, including a grapheme crossing the cut.
            if (input.Length > 768)
            {
                string prefix = input[..768];
                int[] boundaries = StringInfo.ParseCombiningCharacters(prefix);
                input = prefix[..boundaries[^1]] + "…";
            }
            if (style.LetterSpacing == 0 && gap == 0)
            {
                // Keep the original GDI+ shaping, wrapping, centering and ellipsis for default typography.
                var measured = g.MeasureString(input, font, new SizeF(MaxWidth, limit), centered);
                return new(rows, Math.Min(MaxWidth, measured.Width), Math.Min(limit, measured.Height), input);
            }
            foreach (var line in input.ReplaceLineEndings("\n").Split('\n'))
            {
                token.ThrowIfCancellationRequested();
                var starts = StringInfo.ParseCombiningCharacters(line);
                string[]? elements = null;
                float[]? advances = null;
                if (style.LetterSpacing != 0)
                {
                    elements = new string[starts.Length];
                    advances = new float[starts.Length];
                    for (int i = 0; i < starts.Length; i++)
                    {
                        elements[i] = line[starts[i]..End(i + 1)];
                        advances[i] = Math.Max(1, Measure(elements[i]) + style.LetterSpacing);
                    }
                }
                int at = 0;
                do
                {
                    if (rows.Count > 0 && top + rowHeight > limit)
                        return new(rows, widest + font.Size / 3, rows[^1].Top + rowHeight);
                    int count = starts.Length - at;
                    // Fit whole text elements, preserving shaping of each untracked run.
                    int lo = count == 0 ? 0 : 1, hi = count;
                    while (lo < hi)
                    {
                        int mid = (lo + hi + 1) / 2;
                        if (Width(at, mid) <= MaxWidth - 4) lo = mid;
                        else hi = mid - 1;
                    }
                    if (lo < count)
                    {
                        for (int k = lo; k > 1; --k)
                            if (char.IsWhiteSpace(line[starts[at + k - 1]])) { lo = k; break; }
                    }
                    float rowWidth = Width(at, lo);
                    rows.Add(new(line[End(at)..End(at + lo)], rowWidth, top,
                                 elements?[at..(at + lo)], advances?[at..(at + lo)]));
                    widest = Math.Max(widest, rowWidth);
                    top += Math.Max(1, rowHeight + gap);
                    at += lo;
                } while (at < starts.Length);

                int End(int i) => i == starts.Length ? line.Length : starts[i];
                float Width(int start, int count)
                {
                    if (count == 0) return 0;
                    if (advances == null) return Measure(line[End(start)..End(start + count)]);
                    float sum = -style.LetterSpacing;
                    foreach (float advance in advances.AsSpan(start, count)) sum += advance;
                    return sum;
                }
            }
            return new(rows, widest + font.Size / 3, rows[^1].Top + rowHeight);

            float Measure(string text) => g.MeasureString(text, font, PointF.Empty, format).Width;
        }

        GlyphLayer Paint(Block block, Font font, float offset)
        {
            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var canvas = Graphics.FromImage(bmp))
            {
                canvas.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                canvas.ScaleTransform(w / size.X, h / size.Y);
                if (block.NativeText != null)
                {
                    var bounds = new RectangleF(pad, pad + offset, width, Math.Min(height, MathF.Ceiling(block.Height) + 2));
                    canvas.DrawString(block.NativeText, font, Brushes.White, bounds, centered);
                }
                foreach (var row in block.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    float x = pad + (width - row.Width) * 0.5f, y = pad + offset + row.Top;
                    if (row.Elements == null) canvas.DrawString(row.Text, font, Brushes.White, x, y, format);
                    else for (int i = 0; i < row.Elements.Length; i++)
                    {
                        canvas.DrawString(row.Elements[i], font, Brushes.White, x, y, format);
                        x += row.Advances![i];
                    }
                }
            }
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var mask = new byte[w * h];
            try
            {
                unsafe
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = (byte*)data.Scan0 + y * data.Stride;
                        for (int x = 0; x < w; x++) mask[y * w + x] = row[4 * x + 3];
                    }
                }
            }
            finally { bmp.UnlockBits(data); }
            return new(mask, new RectangleF(pad + (width - block.Width) / 2, pad + offset, block.Width, block.Height));
        }
    }
}
