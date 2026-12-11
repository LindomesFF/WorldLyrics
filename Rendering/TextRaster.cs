using System.Drawing;

namespace WorldLyrics.Rendering;

// The scene retains this immutable key until a raster setting or the font catalog changes.
internal sealed class Ink(Configuration c, int fontGeneration = 0) : IEquatable<Ink>
{
    public readonly string Font = c.Font;
    public readonly Vector3 Face = c.Color, Halo = c.Glow;
    public readonly float Strength = c.GlowStrength;
    public readonly RasterStyle Raster = c.Raster;

    private readonly int generation = fontGeneration;
    private readonly int hash = HashCode.Combine(c.Font, c.Color, c.Glow, c.GlowStrength, c.Raster, fontGeneration);

    public bool Equals(Ink? other) => ReferenceEquals(this, other) || other != null && hash == other.hash &&
        generation == other.generation && Font == other.Font && Face == other.Face && Halo == other.Halo &&
        Strength == other.Strength && Raster == other.Raster;
    public override bool Equals(object? other) => other is Ink ink && Equals(ink);
    public override int GetHashCode() => hash;

    public bool Matches(Configuration config) => Font == config.Font && Face == config.Color &&
        Halo == config.Glow && Strength == config.GlowStrength && Raster == config.Raster;
}

internal sealed record Pixels(int Width, int Height, Vector2 GlyphSize, byte[] Rgba, float RowSplit = 0, Vector4 InkBounds = default);

internal static class TextRaster
{
    public const int Em = 56;
    internal static readonly Vector2 FaceUvMax = new(1, 0.5f);

    public static Pixels Make(string original, string? translation, Ink ink, FontCatalog fonts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var style = ink.Raster;
        var flags = (style.Bold ? FontStyle.Bold : 0) | (style.Italic ? FontStyle.Italic : 0);
        var layout = fonts.WithFonts(ink.Font, style.TranslationFont, style.TranslationScale, flags,
            (main, second) => GlyphLayout.Create(original, translation, main, second, style, token));
        return Paint(layout, ink, token);
    }

