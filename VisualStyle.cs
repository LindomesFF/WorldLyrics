namespace WorldLyrics;

internal enum FillMode { Solid, Gradient, Rainbow }

public enum DecorationKind
{
    None = 0,
    Rules = 1, // Legacy retired simple decoration; repaired to None.
    Ruler = 2, // Legacy retired simple decoration; repaired to None.
    SoftBar = 3, // Legacy retired simple decoration; repaired to None.
    OrbitalSingle = 4,
    OnsetSingle = 5,
    OrbitalDual = 6,
    TuningPinDual = 7,
    ResonanceDual = 8,
}

[Serializable]
public sealed record RasterStyle
{
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public float LetterSpacing { get; init; }
    public float LineSpacing { get; init; }
    public string TranslationFont { get; init; } = "";
    public float TranslationScale { get; init; } = 0.72f;
    public bool TranslationOwnColor { get; init; }
    public Vector3 TranslationColor { get; init; } = Vector3.One;
    public float TranslationOpacity { get; init; } = 1;
    public bool Gradient { get; init; }
    public bool Rainbow { get; init; }
    public Vector3 GradientEnd { get; init; } = Vector3.One;
    public float GradientAngle { get; init; }
    public bool Outline { get; init; }
    public Vector3 OutlineColor { get; init; } = Vector3.Zero;
    public float OutlineWidth { get; init; } = 2;
    public bool Shadow { get; init; } = true;
    public Vector3 ShadowColor { get; init; } = Vector3.Zero;
    public float ShadowX { get; init; } = 3;
    public float ShadowY { get; init; } = 4;
    public float ShadowOpacity { get; init; } = 0.55f;
    public DecorationKind Decoration { get; init; } = DecorationKind.None;
    public Vector3 DecorationColor { get; init; } = Vector3.One;
    public float DecorationWidth { get; init; } = 1.5f;
    public float DecorationRadius { get; init; } = 4;
    public float DecorationPadding { get; init; } = 8;
    public float DecorationOpacity { get; init; } = 0.35f;

    internal FillMode Fill => Rainbow ? FillMode.Rainbow : Gradient ? FillMode.Gradient : FillMode.Solid;
    internal RasterStyle WithFill(FillMode mode) => this with
    {
        Gradient = mode == FillMode.Gradient, Rainbow = mode == FillMode.Rainbow,
    };

    internal static bool IsActiveDecoration(DecorationKind kind) =>
        kind is DecorationKind.None or (>= DecorationKind.OrbitalSingle and <= DecorationKind.ResonanceDual);

    internal static DecorationKind SanitizeDecoration(DecorationKind kind, bool repair) =>
        IsActiveDecoration(kind) ? kind :
        Enum.IsDefined(kind) || repair ? DecorationKind.None : throw new FormatException();

    internal RasterStyle Checked(bool repair = false) => this with
    {
        Gradient = Gradient && !Rainbow,
        LetterSpacing = StyleLimits.Number(LetterSpacing, -3, 20, repair),
        LineSpacing = StyleLimits.Number(LineSpacing, -8, 32, repair),
        TranslationFont = StyleLimits.FontName(TranslationFont, "", repair),
        TranslationScale = StyleLimits.Number(TranslationScale, 0.5f, 1.2f, repair),
        TranslationColor = StyleLimits.Rgb(TranslationColor, repair),
        TranslationOpacity = StyleLimits.Number(TranslationOpacity, 0.3f, 1, repair),
        GradientEnd = StyleLimits.Rgb(GradientEnd, repair),
        GradientAngle = StyleLimits.Number(GradientAngle, 0, 360, repair),
        OutlineColor = StyleLimits.Rgb(OutlineColor, repair),
        OutlineWidth = StyleLimits.Number(OutlineWidth, 0.5f, 8, repair),
        ShadowColor = StyleLimits.Rgb(ShadowColor, repair),
        ShadowX = StyleLimits.Number(ShadowX, -20, 20, repair),
        ShadowY = StyleLimits.Number(ShadowY, -20, 20, repair),
        ShadowOpacity = StyleLimits.Number(ShadowOpacity, 0, 1, repair),
        Decoration = SanitizeDecoration(Decoration, repair),
        DecorationColor = StyleLimits.Rgb(DecorationColor, repair),
        DecorationWidth = StyleLimits.Number(DecorationWidth, 0.5f, 12, repair),
        DecorationRadius = StyleLimits.Number(DecorationRadius, 0, 32, repair),
        DecorationPadding = StyleLimits.Number(DecorationPadding, 0, 32, repair),
        DecorationOpacity = StyleLimits.Number(DecorationOpacity, 0, 1, repair),
    };
}

