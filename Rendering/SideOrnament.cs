using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;

namespace WorldLyrics.Rendering;

internal static class SideOrnament
{
    internal const int ZoneWidth = 224, ZoneHeight = 420, Gutter = 12;
    internal const int AtlasHeight = 3 * ZoneHeight + 2 * Gutter;
    internal const float AspectRatio = (float)ZoneWidth / ZoneHeight;

    private const float HalfTexelX = 0.5f / ZoneWidth;
    private const float HalfTexelY = 0.5f / AtlasHeight;
    internal static readonly Vector2 EtchUvMin = new(HalfTexelX, HalfTexelY);
    internal static readonly Vector2 EtchUvMax = new(1f - HalfTexelX, (ZoneHeight - 0.5f) / AtlasHeight);
    internal static readonly Vector2 BodyUvMin = new(HalfTexelX, (ZoneHeight + Gutter + 0.5f) / AtlasHeight);
    internal static readonly Vector2 BodyUvMax = new(1f - HalfTexelX, (2 * ZoneHeight + Gutter - 0.5f) / AtlasHeight);
    internal static readonly Vector2 CoreUvMin = new(HalfTexelX, (2 * (ZoneHeight + Gutter) + 0.5f) / AtlasHeight);
    internal static readonly Vector2 CoreUvMax = new(1f - HalfTexelX, (3 * ZoneHeight + 2 * Gutter - 0.5f) / AtlasHeight);

    private static readonly Vector3[] OpalStops =
    [
        new(1.00f, 0.46f, 0.58f),
        new(1.00f, 0.76f, 0.40f),
        new(0.98f, 0.95f, 0.52f),
        new(0.42f, 0.95f, 0.76f),
        new(0.44f, 0.84f, 1.00f),
        new(0.82f, 0.58f, 1.00f),
    ];

    internal enum VisualMode : byte
    {
        Idle = 0,
        PoorDim = 1,
        ColorPulse = 2,
        RainbowFlow = 3,
    }

    internal readonly record struct OrnamentState(
        VisualMode Mode,
        Vector3 BodyColor,
        Vector3 CoreColor,
        float BodyAlpha,
        float CoreAlpha,
        float EtchAlpha,
        float PulseWeight,
        float ScalePulse,
        float Phase);

    private readonly record struct CurveSegment(Vector2 A, Vector2 B, float T0, float T1, float MinX, float MinY, float MaxX, float MaxY);

    private sealed class TaperedCurve
    {
        public readonly CurveSegment[] Segments;
        public readonly float MaxRadius, Weight;
        private readonly float minX, minY, maxX, maxY;
        private readonly Func<float, float> radiusAt;

        public TaperedCurve(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float maxRadius, Func<float, float> radiusProfile, float weight = 1f, int steps = 48)
        {
            MaxRadius = maxRadius;
            Weight = weight;
            radiusAt = radiusProfile;
            Segments = new CurveSegment[steps];
            float bx0 = float.PositiveInfinity, by0 = float.PositiveInfinity;
            float bx1 = float.NegativeInfinity, by1 = float.NegativeInfinity;
            var prev = p0;
            for (int i = 1; i <= steps; i++)
            {
                float t0 = (i - 1f) / steps;
                float t1 = (float)i / steps;
                var next = EvalBezier(p0, p1, p2, p3, t1);
                float pad = maxRadius + 0.04f;
                float sx0 = MathF.Min(prev.X, next.X) - pad, sy0 = MathF.Min(prev.Y, next.Y) - pad;
                float sx1 = MathF.Max(prev.X, next.X) + pad, sy1 = MathF.Max(prev.Y, next.Y) + pad;
                Segments[i - 1] = new(prev, next, t0, t1, sx0, sy0, sx1, sy1);
                bx0 = MathF.Min(bx0, sx0); by0 = MathF.Min(by0, sy0);
                bx1 = MathF.Max(bx1, sx1); by1 = MathF.Max(by1, sy1);
                prev = next;
            }
            minX = bx0; minY = by0; maxX = bx1; maxY = by1;
        }

        public TaperedCurve(ReadOnlySpan<Vector2> points, float maxRadius, Func<float, float> radiusProfile, float weight = 1f)
        {
            MaxRadius = maxRadius;
            Weight = weight;
            radiusAt = radiusProfile;
            int count = points.Length - 1;
            Segments = new CurveSegment[count];
            float totalLen = 0;
            Span<float> cum = stackalloc float[points.Length];
            cum[0] = 0;
            for (int i = 0; i < count; i++)
            {
                totalLen += Vector2.Distance(points[i], points[i + 1]);
                cum[i + 1] = totalLen;
            }
            totalLen = MathF.Max(0.0001f, totalLen);
            float bx0 = float.PositiveInfinity, by0 = float.PositiveInfinity;
            float bx1 = float.NegativeInfinity, by1 = float.NegativeInfinity;
            float pad = maxRadius + 0.04f;
            for (int i = 0; i < count; i++)
            {
                var a = points[i];
                var b = points[i + 1];
                float sx0 = MathF.Min(a.X, b.X) - pad, sy0 = MathF.Min(a.Y, b.Y) - pad;
                float sx1 = MathF.Max(a.X, b.X) + pad, sy1 = MathF.Max(a.Y, b.Y) + pad;
                Segments[i] = new(a, b, cum[i] / totalLen, cum[i + 1] / totalLen, sx0, sy0, sx1, sy1);
                bx0 = MathF.Min(bx0, sx0); by0 = MathF.Min(by0, sy0);
                bx1 = MathF.Max(bx1, sx1); by1 = MathF.Max(by1, sy1);
            }
            minX = bx0; minY = by0; maxX = bx1; maxY = by1;
        }

        public float Sample(Vector2 p, float aa)
        {
            if (p.X < minX || p.X > maxX || p.Y < minY || p.Y > maxY) return 0f;
            float best = 0f;
            for (int i = 0; i < Segments.Length; i++)
            {
                ref readonly var s = ref Segments[i];
                if (p.X < s.MinX || p.X > s.MaxX || p.Y < s.MinY || p.Y > s.MaxY) continue;
                var ab = s.B - s.A;
                float lenSq = ab.LengthSquared();
                float u = lenSq > 1e-8f ? Math.Clamp(Vector2.Dot(p - s.A, ab) / lenSq, 0f, 1f) : 0f;
                float dist = Vector2.Distance(p, s.A + ab * u);
                float t = float.Lerp(s.T0, s.T1, u);
                float r = MaxRadius * radiusAt(t);
                if (dist >= r + aa) continue;
                float edge = SmoothStep(r + aa, MathF.Max(0f, r - aa), dist);
                float ridge = r > 1e-4f ? 0.84f + 0.16f * SmoothStep(r, 0f, dist) : 1f;
                float val = edge * ridge * Weight;
                if (val > best) best = val;
            }
            return best;
        }
    }