    internal static Pixels Paint(GlyphLayout layout, Ink ink, CancellationToken token, byte[]? sourceRgb = null, bool pattern = false)
    {
        var style = ink.Raster;
        int w = layout.Width, h = layout.Height;
        var rgba = new byte[checked(w * h * 8)];
        float sx = w / layout.Size.X, sy = h / layout.Size.Y;
        bool gradient = style.Rainbow || style.Gradient;
        Composite(layout.Main, ink.Face, gradient, 1);
        if (layout.Translation is { } second)
            Composite(second, style.TranslationOwnColor ? style.TranslationColor : ink.Face,
                      gradient && !style.TranslationOwnColor, style.TranslationOpacity);
        float rowSplit = layout.Translation is { } translated
            ? (layout.Main.Bounds.Bottom + translated.Bounds.Top) / (2 * layout.Size.Y) : 0;
        var inkBounds = MeasureInkBounds(layout);
        return new(w, 2 * h, layout.Size, rgba, rowSplit, inkBounds);

        void Composite(GlyphLayer layer, Vector3 faceColor, bool gradient, float opacity)
        {
            var mask = layer.Alpha;
            var temp = new byte[mask.Length];
            var rim = Dilate(mask, temp, w, h, Math.Max(1, (int)MathF.Round(2 * sx)));
            var halo = (byte[])rim.Clone();
            for (int pass = 0; pass < 3; pass++)
            {
                token.ThrowIfCancellationRequested();
                Blur(halo, temp, w, h, false, 5);
                Blur(temp, halo, w, h, true, 5);
            }
            byte[]? outline = null, narrow = null, shadow = null;
            float outlineRadius = style.OutlineWidth * sx;
            if (style.Outline)
            {
                int radius = (int)outlineRadius;
                narrow = radius == 0 ? mask : Dilate(mask, temp, w, h, radius);
                outline = Dilate(mask, temp, w, h, radius + 1);
            }
            if (style.Shadow)
            {
                shadow = (byte[])mask.Clone();
                for (int pass = 0; pass < 2; pass++)
                {
                    Blur(shadow, temp, w, h, false, 3);
                    Blur(temp, shadow, w, h, true, 3);
                }
            }
            int dx = (int)MathF.Round(style.ShadowX * sx), dy = (int)MathF.Round(style.ShadowY * sy);
            float angle = style.GradientAngle * MathF.PI / 180;
            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var b = layer.Bounds;
            float projection = Math.Max(1, Math.Abs(direction.X) * b.Width + Math.Abs(direction.Y) * b.Height);
            var center = new Vector2(b.X + b.Width / 2, b.Y + b.Height / 2);
            var pixelStep = new Vector2(direction.X / sx, direction.Y / sy);
            float first = Vector2.Dot(center, direction) - projection / 2;
            if (gradient && style.Rainbow)
            {
                // Font layout includes bearings, line leading and sometimes ellipsis space.
                // Fit the complete spectrum to the painted glyphs, also for diagonal angles.
                float min = float.PositiveInfinity, max = float.NegativeInfinity;
                for (int y = 0; y < h; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < w; x++)
                    {
                        if (mask[y*w+x] < 128) continue;
                        float along = (x + 0.5f)*pixelStep.X + (y + 0.5f)*pixelStep.Y;
                        min = Math.Min(min, along);
                        max = Math.Max(max, along);
                    }
                }
                if (max > min) { first = min; projection = max - min; }
            }
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    float face = mask[i] / 255f;
                    float edge = rim[i] / 255f * (1 - face);
                    float glow = Math.Min(1, halo[i] / 255f * ink.Strength * 2) * (1 - face - edge);

                    var color = faceColor;
                    if (gradient && face > 0)
                    {
                        float along = (x + 0.5f)*pixelStep.X + (y + 0.5f)*pixelStep.Y;
                        float t = Math.Clamp((along - first) / projection, 0, 1);
                        color = style.Rainbow ? Spectrum(t) : Vector3.Lerp(color, style.GradientEnd, t);
                    }
                    if (sourceRgb != null)
                        color *= new Vector3(sourceRgb[i*3], sourceRgb[i*3+1], sourceRgb[i*3+2]) / 255f;
                    // Build from the halo up: the offset shadow can darken even a saturated glow.
                    float shade = shadow != null && (uint)(x - dx) < (uint)w && (uint)(y - dy) < (uint)h
                        ? shadow[(y - dy) * w + x - dx] / 255f * style.ShadowOpacity : 0;
                    float stroke = outline == null ? 0 : float.Lerp(narrow![i], outline[i], outlineRadius % 1) / 255f;
                    float behindStroke = 1 - stroke;
                    float exterior = (1 - face - edge) * behindStroke;
                    float haloWeight = glow * (1 - shade) * behindStroke;
                    float shadeWeight = shade * exterior;
                    var premult = color * face + style.OutlineColor * (stroke * (1 - face))
                                + ink.Halo * (0.36f * edge * behindStroke + haloWeight) + style.ShadowColor * shadeWeight;
                    float a = face + stroke * (1 - face) + edge * behindStroke + haloWeight + shadeWeight;
                    if (a > 0) Over(rgba, 4 * i, premult * opacity, a * opacity);
                    float light = (face + 0.65f * edge + 0.30f * glow) * opacity;
                    if (light <= 0) continue;
                    int k = mask.Length * 4 + 4 * i;
                    rgba[k] = rgba[k + 1] = rgba[k + 2] = 255;
                    rgba[k + 3] = Channel(light + rgba[k + 3] / 255f * (1 - light));
                }
            }
        }
    }

    // sRGB stops keep yellow and cyan bright and lift the darker blue and violet glyphs.
    private static readonly Vector3[] SpectrumStops =
    [
        new(1, .42f, .46f), new(1, .67f, .35f), new(1, .91f, .39f), new(.39f, .90f, .54f),
        new(.32f, .89f, .95f), new(.40f, .60f, 1), new(.77f, .48f, 1),
    ];

    private static Vector3 Spectrum(float t)
    {
        float position = t * (SpectrumStops.Length - 1);
        int i = Math.Min((int)position, SpectrumStops.Length - 2);
        return Vector3.Lerp(SpectrumStops[i], SpectrumStops[i + 1], position - i);
    }

    private static void Over(byte[] rgba, int i, Vector3 premult, float alpha)
    {
        float behind = rgba[i + 3] / 255f * (1 - alpha);
        float total = alpha + behind;
        var rgb = (premult + new Vector3(rgba[i], rgba[i + 1], rgba[i + 2]) * (behind / 255f)) / total;
        rgba[i] = Channel(rgb.X);
        rgba[i + 1] = Channel(rgb.Y);
        rgba[i + 2] = Channel(rgb.Z);
        rgba[i + 3] = Channel(total);
    }

    private static Vector4 MeasureInkBounds(GlyphLayout layout)
    {
        int w = layout.Width, h = layout.Height;
        var main = layout.Main.Alpha;
        var trans = layout.Translation?.Alpha;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x;
                if (main[i] < 24 && (trans == null || trans[i] < 24)) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX >= minX && maxY >= minY)
        {
            float left = (minX / (float)w) * 2f - 1f;
            float right = ((maxX + 1) / (float)w) * 2f - 1f;
            float top = 1f - (minY / (float)h) * 2f;
            float bottom = 1f - ((maxY + 1) / (float)h) * 2f;
            return new(left, bottom, right, top);
        }
        var c = layout.Content;
        float fbLeft = (c.Left / layout.Size.X) * 2f - 1f;
        float fbRight = (c.Right / layout.Size.X) * 2f - 1f;
        float fbTop = 1f - (c.Top / layout.Size.Y) * 2f;
        float fbBottom = 1f - (c.Bottom / layout.Size.Y) * 2f;
        return new(fbLeft, fbBottom, fbRight, fbTop);
    }

    private static byte[] Dilate(byte[] src, byte[] temp, int w, int h, int radius)
    {
        var result = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte peak = 0;
                for (int k = Math.Max(0, x - radius); k <= Math.Min(w - 1, x + radius); k++)
                    peak = Math.Max(peak, src[y * w + k]);
                temp[y * w + x] = peak;
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte peak = 0;
                for (int k = Math.Max(0, y - radius); k <= Math.Min(h - 1, y + radius); k++)
                    peak = Math.Max(peak, temp[k * w + x]);
                result[y * w + x] = peak;
            }
        return result;
    }

    private static byte Channel(float v) => (byte)Math.Clamp((int)(v * 255 + 0.5f), 0, 255);
    private static void Blur(byte[] src, byte[] dst, int w, int h, bool vertical, int radius)
    {
        int diameter = 2 * radius + 1;
        int lines = vertical ? w : h, length = vertical ? h : w, stride = vertical ? w : 1;
        for (int line = 0; line < lines; line++)
        {
            int start = vertical ? line : line * w, sum = 0;
            for (int k = 0; k <= radius; k++) sum += src[start + k * stride];
            for (int p = 0; p < length; p++)
            {
                dst[start + p * stride] = (byte)((sum + radius) / diameter);
                if (p >= radius) sum -= src[start + (p - radius) * stride];
                if (p + radius + 1 < length) sum += src[start + (p + radius + 1) * stride];
            }
        }
    }
}
