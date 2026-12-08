namespace WorldLyrics.Rendering;

internal readonly record struct InstrumentalCue(bool Title, bool Pattern)
{
    internal static InstrumentalCue Due(Configuration c, double now, double? lastTitle, double? lastPattern, float traveled)
    {
        bool title = c.ShowsTitles && (lastTitle == null || c.Repeat &&
            (now - lastTitle >= c.RepeatSeconds || c.RepeatMeters > 0 && traveled >= c.RepeatMeters));
        // Fixed spawn modes reuse the same spot. Let a repeated title finish fading in before replacing it.
        bool titleVisible = c.ShowsTitles && lastTitle.HasValue && now - lastTitle < c.FadeIn + 0.5f;
        bool pattern = c.ShowsPatterns && !title && !titleVisible && (lastPattern == null || now - lastPattern >= c.PatternInterval);
        return new(title, pattern);
    }
}

internal sealed record PatternCard(ParticleShape Shape, string Texture, float Scale)
{
    internal static readonly ParticleShape[] Geometry = Enum.GetValues<ParticleShape>()
        .Where(shape => shape != ParticleShape.CustomPng).ToArray();

    internal static PatternCard Select(Configuration c)
    {
        var shape = c.PatternSource switch
        {
            PatternSource.RandomGeometry => Geometry[Random.Shared.Next(Geometry.Length)],
            PatternSource.BuiltIn => c.PatternShape,
            PatternSource.LocalPng => ParticleShape.CustomPng,
            _ => c.Dynamics.Shape,
        };
        string name = shape != ParticleShape.CustomPng ? "" :
            c.PatternSource == PatternSource.LocalPng ? c.PatternTexture : c.Dynamics.ParticleTexture;
        return new(shape, name, c.PatternScale);
    }

    internal PatternCard Checked()
    {
        if (!Enum.IsDefined(Shape) || Texture != "" && (Shape != ParticleShape.CustomPng ||
            !DynamicStyle.PlainPngName(Texture))) throw new FormatException();
        return this with { Scale = StyleLimits.Number(Scale, 0.6f, 3) };
    }
}