    private static Vector2 EvalBezier(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
    {
        float u = 1f - t;
        return u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3;
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (MathF.Abs(edge1 - edge0) < 1e-6f) return x >= edge1 ? 1f : 0f;
        return Smooth((x - edge0) / (edge1 - edge0));
    }

    private static float SineTaper(float t, float power = 0.85f) =>
        MathF.Pow(MathF.Max(0f, MathF.Sin(MathF.PI * Math.Clamp(t, 0f, 1f))), power);

    private static float AsymmetricTaper(float t, float peakAt, float power = 0.9f)
    {
        t = Math.Clamp(t, 0f, 1f);
        float mapped = t < peakAt ? 0.5f * (t / MathF.Max(0.01f, peakAt)) : 0.5f + 0.5f * ((t - peakAt) / MathF.Max(0.01f, 1f - peakAt));
        return SineTaper(mapped, power);
    }

    private static float SampleDot(Vector2 p, Vector2 center, float radius, float aa, float weight = 1f, float ringRadius = 0f, float ringWidth = 0f, float ringWeight = 0.45f)
    {
        float d = Vector2.Distance(p, center);
        float core = SmoothStep(radius + aa, MathF.Max(0f, radius - aa), d) * weight;
        if (ringRadius <= 0f) return core;
        float rd = MathF.Abs(d - ringRadius);
        float ring = SmoothStep(ringWidth + aa, MathF.Max(0f, ringWidth - aa), rd) * ringWeight;
        return MathF.Max(core, ring);
    }

    private static float SampleFacetedStar(Vector2 p, Vector2 center, float reachLeft, float reachRight, float reachUp, float reachDown,
                                           float exponent, float aa, bool facetShade = true)
    {
        float dx = p.X - center.X;
        float dy = p.Y - center.Y;
        float rx = dx >= 0f ? reachRight : reachLeft;
        float ry = dy >= 0f ? reachDown : reachUp;
        if (MathF.Abs(dx) > rx + aa * 2f || MathF.Abs(dy) > ry + aa * 2f) return 0f;

        float nx = MathF.Abs(dx) / MathF.Max(1e-4f, rx);
        float ny = MathF.Abs(dy) / MathF.Max(1e-4f, ry);
        const float eps = 1.5e-3f;
        float px = MathF.Pow(nx + eps, exponent);
        float py = MathF.Pow(ny + eps, exponent);
        float f = px + py - 1f;
        float gx = exponent * MathF.Pow(nx + eps, exponent - 1f) / MathF.Max(1e-4f, rx);
        float gy = exponent * MathF.Pow(ny + eps, exponent - 1f) / MathF.Max(1e-4f, ry);
        float grad = MathF.Sqrt(gx * gx + gy * gy);
        float dist = f / MathF.Max(1e-4f, grad);
        float cov = SmoothStep(aa, -aa, dist);
        if (cov <= 0f || !facetShade) return cov;

        float tableDist = (nx / 0.30f + ny / 0.30f - 1f) * 0.12f;
        float table = SmoothStep(aa, -aa, tableDist);
        float quadrant = dx * dy >= 0f ? 0.98f : 0.80f;
        return cov * float.Lerp(quadrant, 1f, table);
    }

    internal static Pixels Make(DecorationKind kind)
    {
        var body = new float[ZoneWidth * ZoneHeight];
        var core = new float[ZoneWidth * ZoneHeight];
        BuildShapes(kind, out var bodyCurves, out var coreCurves, out var extraSampler);

        // Aspect-corrected normalized space: x in [-AspectRatio, +AspectRatio], y in [-1, +1]
        // so circles, 45-degree chamfers, and stroke widths remain optically isotropic.
        float pixelSize = 2f / ZoneHeight;
        float aa = pixelSize * 0.65f;
        ReadOnlySpan<Vector2> subpixels =
        [
            new(-0.375f, -0.125f),
            new( 0.125f, -0.375f),
            new(-0.125f,  0.375f),
            new( 0.375f,  0.125f),
        ];

        for (int y = 0; y < ZoneHeight; y++)
        {
            for (int x = 0; x < ZoneWidth; x++)
            {
                float bSum = 0f, cSum = 0f;
                for (int s = 0; s < subpixels.Length; s++)
                {
                    float px = ((x + 0.5f + subpixels[s].X) / ZoneWidth * 2f - 1f) * AspectRatio;
                    float py = (y + 0.5f + subpixels[s].Y) / ZoneHeight * 2f - 1f;
                    var pt = new Vector2(px, py);

                    float bVal = 0f, cVal = 0f;
                    for (int i = 0; i < bodyCurves.Length; i++)
                        bVal = MathF.Max(bVal, bodyCurves[i].Sample(pt, aa));
                    for (int i = 0; i < coreCurves.Length; i++)
                        cVal = MathF.Max(cVal, coreCurves[i].Sample(pt, aa));

                    extraSampler(pt, aa, ref bVal, ref cVal);
                    bSum += Math.Clamp(bVal, 0f, 1f);
                    cSum += Math.Clamp(cVal, 0f, 1f);
                }
                int idx = y * ZoneWidth + x;
                body[idx] = bSum * 0.25f;
                core[idx] = cSum * 0.25f;
            }
        }

        // Build tight dark-etch anti-noise halo (Zone 0) from the union of crisp body + crisp core.
        var unionMask = new byte[ZoneWidth * ZoneHeight];
        var coreSharp = new byte[ZoneWidth * ZoneHeight];
        for (int i = 0; i < unionMask.Length; i++)
        {
            unionMask[i] = ToByte(MathF.Max(body[i], core[i]));
            coreSharp[i] = ToByte(core[i]);
        }

        var temp = new byte[unionMask.Length];
        var etch = Dilate(unionMask, temp, ZoneWidth, ZoneHeight, 2);
        for (int pass = 0; pass < 2; pass++)
        {
            Blur(etch, temp, ZoneWidth, ZoneHeight, false, 5);
            Blur(temp, etch, ZoneWidth, ZoneHeight, true, 5);
        }

        // Build concentrated optical jewel/resonance bloom around Zone 2 core.
        var tightBloom = (byte[])coreSharp.Clone();
        for (int pass = 0; pass < 2; pass++)
        {
            Blur(tightBloom, temp, ZoneWidth, ZoneHeight, false, 7);
            Blur(temp, tightBloom, ZoneWidth, ZoneHeight, true, 7);
        }
        var softBloom = (byte[])coreSharp.Clone();
        for (int pass = 0; pass < 3; pass++)
        {
            Blur(softBloom, temp, ZoneWidth, ZoneHeight, false, 15);
            Blur(temp, softBloom, ZoneWidth, ZoneHeight, true, 15);
        }

        var rgba = new byte[ZoneWidth * AtlasHeight * 4];
        WriteZone(rgba, 0, 0, 0, 0, i => Math.Clamp(etch[i] / 255f * 1.15f, 0f, 1f));
        WriteZone(rgba, ZoneHeight + Gutter, 255, 255, 255, i => body[i]);
        WriteZone(rgba, 2 * (ZoneHeight + Gutter), 255, 255, 255,
            i => Math.Clamp(core[i] + tightBloom[i] / 255f * 0.45f + softBloom[i] / 255f * 0.28f, 0f, 1f));

        return new(ZoneWidth, AtlasHeight, new(ZoneWidth, ZoneHeight), rgba);

        static void WriteZone(byte[] dst, int yOffset, byte r, byte g, byte b, Func<int, float> alphaAt)
        {
            for (int y = 0; y < ZoneHeight; y++)
            {
                int row = (yOffset + y) * ZoneWidth;
                int srcRow = y * ZoneWidth;
                for (int x = 0; x < ZoneWidth; x++)
                {
                    byte a = ToByte(alphaAt(srcRow + x));
                    if (a == 0) continue;
                    int k = (row + x) * 4;
                    dst[k] = r;
                    dst[k + 1] = g;
                    dst[k + 2] = b;
                    dst[k + 3] = a;
                }
            }
        }
    }

    private delegate void ExtraSampler(Vector2 p, float aa, ref float body, ref float core);

    private static void BuildShapes(DecorationKind kind, out TaperedCurve[] bodyCurves, out TaperedCurve[] coreCurves, out ExtraSampler extra)
    {
        const float W = AspectRatio; // ~0.5333 half-width in isotropic coordinates; +x faces toward lyric text, -x faces outward.
        switch (kind)
        {
            case DecorationKind.OrbitalSingle:
            {
                // S1: Left-Edge Orbital Index Crest — Swiss watchmaker crescent index + rightward pointer star-gem + outer balance dots.
                bodyCurves =
                [
                    // Upper & lower primary watch-bezel orbital blades
                    new(new( 0.40f * W, -0.85f), new( 0.04f * W, -0.58f), new(-0.14f * W, -0.32f), new(-0.14f * W, -0.10f),
                        0.017f, t => AsymmetricTaper(t, 0.72f, 0.75f), 0.96f),
                    new(new(-0.14f * W,  0.10f), new(-0.14f * W,  0.32f), new( 0.04f * W,  0.58f), new( 0.40f * W,  0.85f),
                        0.017f, t => AsymmetricTaper(t, 0.28f, 0.75f), 0.96f),
                    // Inner skeletonized hairline echo arcs
                    new(new( 0.34f * W, -0.73f), new( 0.12f * W, -0.50f), new( 0.02f * W, -0.28f), new( 0.00f * W, -0.11f),
                        0.0095f, t => SineTaper(t, 0.80f), 0.72f),
                    new(new( 0.00f * W,  0.11f), new( 0.02f * W,  0.28f), new( 0.12f * W,  0.50f), new( 0.34f * W,  0.73f),
                        0.0095f, t => SineTaper(t, 0.80f), 0.72f),
                    // Precision horizontal index pointer needle pointing right into the lyric midline
                    new(new(-0.04f * W,  0.00f), new( 0.18f * W,  0.00f), new( 0.40f * W,  0.00f), new( 0.62f * W,  0.00f),
                        0.013f, t => MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 0.75f), 0.95f, 24),
                ];
                coreCurves = [];
                extra = (Vector2 p, float aa, ref float b, ref float c) =>
                {
                    // Outer left counterweight jewel dots with micro-rings
                    b = MathF.Max(b, SampleDot(p, new(-0.44f * W, -0.30f), 0.019f, aa, 0.92f, 0.036f, 0.0045f, 0.36f));
                    b = MathF.Max(b, SampleDot(p, new(-0.44f * W,  0.30f), 0.019f, aa, 0.92f, 0.036f, 0.0045f, 0.36f));
                    b = MathF.Max(b, SampleDot(p, new(-0.56f * W,  0.00f), 0.011f, aa, 0.65f));
                    // Central faceted 4-point watchmaker diamond-star (asymmetric rightward pointer reach)
                    float gem = SampleFacetedStar(p, new(-0.08f * W, 0f), 0.17f, 0.28f, 0.25f, 0.25f, 0.47f, aa);
                    c = MathF.Max(c, gem);
                    b = MathF.Max(b, gem * 0.45f);
                };
                break;
            }

            case DecorationKind.OnsetSingle:
            {
                // S3: Left-Edge Musical Onset Crest — diagonal tapered string-wave ribbon + central 4-point star-spark + overtone micro-dots.
                bodyCurves =
                [
                    // Primary sleek diagonal-S onset ribbon sweeping upward toward the first character
                    new(new(-0.52f * W,  0.84f), new(-0.14f * W,  0.48f), new( 0.08f * W, -0.44f), new( 0.52f * W, -0.84f),
                        0.025f, t => SineTaper(t, 0.82f), 0.94f, 56),
                    // Secondary intertwined harmonic overtone filament
                    new(new(-0.36f * W,  0.70f), new(-0.22f * W,  0.18f), new( 0.22f * W, -0.18f), new( 0.38f * W, -0.72f),
                        0.010f, t => SineTaper(t, 0.75f), 0.68f, 48),
                ];
                coreCurves =
                [
                    // Inner luminous spine concentrated around the onset heart
                    new(new(-0.20f * W,  0.36f), new(-0.05f * W,  0.12f), new( 0.05f * W, -0.10f), new( 0.20f * W, -0.36f),
                        0.015f, t => SineTaper(t, 1.15f), 0.85f, 32),
                ];
                extra = (Vector2 p, float aa, ref float b, ref float c) =>
                {
                    // Drifting overtone micro-dots
                    float d1 = SampleDot(p, new(-0.36f * W, -0.24f), 0.021f, aa, 0.92f);
                    float d2 = SampleDot(p, new(-0.18f * W, -0.50f), 0.013f, aa, 0.74f);
                    float d3 = SampleDot(p, new( 0.28f * W,  0.26f), 0.016f, aa, 0.82f);
                    b = MathF.Max(b, MathF.Max(d1, MathF.Max(d2, d3)));
                    c = MathF.Max(c, d1 * 0.55f);
                    // Focal 4-point modern star-spark
                    float spark = SampleFacetedStar(p, new(-0.02f * W, 0.03f), 0.19f, 0.21f, 0.26f, 0.26f, 0.45f, aa);
                    c = MathF.Max(c, spark);
                    b = MathF.Max(b, spark * 0.42f);
                };
                break;
            }

            case DecorationKind.OrbitalDual:
            {
                // B: Orbital Micro-Filigree (Bilateral) — double skeletonized Swiss watch dial arcs + central diamond-cut star + orbital ticks.
                bodyCurves =
                [
                    // Outer fine orbital arc embracing the lyric edge
                    new(new( 0.46f * W, -0.86f), new(-0.36f * W, -0.44f), new(-0.36f * W,  0.44f), new( 0.46f * W,  0.86f),
                        0.0145f, t => SineTaper(t, 0.72f), 0.95f, 56),
                    // Inner concentric hairline arc with precision jewel gap at center
                    new(new( 0.50f * W, -0.75f), new( 0.04f * W, -0.46f), new(-0.06f * W, -0.22f), new(-0.08f * W, -0.07f),
                        0.010f, t => AsymmetricTaper(t, 0.65f, 0.78f), 0.78f, 36),
                    new(new(-0.08f * W,  0.07f), new(-0.06f * W,  0.22f), new( 0.04f * W,  0.46f), new( 0.50f * W,  0.75f),
                        0.010f, t => AsymmetricTaper(t, 0.35f, 0.78f), 0.78f, 36),
                ];
                coreCurves = [];
                extra = (Vector2 p, float aa, ref float b, ref float c) =>
                {
                    // Concentric orbital micro-tick nodes along the inner track + polar tip dots
                    float t1 = SampleDot(p, new( 0.05f * W, -0.42f), 0.016f, aa, 0.88f);
                    float t2 = SampleDot(p, new( 0.05f * W,  0.42f), 0.016f, aa, 0.88f);
                    float p1 = SampleDot(p, new( 0.22f * W, -0.80f), 0.011f, aa, 0.68f);
                    float p2 = SampleDot(p, new( 0.22f * W,  0.80f), 0.011f, aa, 0.68f);
                    b = MathF.Max(b, MathF.Max(MathF.Max(t1, t2), MathF.Max(p1, p2)));
                    c = MathF.Max(c, MathF.Max(t1, t2) * 0.45f);
                    // Central diamond-cut jewel node nestled on the outer orbital apex
                    float gem = SampleFacetedStar(p, new(-0.18f * W, 0f), 0.16f, 0.20f, 0.22f, 0.22f, 0.47f, aa);
                    c = MathF.Max(c, gem);
                    b = MathF.Max(b, gem * 0.42f);
                };
                break;
            }

            case DecorationKind.TuningPinDual:
            {
                // C: Harmonic Tuning-Pin (Bilateral) — ultra-slim milled parallel split needles + 45-degree central chevron + stepped echo hairline.
                ReadOnlySpan<Vector2> outerNeedle =
                [
                    new(-0.10f * W, -0.86f),
                    new(-0.10f * W, -0.20f),
                    new(-0.34f * W,  0.00f),
                    new(-0.10f * W,  0.20f),
                    new(-0.10f * W,  0.86f),
                ];
                ReadOnlySpan<Vector2> innerNeedle =
                [
                    new( 0.11f * W, -0.86f),
                    new( 0.11f * W, -0.20f),
                    new( 0.35f * W,  0.00f),
                    new( 0.11f * W,  0.20f),
                    new( 0.11f * W,  0.86f),
                ];
                ReadOnlySpan<Vector2> echoHairline =
                [
                    new(-0.28f * W, -0.56f),
                    new(-0.28f * W, -0.23f),
                    new(-0.54f * W,  0.00f),
                    new(-0.28f * W,  0.23f),
                    new(-0.28f * W,  0.56f),
                ];
                static float MilledTip(float t) =>
                    t < 0.05f ? t / 0.05f : t > 0.95f ? (1f - t) / 0.05f : 1f;

                bodyCurves =
                [
                    new(outerNeedle, 0.0155f, MilledTip, 0.96f),
                    new(innerNeedle, 0.0155f, MilledTip, 0.96f),
                    new(echoHairline, 0.0080f, t => SineTaper(t, 0.55f), 0.66f),
                ];
                // Focused acoustic resonance core inside the hairline slit & diamond chevron chamber
                ReadOnlySpan<Vector2> slitSpine = [new(0.005f * W, -0.78f), new(0.005f * W, 0.78f)];
                ReadOnlySpan<Vector2> innerChevron =
                [
                    new( 0.005f * W, -0.22f),
                    new(-0.21f * W,   0.00f),
                    new( 0.005f * W,  0.22f),
                    new( 0.22f * W,   0.00f),
                    new( 0.005f * W, -0.22f),
                ];
                coreCurves =
                [
                    new(slitSpine, 0.016f, t => SineTaper(t, 0.85f), 0.92f),
                    new(innerChevron, 0.013f, _ => 1f, 0.96f),
                ];
                extra = (Vector2 p, float aa, ref float b, ref float c) =>
                {
                    // Subtle diamond resonance glow centered inside the tuning chamber
                    float chamber = SampleFacetedStar(p, new(0.005f * W, 0f), 0.10f, 0.10f, 0.17f, 0.17f, 0.62f, aa, facetShade: false);
                    c = MathF.Max(c, chamber * 0.88f);
                };
                break;
            }

            default: // DecorationKind.ResonanceDual
            {
                // D: Resonance Crest (Bilateral) — sleek modern S-curve crescendo ribbon + flanking 4-point sparks + trailing overtone micro-dots.
                bodyCurves =
                [
                    // Primary vertical S-curve crescendo light-ribbon
                    new(new( 0.34f * W, -0.84f), new(-0.18f * W, -0.52f), new( 0.22f * W,  0.52f), new(-0.30f * W,  0.84f),
                        0.023f, t => SineTaper(t, 0.80f), 0.95f, 56),
                    // Intertwined whisper-thin harmonic companion filament
                    new(new( 0.24f * W, -0.76f), new( 0.14f * W, -0.34f), new(-0.12f * W,  0.34f), new(-0.20f * W,  0.76f),
                        0.0095f, t => SineTaper(t, 0.75f), 0.70f, 48),
                ];
                coreCurves =
                [
                    // Luminous inner crest along the central S-ribbon waist
                    new(new(-0.02f * W, -0.44f), new(-0.02f * W, -0.14f), new( 0.04f * W,  0.14f), new( 0.02f * W,  0.44f),
                        0.014f, t => SineTaper(t, 1.1f), 0.82f, 32),
                ];
                extra = (Vector2 p, float aa, ref float b, ref float c) =>
                {
                    // Outer & inner 4-point modern geometric star-sparks + horizontal trailing overtone dots
                    float outerSpark = SampleFacetedStar(p, new(-0.34f * W, 0.01f), 0.12f, 0.12f, 0.17f, 0.17f, 0.45f, aa);
                    float innerSpark = SampleFacetedStar(p, new( 0.32f * W, -0.02f), 0.085f, 0.085f, 0.12f, 0.12f, 0.45f, aa);
                    float dot1 = SampleDot(p, new(-0.58f * W, 0.01f), 0.015f, aa, 0.84f);
                    float dot2 = SampleDot(p, new(-0.74f * W, 0.01f), 0.0095f, aa, 0.58f);
                    float dot3 = SampleDot(p, new( 0.50f * W, -0.02f), 0.0105f, aa, 0.64f);
                    b = MathF.Max(b, MathF.Max(MathF.Max(dot1, dot2), dot3));
                    b = MathF.Max(b, MathF.Max(outerSpark, innerSpark) * 0.45f);
                    c = MathF.Max(c, MathF.Max(outerSpark, innerSpark * 0.92f));
                };
                break;
            }
        }
    }

