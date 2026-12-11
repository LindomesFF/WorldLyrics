namespace WorldLyrics.Rendering;

internal readonly record struct Motion(Vector3 Offset, float Scale, float Roll, float Alpha, float Flash, float Reveal = 1)
{
    internal static float Ease(float t, MotionCurve curve)
    {
        t = Math.Clamp(t, 0, 1);
        float k = 1 - t;
        return curve switch
        {
            MotionCurve.OutCubic => 1 - k*k*k,
            MotionCurve.EaseInOutSine => 0.5f - 0.5f * MathF.Cos(MathF.PI * t),
            MotionCurve.Smooth => t * t * (3 - 2*t),
            MotionCurve.BackOut => 1 + k*k * (1.70158f - 2.70158f*k),
            _ => t,
        };
    }

    internal static Motion Sample(EntryEffect effect, DynamicStyle style, float entry, float exit)
    {
        entry = Math.Clamp(entry, 0, 1);
        exit = Math.Clamp(exit, 0, 1);
        if (effect == EntryEffect.Custom)
        {
            float a = Ease(entry, style.Curve), b = Ease(exit, style.Curve);
            return new(Vector3.Lerp(style.EntryOffset * (1-a), style.ExitOffset, b),
                       Math.Max(0.05f, float.Lerp(float.Lerp(style.StartScale, 1, a), style.EndScale, b)),
                       float.Lerp(style.EntryRoll * (1-a), style.ExitRoll, b) * MathF.PI / 180,
                       Math.Clamp(a, 0, 1) * (1 - Math.Clamp(b, 0, 1)), style.EntryFlash * (1-entry));
        }
        entry *= entry * (3 - 2*entry);
        exit *= exit * (3 - 2*exit);
        if (effect == EntryEffect.SweepReveal) return new(Vector3.Zero, 1, 0, 1-exit, 0, entry);
        bool gather = effect == EntryEffect.StarGather;
        float rise = effect == EntryEffect.FloatUp ? -0.32f * (1-entry) + 0.14f * exit : 0;
        return new(Vector3.UnitY * rise, gather ? 0.9f + 0.1f*entry : 1, 0,
                   entry * (1-exit), gather ? 0.32f * (1-entry) : 0);
    }


    internal static Vector3 ParticlePosition(ParticleDrift drift, PlanePose pose, Vector3 right, Vector3 up,
                                             float t, float seed, out float cycle)
    {
        cycle = (t * 0.22f + seed * 0.61803f) % 1;
        var point = pose.Center + right * (MathF.Sin(seed * 17) + 0.06f * MathF.Sin(t + seed))
                  + pose.Normal * (0.16f * MathF.Sin(seed));
        point += drift switch
        {
            ParticleDrift.Orbit => right * (0.12f * MathF.Cos(cycle * MathF.Tau)) + up * MathF.Sin(cycle * MathF.Tau),
            ParticleDrift.Scatter => (pose.Right * MathF.Cos(seed) + pose.Up * MathF.Sin(seed)) * cycle * 1.15f,
            ParticleDrift.Breeze => pose.Right * (1.35f * cycle) + up * (0.35f * MathF.Sin(seed + cycle * MathF.Tau)),
            ParticleDrift.Fall => up * 0.64f - pose.Up * cycle * 1.15f,
            _ => up * 0.64f + pose.Up * cycle * 1.15f,
        };
        return point;
    }

    internal static float SweepWeight(float u, float peak, float width, SweepDirection direction)
    {
        float x = direction == SweepDirection.CenterOut ? MathF.Abs(u - 0.5f) : u;
        return Math.Clamp(1 - MathF.Abs(x - peak) / width, 0, 1);
    }

    internal static float SweepPeak(float progress, float width, SweepDirection direction) =>
        direction == SweepDirection.CenterOut ? float.Lerp(0, 0.5f + width, progress) : float.Lerp(-width, 1 + width, direction == SweepDirection.RightToLeft ? 1-progress : progress);
}

internal readonly record struct RippleField(Vector2 Contact, Vector2 Size, float Age, float Strength,
                                           float Frequency, bool Impact, float Speed = 2.8f, float Curvature = 0,
                                           bool FishingBite = false)
{
    internal const float Lifetime = 1.8f;
    internal const float BiteLifetime = 1.45f;
    internal bool HasImpact => Impact && Age >= 0 && Age < (FishingBite ? BiteLifetime : Lifetime) && Strength > 0;
    internal bool Active => HasImpact || Curvature != 0;
    // Signed sagitta in metres. The centre stays fixed and both edges bend towards the readable face.
    internal float Bend(float u) => Curvature * Size.X * 0.16f * (2*u-1) * (2*u-1);
    // Distances are measured in the plane's local metres. A smooth wave packet starts and ends at zero.
    internal (float Depth, float Ring, Vector2 Shift) Sample(float u, float v)
    {
        var uv = new Vector2(u, v);
        float bend = Bend(u);
        if (!HasImpact || Age <= 0) return (bend, 0, Vector2.Zero);
        var delta = (uv - Contact) * Size;
        float radius = delta.Length();
        float speed = FishingBite ? Math.Max(1.7f, Size.X * 0.54f) : Math.Max(0.25f, Speed);
        float echoDelay = FishingBite ? 0.22f : Math.Clamp(0.48f / Math.Max(0.5f, Frequency), 0.12f, 0.36f);
        float arrival = Age - radius / speed + (FishingBite ? 0f : 0.06f);
        float onset = FishingBite ? 1f : Motion.Ease(Age / 0.06f, MotionCurve.Smooth);
        float peaks = (BiteCrest(arrival) + 0.45f * BiteCrest(arrival - echoDelay)) * onset;
        float fade = 1 - Motion.Ease(Age / (FishingBite ? BiteLifetime : Lifetime), MotionCurve.Smooth);
        float weight = peaks * fade * Strength;
        return (bend + 0.15f * weight, Math.Clamp(0.92f * weight, 0, 1),
            delta / Math.Max(0.08f, radius) * (0.006f * weight));
    }

    private static float BiteCrest(float t)
    {
        if (t <= 0) return 0;
        return t < 0.12f ? Motion.Ease(t / 0.12f, MotionCurve.Smooth) : MathF.Exp(-12f * (t - 0.12f));
    }
}