[Serializable]
public sealed record VisualStyle(Vector3 Color, Vector3 Glow, float GlowStrength, bool Extrusion,
                                 float Thickness, int ExtrusionLayers, bool Particles, int ParticleCount)
{
    public float Opacity { get; init; } = 1f;
    public bool DistanceFade { get; init; }
    public const string DefaultFont = "Microsoft YaHei UI";
    internal const int MaxParticles = 80;
    public string Font { get; init; } = DefaultFont;
    public RasterStyle Raster { get; init; } = new();
    public bool ReadableBackface { get; init; } = true;
    public bool Hover { get; init; } = true;
    public bool Shatter { get; init; } = true;
    public float ShatterStrength { get; init; } = 1;
    public DynamicStyle Dynamics { get; init; } = new();
    public EntryEffect EntryEffect { get; init; } = EntryEffect.SmoothFade;
    public bool LyricSweep { get; init; } = true;
    public bool AmbientStars { get; init; } = true;
    public float TextHeight { get; init; } = 0.85f;
    public float FadeIn { get; init; } = 0.4f;
    public float FadeOut { get; init; } = 0.6f;
    public float Hold { get; init; } = 8;

    internal static VisualStyle Capture(Configuration c) =>
        new(c.Color, c.Glow, c.GlowStrength, c.Extrusion, c.Thickness, c.ExtrusionLayers, c.Particles, c.ParticleCount)
        {
            Opacity = c.Opacity,
            DistanceFade = c.DistanceFade,
            Font = c.Font,
            Raster = c.Raster,
            ReadableBackface = c.ReadableBackface,
            Hover = c.Hover,
            Shatter = c.Shatter,
            ShatterStrength = c.ShatterStrength,
            Dynamics = c.Dynamics,
            EntryEffect = c.EntryEffect,
            LyricSweep = c.LyricSweep,
            AmbientStars = c.AmbientStars,
            TextHeight = c.TextHeight,
            FadeIn = c.FadeIn,
            FadeOut = c.FadeOut,
            Hold = c.Hold,
        };

    internal VisualStyle UpgradeAppearance() => this with
    {
        Dynamics = Dynamics.UpgradeAppearance() with { Interaction = Shatter ? Dynamics.Interaction : InteractionMode.None },
    };

    internal VisualStyle WithLegacyInteraction() => this with
    {
        Dynamics = (Dynamics ?? new()) with { Interaction = Shatter ? InteractionMode.Shatter : InteractionMode.None },
    };

    internal void Apply(Configuration c)
    {
        c.Color = Color;
        c.Glow = Glow;
        c.GlowStrength = GlowStrength;
        c.Extrusion = Extrusion;
        c.Thickness = Thickness;
        c.ExtrusionLayers = ExtrusionLayers;
        c.Particles = Particles;
        c.ParticleCount = ParticleCount;
        c.Opacity = Opacity;
        c.DistanceFade = DistanceFade;
        c.Font = Font;
        c.Raster = Raster;
        c.ReadableBackface = ReadableBackface;
        c.Hover = Hover;
        c.Shatter = Shatter;
        c.ShatterStrength = ShatterStrength;
        c.Dynamics = Dynamics;
        c.EntryEffect = EntryEffect;
        c.LyricSweep = LyricSweep;
        c.AmbientStars = AmbientStars;
        c.TextHeight = TextHeight;
        c.FadeIn = FadeIn;
        c.FadeOut = FadeOut;
        c.Hold = Hold;
    }

    // V4 presets stored eight fields. Fill the newly captured fields from the user's active setup.
    internal VisualStyle UpgradeFromV4(VisualStyle active) => active with
    {
        Color = Color,
        Glow = Glow,
        GlowStrength = GlowStrength,
        Extrusion = Extrusion,
        Thickness = Thickness,
        ExtrusionLayers = ExtrusionLayers,
        Particles = Particles,
        ParticleCount = ParticleCount,
    };

    internal VisualStyle Checked(bool repair = false) => this with
    {
        Color = StyleLimits.Rgb(Color, repair),
        Glow = StyleLimits.Rgb(Glow, repair),
        GlowStrength = StyleLimits.Number(GlowStrength, 0, 2, repair),
        Thickness = StyleLimits.Number(Thickness, 0.02f, 0.45f, repair),
        ExtrusionLayers = Math.Clamp(ExtrusionLayers, 2, 8),
        ParticleCount = Math.Clamp(ParticleCount, 0, MaxParticles),
        Opacity = StyleLimits.Number(Opacity, 0.15f, 1, repair),
        Font = StyleLimits.FontName(Font, DefaultFont, repair),
        Raster = Raster?.Checked(repair) ?? (repair ? new() : throw new FormatException()),
        ShatterStrength = StyleLimits.Number(ShatterStrength, 0.25f, 2, repair),
        Dynamics = Dynamics?.Checked(repair) ?? (repair ? new() : throw new FormatException()),
        EntryEffect = Enum.IsDefined(EntryEffect) ? EntryEffect : repair ? EntryEffect.SmoothFade : throw new FormatException(),
        TextHeight = StyleLimits.Number(TextHeight, 0.2f, 2, repair),
        FadeIn = StyleLimits.Number(FadeIn, 0.05f, 3, repair),
        FadeOut = StyleLimits.Number(FadeOut, 0.05f, 3, repair),
        Hold = StyleLimits.Number(Hold, 1, 30, repair),
    };
}

internal static class StyleLimits
{
    internal static float Number(float value, float min, float max, bool repair = false) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : repair ? min : throw new FormatException();

    internal static Vector3 Rgb(Vector3 value, bool repair = false) =>
        new(Number(value.X, 0, 1, repair), Number(value.Y, 0, 1, repair), Number(value.Z, 0, 1, repair));

    internal static bool Fits(string? value, int chars, int bytes) =>
        value != null && value.Length <= chars && !value.Contains('\0') &&
        IsValidUtf16(value) && System.Text.Encoding.UTF8.GetByteCount(value) <= bytes;

    private static bool IsValidUtf16(ReadOnlySpan<char> value)
    {
        while (!value.IsEmpty)
        {
            if (System.Text.Rune.DecodeFromUtf16(value, out _, out int n) != System.Buffers.OperationStatus.Done) return false;
            value = value[n..];
        }
        return true;
    }

    internal static string FontName(string? value, string fallback, bool repair = false)
    {
        if (!Fits(value, 160, 640) || value!.Any(char.IsControl)) return repair ? fallback : throw new FormatException();
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}