    private static Vector3 BlendOptical(Vector3 idleColor, float idleAlpha, Vector3 activeColor, float activeAlpha, float w)
    {
        float idleWeight = idleAlpha * (1f - w);
        float activeWeight = activeAlpha * w;
        float sum = idleWeight + activeWeight;
        return sum <= 1e-4f ? activeColor : Vector3.Clamp((idleColor * idleWeight + activeColor * activeWeight) / sum, Vector3.Zero, Vector3.One);
    }

    internal static OrnamentState EvaluateState(in WorldScene.Feedback f, double now, RasterStyle style, bool lifestyleEnabled) =>
        EvaluateState(f, now, style.DecorationColor, Vector3.Lerp(style.DecorationColor, Vector3.One, 0.55f),
            Math.Clamp(style.DecorationOpacity, 0f, 1f), lifestyleEnabled);

    internal static OrnamentState EvaluateState(in WorldScene.Feedback f, double now, Vector3 idleBody,
        Vector3 idleCore, float idleOpacity, bool lifestyleEnabled)
    {
        if (lifestyleEnabled && f.Source != Lifestyle.None)
        {
            // 1. Finale one-shot: HQ Craft (Champagne Gold), Gather Collectable (Amethyst), or Fish Catch / PremiumFish (Aquamarine / Sea-Gold)
            if (f.Finish.Active(now) && (f.Premium || f.Source == Lifestyle.Fish))
            {
                float age = f.Finish.Age(now);
                float u = Math.Clamp(age / MathF.Max(0.1f, f.Finish.Duration), 0f, 1f);
                float rise = Smooth(u / 0.09f);
                float decay = 1f - Smooth((u - 0.22f) / 0.78f);
                float w = rise * decay * (f.Premium ? 1f : 0.76f);
                if (w > 0.005f)
                {
                    var (targetBody, targetCore) = f.Golden
                        ? (new Vector3(1.00f, 0.82f, 0.34f), new Vector3(1.00f, 0.96f, 0.74f))
                        : f.Source == Lifestyle.Fish
                            ? (f.Premium
                                ? (new Vector3(0.36f, 0.95f, 0.88f), new Vector3(0.92f, 1.00f, 0.96f))
                                : (new Vector3(0.38f, 0.86f, 0.94f), new Vector3(0.82f, 0.97f, 1.00f)))
                            : (new Vector3(0.80f, 0.50f, 1.00f), new Vector3(0.95f, 0.85f, 1.00f));
                    float peakAlpha = f.Premium ? 0.96f : 0.86f;
                    float activeAlpha = float.Lerp(idleOpacity, peakAlpha, w);
                    return new(VisualMode.ColorPulse,
                        BlendOptical(idleBody, idleOpacity, targetBody, peakAlpha, w),
                        BlendOptical(idleCore, idleOpacity * 0.85f, targetCore, 1.00f, w),
                        activeAlpha,
                        Math.Clamp(float.Lerp(idleOpacity * 0.85f, 1.00f, w), 0f, 1f),
                        Math.Clamp(activeAlpha * 0.54f, 0f, 0.60f),
                        w,
                        1f + (f.Premium ? 0.065f : 0.038f) * w,
                        0f);
                }
            }

            // 2. Fishing Bite (Sustained Rhythm-A Mother-of-Pearl sharp onset pulse every 1.10s; stops immediately on hook)
            if (f.Source == Lifestyle.Fish && (f.HoldingBite || f.Bite.Active(now)))
            {
                float gain = f.BiteGain > 0f ? f.BiteGain : 1f;
                float beatCrest = 0f;
                if (f.Bite.Active(now))
                {
                    float t = Math.Clamp(f.Bite.Age(now) / f.Bite.Duration, 0f, 1f);
                    beatCrest = Smooth(t / 0.08f) * (1f - Smooth((t - 0.16f) / 0.84f)) * gain;
                }
                float heldFloor = f.HoldingBite ? 0.40f : 0f;
                float w = Math.Clamp(heldFloor + (1f - heldFloor) * beatCrest, 0f, 1f);
                if (w > 0.005f)
                {
                    var pearlBody = new Vector3(0.99f, 0.95f, 0.88f); // Warm iridescent Mother-of-Pearl nacre
                    var pearlCore = Vector3.One;                      // Pure diamond-bright silver-pearl star core
                    float activeAlpha = float.Lerp(idleOpacity, 0.98f, w);
                    return new(VisualMode.ColorPulse,
                        BlendOptical(idleBody, idleOpacity, pearlBody, 0.98f, w),
                        BlendOptical(idleCore, idleOpacity * 0.85f, pearlCore, 1.00f, w),
                        activeAlpha,
                        Math.Clamp(float.Lerp(idleOpacity * 0.85f, 1.00f, w), 0f, 1f),
                        Math.Clamp(activeAlpha * 0.56f, 0f, 0.62f),
                        w,
                        1f + 0.058f * beatCrest,
                        0f);
                }
            }

            // 3. Gathering one-shot procs: Integrity Restored (Emerald-Jade) & Multiple Items (Citrine-Amber) — unified whole-ornament core + breath pulse
            bool converge = f.Source == Lifestyle.Gather && f.Converge.Active(now);
            bool lift = f.Source == Lifestyle.Gather && f.Lift.Active(now);
            if (converge || lift)
            {
                float wConv = 0f, wLift = 0f;
                if (converge)
                {
                    float t = Math.Clamp(f.Converge.Age(now) / f.Converge.Duration, 0f, 1f);
                    wConv = Smooth(t / 0.14f) * (1f - Smooth((t - 0.30f) / 0.70f));
                }
                if (lift)
                {
                    float t = Math.Clamp(f.Lift.Age(now) / f.Lift.Duration, 0f, 1f);
                    wLift = Smooth(t / 0.14f) * (1f - Smooth((t - 0.30f) / 0.70f));
                }
                float w = MathF.Max(wConv, wLift);
                if (w > 0.005f)
                {
                    var emeraldBody = new Vector3(0.28f, 0.93f, 0.70f);
                    var emeraldCore = new Vector3(0.75f, 1.00f, 0.90f);
                    var citrineBody = new Vector3(1.00f, 0.78f, 0.28f);
                    var citrineCore = new Vector3(1.00f, 0.95f, 0.70f);
                    float mixLift = wLift / MathF.Max(0.001f, wConv + wLift);
                    var targetBody = Vector3.Lerp(emeraldBody, citrineBody, mixLift);
                    var targetCore = Vector3.Lerp(emeraldCore, citrineCore, mixLift);
                    float activeAlpha = float.Lerp(idleOpacity, 0.95f, w);
                    return new(VisualMode.ColorPulse,
                        BlendOptical(idleBody, idleOpacity, targetBody, 0.95f, w),
                        BlendOptical(idleCore, idleOpacity * 0.85f, targetCore, 1.00f, w),
                        activeAlpha,
                        Math.Clamp(float.Lerp(idleOpacity * 0.85f, 1.00f, w), 0f, 1f),
                        Math.Clamp(activeAlpha * 0.54f, 0f, 0.60f),
                        w,
                        1f + 0.052f * w,
                        0f);
                }
            }

            // 3. Crafting Orb States (Sustained Rhythm-A Pulses while orb is held; cleared immediately on Normal/White)
            if (f.Source == Lifestyle.Craft && f.Ball != LifestyleCue.None)
            {
                float gain = f.ConditionGain > 0f ? f.ConditionGain : 1f;
                float beatCrest = 0f;
                if (f.Condition.Active(now))
                {
                    float t = Math.Clamp(f.Condition.Age(now) / f.Condition.Duration, 0f, 1f);
                    beatCrest = Smooth(t / 0.14f) * (1f - Smooth((t - 0.20f) / 0.80f)) * gain;
                }
                float heldFloor = f.Ball == LifestyleCue.Excellent ? 0.52f : 0.38f;
                float w = Math.Clamp(heldFloor + (1f - heldFloor) * beatCrest, 0f, 1f);

                if (f.Ball == LifestyleCue.Poor)
                {
                    var darkBody = new Vector3(0.24f, 0.26f, 0.34f);
                    var darkCore = new Vector3(0.36f, 0.39f, 0.48f);
                    float dimAlpha = MathF.Max(idleOpacity * (1f - 0.35f * beatCrest), 0.48f * w);
                    return new(VisualMode.PoorDim,
                        BlendOptical(idleBody, idleOpacity, darkBody, 0.48f, w),
                        BlendOptical(idleCore, idleOpacity * 0.85f, darkCore, 0.32f, w),
                        dimAlpha,
                        dimAlpha * 0.55f,
                        Math.Clamp(dimAlpha * 0.68f, 0f, 0.65f),
                        w,
                        1f - 0.025f * beatCrest,
                        0f);
                }

                if (f.Ball == LifestyleCue.Excellent)
                {
                    float activeAlpha = float.Lerp(idleOpacity, 0.96f, w);
                    float rainbowMix = idleOpacity <= 0.001f ? 1f : (0.96f * w) / MathF.Max(1e-4f, idleOpacity * (1f - w) + 0.96f * w);
                    return new(VisualMode.RainbowFlow,
                        Vector3.One,
                        new(1.00f, 0.98f, 0.96f),
                        activeAlpha,
                        Math.Clamp(float.Lerp(idleOpacity * 0.85f, 1.00f, w), 0f, 1f),
                        Math.Clamp(activeAlpha * 0.54f, 0f, 0.60f),
                        rainbowMix,
                        1f + 0.058f * beatCrest,
                        (float)(now * 0.92));
                }

                var (orbBody, orbCore) = f.Ball == LifestyleCue.Good
                    ? (new Vector3(1.00f, 0.28f, 0.30f), new Vector3(1.00f, 0.66f, 0.62f)) // Red Good orb
                    : (new Vector3(0.32f, 0.83f, 1.00f), new Vector3(0.78f, 0.96f, 1.00f)); // Cool Cyan Expert functional orbs

                float pulseAlpha = float.Lerp(idleOpacity, 0.95f, w);
                return new(VisualMode.ColorPulse,
                    BlendOptical(idleBody, idleOpacity, orbBody, 0.95f, w),
                    BlendOptical(idleCore, idleOpacity * 0.85f, orbCore, 1.00f, w),
                    pulseAlpha,
                    Math.Clamp(float.Lerp(idleOpacity * 0.85f, 1.00f, w), 0f, 1f),
                    Math.Clamp(pulseAlpha * 0.54f, 0f, 0.60f),
                    w,
                    1f + 0.048f * beatCrest,
                    0f);
            }
        }

        return new(VisualMode.Idle,
            idleBody,
            idleCore,
            idleOpacity,
            idleOpacity * 0.82f,
            idleOpacity * 0.48f,
            0f,
            1f,
            0f);
    }

