namespace WorldLyrics;

public enum InteractionMode { None = 0, Shatter = 1, WaterRipple = 2, Crystal = 3, Meteor = 4 }
public enum MotionCurve { Linear, OutCubic, EaseInOutSine, BackOut, Smooth }
public enum SweepDirection { LeftToRight, CenterOut, RightToLeft }
public enum ParticleDrift { Rise, Fall, Orbit, Scatter, Breeze }
public enum ParticleShape { SoftDot, Diamond, Filament, Shard, Star, Halo, CustomPng = 6, Paw, Note, Bubble, Snowflake, Lightning, Clover }
// Target is retained only for legacy Json.NET configurations that stored the enum by name.
public enum PoseAnchorKind { Camera = 0, Player = 1, Target = 2 }

[Serializable]
public sealed record DynamicStyle
{
    public InteractionMode Interaction { get; init; } = InteractionMode.Shatter;
    public float RippleStrength { get; init; } = 1;
    public float RippleFrequency { get; init; } = 2;
    public float PlaneCurvature { get; init; }
    public float RippleSpeed { get; init; } = 2.8f;
    public float EntryFlash { get; init; }
    public bool OwnSweepColor { get; init; }
    // Accepted by the legacy configuration and share schemas. Idle deformation has been retired.
    public bool IdleRipple { get => false; init { } }
    public Vector3 EntryOffset { get; init; } = new(0, -0.32f, 0);
    public Vector3 ExitOffset { get; init; } = new(0, 0.14f, 0);
    public float StartScale { get; init; } = 0.9f;
    public float EndScale { get; init; } = 1;
    public float EntryRoll { get; init; }
    public float ExitRoll { get; init; }
    public MotionCurve Curve { get; init; } = MotionCurve.OutCubic;
    public float BreathHz { get; init; } = 1.1f / MathF.Tau;
    public float BreathAmplitude { get; init; } = 0.045f;
    public Vector3 SweepColor { get; init; } = Vector3.One;
    public float SweepWidth { get; init; } = 0.13f;
    public float SweepBrightness { get; init; } = 1;
    public SweepDirection SweepDirection { get; init; }
    public bool FollowGlow { get; init; } = true;
    public Vector3 ParticleColor { get; init; } = Vector3.One;
    public float ParticleSize { get; init; } = 1;
    public float ParticleSpeed { get; init; } = 1;
    public ParticleDrift Drift { get; init; }
    public ParticleShape Shape { get; init; }
    public string ParticleTexture { get; init; } = "";

    internal DynamicStyle UpgradeAppearance() => this with
    {
        OwnSweepColor = SweepColor != Vector3.One,
        Shape = string.IsNullOrEmpty(ParticleTexture) ? Shape : ParticleShape.CustomPng,
    };

    internal DynamicStyle Checked(bool repair = false) => this with
    {
        Interaction = Valid(Interaction, repair), Curve = Valid(Curve, repair), SweepDirection = Valid(SweepDirection, repair),
        Drift = Valid(Drift, repair), Shape = Valid(Shape, repair),
        RippleStrength = StyleLimits.Number(RippleStrength, 0, 2, repair),
        PlaneCurvature = StyleLimits.Number(PlaneCurvature, -1, 1, repair),
        RippleSpeed = StyleLimits.Number(RippleSpeed, 0.5f, 8, repair),
        EntryFlash = StyleLimits.Number(EntryFlash, 0, 1, repair),
        RippleFrequency = StyleLimits.Number(RippleFrequency, 0.5f, 5, repair),
        EntryOffset = Vector(EntryOffset, -3, 3, repair), ExitOffset = Vector(ExitOffset, -3, 3, repair),
        StartScale = StyleLimits.Number(StartScale, 0.25f, 2.5f, repair), EndScale = StyleLimits.Number(EndScale, 0.25f, 2.5f, repair),
        EntryRoll = StyleLimits.Number(EntryRoll, -30, 30, repair), ExitRoll = StyleLimits.Number(ExitRoll, -30, 30, repair),
        BreathHz = StyleLimits.Number(BreathHz, 0, 2, repair), BreathAmplitude = StyleLimits.Number(BreathAmplitude, 0, 0.3f, repair),
        SweepColor = StyleLimits.Rgb(SweepColor, repair), SweepWidth = StyleLimits.Number(SweepWidth, 0.03f, 0.4f, repair),
        SweepBrightness = StyleLimits.Number(SweepBrightness, 0, 2, repair),
        ParticleColor = StyleLimits.Rgb(ParticleColor, repair), ParticleSize = StyleLimits.Number(ParticleSize, 0.25f, 3, repair),
        ParticleSpeed = StyleLimits.Number(ParticleSpeed, 0, 4, repair),
        ParticleTexture = ParticleTexture == "" || PlainPngName(ParticleTexture) ? ParticleTexture : repair ? "" : throw new FormatException(),
    };
    internal static Vector3 Vector(Vector3 v, float min, float max, bool repair = false) =>
        new(StyleLimits.Number(v.X, min, max, repair), StyleLimits.Number(v.Y, min, max, repair), StyleLimits.Number(v.Z, min, max, repair));
    internal static T Valid<T>(T value, bool repair = false) where T : struct, Enum => Enum.IsDefined(value) ? value : repair ? default : throw new FormatException();
    internal static bool PlainPngName(string? name) => name is { Length: > 4 and <= 128 } &&
        StyleLimits.Fits(name, 128, 508) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
}