    internal static Vector3 SampleOpalSpectrum(float t)
    {
        t -= MathF.Floor(t);
        float scaled = t * OpalStops.Length;
        int i = Math.Clamp((int)scaled, 0, OpalStops.Length - 1);
        int next = (i + 1) % OpalStops.Length;
        return Vector3.Lerp(OpalStops[i], OpalStops[next], scaled - i);
    }

    internal static float RevealAlpha(float reveal, SweepDirection direction, bool isRightSide)
    {
        if (reveal >= 1f) return 1f;
        if (reveal <= 0f) return 0f;
        return direction switch
        {
            SweepDirection.CenterOut => Smooth((reveal - 0.68f) / 0.32f),
            SweepDirection.RightToLeft => isRightSide ? Smooth(reveal / 0.24f) : Smooth((reveal - 0.76f) / 0.24f),
            _ => isRightSide ? Smooth((reveal - 0.76f) / 0.24f) : Smooth(reveal / 0.24f),
        };
    }

    internal static void Draw(ImDrawListPtr list, in CameraFrame camera, ImTextureID handle,
                              WorldScene.Plane p, Vector3 faceCenter, Vector3 unitRight, Vector3 unitUp,
                              bool flip, RasterStyle style, in OrnamentState state, SweepDirection sweepDir)
    {
        float planeAlpha = p.Alpha;
        if (planeAlpha <= 0.002f || (state.BodyAlpha <= 0.002f && state.CoreAlpha <= 0.002f)) return;
        if (p.HalfWidth <= 0.0001f || p.HalfHeight <= 0.0001f) return;

        var ink = p.InkBounds;
        float midNormX = 0.5f * (ink.X + ink.Z);
        float midNormY = 0.5f * (ink.Y + ink.W);
        float inkHalfW = MathF.Max(0.015f, 0.5f * (ink.Z - ink.X) * p.HalfWidth);
        float inkHalfH = MathF.Max(0.015f, 0.5f * (ink.W - ink.Y) * p.HalfHeight);

        float glyphHeightPx = MathF.Max(1f, p.GlyphSize.Y);
        float emWorld = (2f * p.HalfHeight / glyphHeightPx) * TextRaster.Em;
        float outlineWorld = style.Outline ? (Math.Clamp(style.OutlineWidth, 0f, 8f) / TextRaster.Em) * emWorld : 0f;
        float sizeScale = Math.Clamp(0.36f + 0.43f * style.DecorationWidth, 0.50f, 4.50f);

        float baseHalfH = MathF.Max((inkHalfH + outlineWorld) * 1.52f, emWorld * 0.90f);
        float ornHalfH = baseHalfH * sizeScale * state.ScalePulse;
        float ornHalfW = ornHalfH * AspectRatio;
        float gapWorld = (Math.Clamp(style.DecorationPadding, 0f, 32f) / TextRaster.Em) * emWorld;

        float anchorOffset = inkHalfW + outlineWorld + gapWorld + ornHalfW * 0.46f;
        float centerMidX = midNormX * p.HalfWidth;
        float centerMidY = midNormY * p.HalfHeight;

        bool dual = style.Decoration is DecorationKind.OrbitalDual or DecorationKind.TuningPinDual or DecorationKind.ResonanceDual;
        int sideCount = dual ? 2 : 1;

        for (int s = 0; s < sideCount; s++)
        {
            bool isRight = s == 1;
            float sideAlpha = planeAlpha * RevealAlpha(p.Reveal, sweepDir, isRight);
            if (sideAlpha <= 0.003f) continue;

            float sideCenterX = centerMidX + (isRight ? anchorOffset : -anchorOffset);
            DrawOrnamentQuad(list, camera, handle, p, faceCenter, unitRight, unitUp, flip,
                             sideCenterX, centerMidY, ornHalfW, ornHalfH, isRight, sideAlpha, state, style.DecorationColor);
        }
    }

    private enum LayerKind : byte { Etch, Body, Core }

    private static void DrawOrnamentQuad(ImDrawListPtr list, in CameraFrame camera, ImTextureID texture,
                                         WorldScene.Plane p, Vector3 faceCenter, Vector3 unitRight, Vector3 unitUp,
                                         bool flip, float centerX, float centerY, float halfW, float halfH,
                                         bool mirrorU, float baseAlpha, in OrnamentState state, Vector3 idleBody)
    {
        const int nx = 3, ny = 12;
        var displacement = camera.ClipDirection(p.Pose.Normal);
        var wave = p.Wave;
        var shiftX = wave.Active
            ? camera.ClipDirection(2f * unitRight * p.HalfWidth) * ((flip ? -1f : 1f) / MathF.Max(0.0001f, wave.Size.X))
            : default;
        var shiftY = wave.Active
            ? camera.ClipDirection(-2f * unitUp * p.HalfHeight) / MathF.Max(0.0001f, wave.Size.Y)
            : default;

        // Pre-project the (nx+1) x (ny+1) 3D grid once and reuse across all 3 optical layers (Etch, Body, Core).
        const int stride = nx + 1;
        Span<Vector3> clips = stackalloc Vector3[stride * (ny + 1)];
        float maxClipZ = float.NegativeInfinity;
        for (int iy = 0; iy <= ny; iy++)
        {
            float fy = (float)iy / ny;
            float localY = centerY + float.Lerp(halfH, -halfH, fy);
            float planeV = 0.5f - 0.5f * (localY / p.HalfHeight);
            for (int ix = 0; ix <= nx; ix++)
            {
                float fx = (float)ix / nx;
                float localX = centerX + float.Lerp(-halfW, halfW, fx);
                float planeU = 0.5f + 0.5f * (localX / p.HalfWidth);
                var sample = wave.Active ? wave.Sample(flip ? 1f - planeU : planeU, planeV) : default;

                var worldPos = faceCenter + unitRight * localX + unitUp * localY;
                var clip = camera.Clip(worldPos) + displacement * sample.Depth + shiftX * sample.Shift.X + shiftY * sample.Shift.Y;
                clips[iy * stride + ix] = clip;
                if (clip.Z > maxClipZ) maxClipZ = clip.Z;
            }
        }
        if (maxClipZ <= PerspectivePlane.Near + 0.02f) return;

        float uLeft = mirrorU ? EtchUvMax.X : EtchUvMin.X;
        float uRight = mirrorU ? EtchUvMin.X : EtchUvMax.X;

        if (state.EtchAlpha * baseAlpha > 0.004f)
            EmitLayer(list, camera, texture, clips, uLeft, uRight, EtchUvMin.Y, EtchUvMax.Y, LayerKind.Etch, state, baseAlpha, idleBody);

        if (state.BodyAlpha * baseAlpha > 0.004f)
            EmitLayer(list, camera, texture, clips, uLeft, uRight, BodyUvMin.Y, BodyUvMax.Y, LayerKind.Body, state, baseAlpha, idleBody);

        if (state.CoreAlpha * baseAlpha > 0.004f)
            EmitLayer(list, camera, texture, clips, uLeft, uRight, CoreUvMin.Y, CoreUvMax.Y, LayerKind.Core, state, baseAlpha, idleBody);
    }

    private static uint EvaluateRowTint(LayerKind layer, float rowFrac, in OrnamentState state, float baseAlpha, Vector3 idleBody)
    {
        if (layer == LayerKind.Etch)
            return ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, state.EtchAlpha * baseAlpha));

        if (layer == LayerKind.Body)
        {
            var col = state.BodyColor;
            float alpha = state.BodyAlpha * baseAlpha;
            if (state.Mode == VisualMode.RainbowFlow)
            {
                var rainbow = SampleOpalSpectrum(rowFrac * 0.85f - state.Phase);
                col = Vector3.Lerp(idleBody, rainbow, state.PulseWeight);
            }
            return ImGui.ColorConvertFloat4ToU32(new Vector4(col, alpha));
        }

        var coreCol = state.CoreColor;
        if (state.Mode == VisualMode.RainbowFlow)
        {
            var rainbow = SampleOpalSpectrum(rowFrac * 0.85f - state.Phase);
            coreCol = Vector3.Lerp(rainbow, Vector3.One, 0.52f);
        }
        return ImGui.ColorConvertFloat4ToU32(new Vector4(coreCol, state.CoreAlpha * baseAlpha));
    }

    private static void EmitLayer(ImDrawListPtr list, in CameraFrame camera, ImTextureID texture,
                                  ReadOnlySpan<Vector3> clips, float u0, float u1, float v0, float v1,
                                  LayerKind layer, in OrnamentState state, float baseAlpha, Vector3 idleBody)
    {
        const int nx = 3, ny = 12, stride = nx + 1;
        Span<uint> rowTints = stackalloc uint[ny + 1];
        for (int iy = 0; iy <= ny; iy++)
            rowTints[iy] = EvaluateRowTint(layer, (float)iy / ny, state, baseAlpha, idleBody);

        Span<PerspectivePlane.Vertex> cell = stackalloc PerspectivePlane.Vertex[4];
        Span<PerspectivePlane.Vertex> clipped = stackalloc PerspectivePlane.Vertex[6];

        for (int iy = 0; iy < ny; iy++)
        {
            float ty0 = (float)iy / ny, ty1 = (float)(iy + 1) / ny;
            float uvY0 = float.Lerp(v0, v1, ty0);
            float uvY1 = float.Lerp(v0, v1, ty1);
            uint tintTop = rowTints[iy];
            uint tintBot = rowTints[iy + 1];

            for (int ix = 0; ix < nx; ix++)
            {
                float tx0 = (float)ix / nx, tx1 = (float)(ix + 1) / nx;
                var ca = clips[iy * stride + ix];
                var cb = clips[iy * stride + ix + 1];
                var cc = clips[(iy + 1) * stride + ix + 1];
                var cd = clips[(iy + 1) * stride + ix];

                float maxZ = MathF.Max(MathF.Max(ca.Z, cb.Z), MathF.Max(cc.Z, cd.Z));
                if (maxZ <= PerspectivePlane.Near + 0.02f) continue;

                float centerZ = 0.25f * (ca.Z + cb.Z + cc.Z + cd.Z);
                float lens = PerspectivePlane.LensFade(MathF.Max(PerspectivePlane.Near, centerZ));
                uint colTop = PerspectivePlane.ScaleAlpha(tintTop, lens);
                uint colBot = PerspectivePlane.ScaleAlpha(tintBot, lens);
                if (colTop == 0 && colBot == 0) continue;

                var uva = new Vector2(float.Lerp(u0, u1, tx0), uvY0);
                var uvb = new Vector2(float.Lerp(u0, u1, tx1), uvY0);
                var uvc = new Vector2(float.Lerp(u0, u1, tx1), uvY1);
                var uvd = new Vector2(float.Lerp(u0, u1, tx0), uvY1);

                if (ca.Z >= PerspectivePlane.Near && cb.Z >= PerspectivePlane.Near &&
                    cc.Z >= PerspectivePlane.Near && cd.Z >= PerspectivePlane.Near)
                {
                    var sa = camera.Screen(ca);
                    var sb = camera.Screen(cb);
                    var sc = camera.Screen(cc);
                    var sd = camera.Screen(cd);
                    if (!PerspectivePlane.SafeScreen(camera, sa) || !PerspectivePlane.SafeScreen(camera, sb) ||
                        !PerspectivePlane.SafeScreen(camera, sc) || !PerspectivePlane.SafeScreen(camera, sd))
                        continue;

                    int start = list.VtxBuffer.Size;
                    list.AddImageQuad(texture, sa, sb, sc, sd, uva, uvb, uvc, uvd, colTop);
                    DepthCapture.RecordQuad(list, start, ca.Z, cb.Z, cc.Z, cd.Z);
                    if (colTop != colBot)
                    {
                        var v2 = list.VtxBuffer[start + 2];
                        var v3 = list.VtxBuffer[start + 3];
                        v2.Col = colBot;
                        v3.Col = colBot;
                        list.VtxBuffer[start + 2] = v2;
                        list.VtxBuffer[start + 3] = v3;
                    }
                }
                else
                {
                    cell[0] = new(ca, uva, 0f);
                    cell[1] = new(cb, uvb, 0f);
                    cell[2] = new(cc, uvc, 1f);
                    cell[3] = new(cd, uvd, 1f);
                    int count = PerspectivePlane.ClipNear(cell, clipped);
                    if (count < 3) continue;
                    var s0 = camera.Screen(clipped[0].Clip);
                    if (!PerspectivePlane.SafeScreen(camera, s0)) continue;
                    uint c0 = LerpColor(colTop, colBot, clipped[0].Ring);
                    for (int k = 2; k < count; k++)
                    {
                        var s1 = camera.Screen(clipped[k - 1].Clip);
                        var s2 = camera.Screen(clipped[k].Clip);
                        if (!PerspectivePlane.SafeScreen(camera, s1) || !PerspectivePlane.SafeScreen(camera, s2)) continue;
                        uint c1 = LerpColor(colTop, colBot, clipped[k - 1].Ring);
                        uint c2 = LerpColor(colTop, colBot, clipped[k].Ring);
                        int start = list.VtxBuffer.Size;
                        list.AddImageQuad(texture, s0, s1, s2, s2, clipped[0].Uv, clipped[k - 1].Uv, clipped[k].Uv, clipped[k].Uv, c0);
                        DepthCapture.RecordQuad(list, start, clipped[0].Clip.Z, clipped[k - 1].Clip.Z, clipped[k].Clip.Z, clipped[k].Clip.Z);
                        if (c0 != c1 || c0 != c2)
                        {
                            var v1v = list.VtxBuffer[start + 1]; v1v.Col = c1; list.VtxBuffer[start + 1] = v1v;
                            var v2v = list.VtxBuffer[start + 2]; v2v.Col = c2; list.VtxBuffer[start + 2] = v2v;
                            var v3v = list.VtxBuffer[start + 3]; v3v.Col = c2; list.VtxBuffer[start + 3] = v3v;
                        }
                    }
                }
            }
        }
    }

    private static uint LerpColor(uint a, uint b, float t)
    {
        if (a == b) return a;
        t = Math.Clamp(t, 0f, 1f);
        uint r = (uint)MathF.Round(float.Lerp(a & 0xFFu, b & 0xFFu, t));
        uint g = (uint)MathF.Round(float.Lerp((a >> 8) & 0xFFu, (b >> 8) & 0xFFu, t));
        uint bl = (uint)MathF.Round(float.Lerp((a >> 16) & 0xFFu, (b >> 16) & 0xFFu, t));
        uint al = (uint)MathF.Round(float.Lerp((a >> 24) & 0xFFu, (b >> 24) & 0xFFu, t));
        return r | (g << 8) | (bl << 16) | (al << 24);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v * 255f + 0.5f), 0, 255);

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
