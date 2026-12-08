using Dalamud.Configuration;

namespace WorldLyrics;

public enum SpawnMode
{
    CameraFront = 0,
    PlayerFront = 1,
    ForwardFan = 2,
    Around360 = 3,
    TrailPath = 4,
    WakeTrail = 5, // Legacy name and value for TrailPath.
    Skyward = 6, // Retained for old configurations that stored the name as well as the number.
    OverheadRing = 7,
}

public enum WorldAnchorMode { World, Elastic, Stage }
public enum EntryEffect { SmoothFade = 0, FloatUp = 1, StarGather = 2, Custom = 3, SweepReveal = 4 }
public enum InstrumentalMode { Title, Pattern, Both }
public enum PatternSource { FollowParticles, RandomGeometry, BuiltIn, LocalPng }
public enum PoseSplit { Auto, Lines, Graphemes }
public enum PoseFormation { Multiline, Arc, Stairs, DepthDiagonal, Ring360, TwinWings, VerticalFlanks }

[Serializable]
public sealed record StylePreset(string Name, VisualStyle Style);

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    internal const int CurrentVersion = 9;
    public int Version { get; set; } = CurrentVersion;
    public bool Enabled = true, HideInDuty = true, CameraHeading;
    public bool HideInCutscene = true, HideInCombat;
    public WorldAnchorMode WorldAnchor = WorldAnchorMode.World;
    internal bool LeavesTrail => Placement is SpawnMode.TrailPath or SpawnMode.WakeTrail;
    internal WorldAnchorMode EffectiveAnchor => LeavesTrail ? WorldAnchorMode.World : WorldAnchor;
    internal bool AllowsScene(bool gpose, bool duty, bool cutscene, bool combat) => gpose ? EnableGPose :
        !(HideInDuty && duty || HideInCutscene && cutscene || HideInCombat && combat);

    public bool OccludeByGameWindows = true;
    public bool EnableGPose = true;
    public bool GPoseFreeze = true;
    public SpawnMode Placement = SpawnMode.ForwardFan;
    public float Distance = 14, Elevation = 1.38f, TextHeight = 0.85f;
    public float RandomSpreadDeg = 55f, RandomDistanceRange = 3.5f, RandomElevationRange = 0.55f;
    public int MaxPlanes = 6;
    public string Font = VisualStyle.DefaultFont;
    public RasterStyle Raster = new();
    public float Opacity = 1f;
    public bool DistanceFade;
    public Vector3 Color = Rgb(0xF3FAFF), Glow = Rgb(0xA7C8E8);
    public float GlowStrength = 0.9f, FadeIn = 0.4f, FadeOut = 0.6f, Hold = 8;
    public bool Particles = true;
    public bool Extrusion = true, Hover = true, Shatter = true;
    public bool ReadableBackface = true;
    public float Thickness = 0.14f, ShatterStrength = 1f;
    public int ExtrusionLayers = 5;
    public int ParticleCount = 20;
    public EntryEffect EntryEffect = EntryEffect.SmoothFade;
    public DynamicStyle Dynamics = new();
    public PoseAnchorKind Anchor = PoseAnchorKind.Camera;
    public bool LyricSweep = true;
    public PoseSplit Split = PoseSplit.Auto;
    public PoseFormation Formation = PoseFormation.Multiline;
    public List<StylePreset> CustomPresets = [];
    private const string DefaultPreset = "海盐奶霜狼";
    public string PresetName = DefaultPreset;

    internal static readonly StylePreset[] BuiltIns =
    [
        new(DefaultPreset, VisualStyle.Capture(new Configuration())),
        GradientPreset("葡萄气泡狼", 0xE7C9FF, 0xA582FF, 0xBC66FF, 1.10f, 22, ParticleShape.Diamond),
        GradientPreset("蓝莓苏打狼", 0xAAEFFF, 0x70AEFF, 0x42CCFF, 1.05f, 22, ParticleShape.Filament),
        GradientPreset("奶油橙子狼", 0xFFE69A, 0xFFAA70, 0xFFAE62, 0.80f, 18, ParticleShape.SoftDot),
        GradientPreset("蜜桃气泡狼", 0xFFCCE2, 0xFF879B, 0xFFA9CF, 0.88f, 20, ParticleShape.Halo),
        GradientPreset("薄荷松石狼", 0x2DD4BF, 0x00C8B8, 0x8AF0DC, 0.76f, 18, ParticleShape.Shard),
        new("彩虹糖霜狼", new(Vector3.One, Rgb(0xE7E5FF), 0.78f, true, 0.14f, 5, true, 24)
        {
            Raster = new() { Rainbow = true },
            Dynamics = new() { Shape = ParticleShape.Star },
        }),
    ];

    private static Vector3 Rgb(int rgb) => new Vector3(rgb >> 16, (rgb >> 8) & 255, rgb & 255) / 255f;

    private static StylePreset GradientPreset(string name, int face, int end, int glow, float strength,
                                              int count, ParticleShape shape) =>
        new(name, new(Rgb(face), Rgb(glow), strength, true, 0.14f, 5, true, count)
        {
            Raster = new() { Gradient = true, GradientEnd = Rgb(end) },
            Dynamics = new() { Shape = shape },
        });

    internal static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal StylePreset? FindPreset(string name) =>
        Array.Find(BuiltIns, p => SameName(p.Name, name)) ?? CustomPresets.Find(p => SameName(p.Name, name));

    internal bool ApplyPreset(string name)
    {
        if (FindPreset(name.Trim()) is not { } preset) return false;
        preset.Style.Apply(this);
        PresetName = preset.Name;
        return true;
    }

    internal bool SavePreset(string name)
    {
        name = name.Trim();
        if (!StyleLimits.Fits(name, 128, 512) || name.Length == 0 || Array.Exists(BuiltIns, p => SameName(p.Name, name))) return false;
        int index = CustomPresets.FindIndex(p => SameName(p.Name, name));
        var preset = new StylePreset(name, VisualStyle.Capture(this));
        if (index < 0) CustomPresets.Add(preset);
        else CustomPresets[index] = preset;
        PresetName = name;
        return true;
    }

    internal bool DeletePreset(string name)
    {
        int index = CustomPresets.FindIndex(p => SameName(p.Name, name));
        if (index < 0) return false;
        CustomPresets.RemoveAt(index);
        if (SameName(PresetName, name)) PresetName = "";
        return true;
    }
    public bool UseLrclib = true, UseNetEase, Translation = true;
    public string LrcDirectory = "";
    public int OffsetMs;
    public bool Atmosphere = true, Repeat = true, AmbientStars = true;
    public float RepeatSeconds = 32, RepeatMeters = 75;
    public string TitleFormat = "♪ {title} — {artist}";

    public InstrumentalMode InstrumentalDisplay = InstrumentalMode.Title;
    public PatternSource PatternSource = PatternSource.FollowParticles;
    public ParticleShape PatternShape = ParticleShape.SoftDot;
    public string PatternTexture = "";
    public float PatternInterval = 4.5f, PatternScale = 1.5f;
    internal bool ShowsTitles => Atmosphere && InstrumentalDisplay is InstrumentalMode.Title or InstrumentalMode.Both;
    internal bool ShowsPatterns => Atmosphere && InstrumentalDisplay is InstrumentalMode.Pattern or InstrumentalMode.Both;

    public bool Migrate()
    {
        bool repaired = CustomPresets == null;
        CustomPresets ??= [];
        repaired |= CustomPresets.RemoveAll(p => p?.Style == null || string.IsNullOrWhiteSpace(p.Name) || !StyleLimits.Fits(p.Name, 128, 512)) > 0;
        if (Dynamics == null) { Dynamics = new(); repaired = true; }
        if (Raster == null) { Raster = new(); repaired = true; }
        if (PresetName is "星辉冷白" or "幽紫魅影" or "冰蓝霓虹" or "映画暖金" or "极简纯白" &&
            !CustomPresets.Exists(p => SameName(p.Name, PresetName)))
        {
            PresetName = ""; // Keep the saved appearance, including manual changes to an old built-in.
            repaired = true;
        }
        if (Placement == SpawnMode.WakeTrail) { Placement = SpawnMode.TrailPath; repaired = true; }
        if (Placement == SpawnMode.Skyward || !Enum.IsDefined(Placement)) { Placement = SpawnMode.ForwardFan; repaired = true; }
        if (!Enum.IsDefined(WorldAnchor)) { WorldAnchor = WorldAnchorMode.World; repaired = true; }
        repaired |= RepairNumber(ref Distance, 3, 35, 14);
        repaired |= RepairNumber(ref Elevation, 0.2f, 8, 1.38f);
        repaired |= RepairNumber(ref ShatterStrength, 0.25f, 2, 1);
        if (Anchor is not (PoseAnchorKind.Camera or PoseAnchorKind.Player)) { Anchor = PoseAnchorKind.Camera; repaired = true; }
        if (!Enum.IsDefined(Formation)) { Formation = PoseFormation.Multiline; repaired = true; }
        if (!Enum.IsDefined(Split)) { Split = PoseSplit.Auto; repaired = true; }
        if (!Enum.IsDefined(InstrumentalDisplay)) { InstrumentalDisplay = InstrumentalMode.Title; repaired = true; }
        if (!Enum.IsDefined(PatternSource)) { PatternSource = PatternSource.FollowParticles; repaired = true; }
        if (!Enum.IsDefined(PatternShape) || PatternShape == ParticleShape.CustomPng) { PatternShape = ParticleShape.SoftDot; repaired = true; }
        if (PatternTexture != "" && !DynamicStyle.PlainPngName(PatternTexture)) { PatternTexture = ""; repaired = true; }
        repaired |= RepairNumber(ref PatternInterval, 1.5f, 30, 4.5f);
        repaired |= RepairNumber(ref PatternScale, 0.6f, 3, 1.5f);
        repaired |= RepairNumber(ref RandomSpreadDeg, 10, 180, 55);
        repaired |= RepairNumber(ref RandomDistanceRange, 0, 12, 3.5f);
        repaired |= RepairNumber(ref RandomElevationRange, 0, 4, 0.55f);
        repaired |= RepairNumber(ref RepeatSeconds, 5, 180, 32);
        repaired |= RepairNumber(ref RepeatMeters, 0, 500, 75);
        if (OffsetMs is < -5000 or > 5000) { OffsetMs = Math.Clamp(OffsetMs, -5000, 5000); repaired = true; }
        if (MaxPlanes is < 1 or > 16) { MaxPlanes = Math.Clamp(MaxPlanes, 1, 16); repaired = true; }
        if (!StyleLimits.Fits(LrcDirectory, 512, 2048)) { LrcDirectory = ""; repaired = true; }
        if (!StyleLimits.Fits(TitleFormat, 256, 1024)) { TitleFormat = "♪ {title} — {artist}"; repaired = true; }
        if (!StyleLimits.Fits(PresetName, 128, 512)) { PresetName = ""; repaired = true; }

        var active = VisualStyle.Capture(this);
        var valid = active.Checked(repair: true);
        if (Version < 6) valid = valid.WithLegacyInteraction().UpgradeAppearance();
        if (active != valid) { valid.Apply(this); repaired = true; }
        for (int i = 0; i < CustomPresets.Count; i++)
        {
            var preset = CustomPresets[i];
            var style = Version < 5 ? preset.Style.UpgradeFromV4(valid) : preset.Style;
            if (!float.IsFinite(style.ShatterStrength)) style = style with { ShatterStrength = 1 };
            style = style.Checked(repair: true);
            if (Version < 6) style = style.WithLegacyInteraction().UpgradeAppearance();
            if (style == preset.Style) continue;
            CustomPresets[i] = preset with { Style = style };
            repaired = true;
        }
        if (Version >= CurrentVersion) return repaired;
        Version = CurrentVersion;
        return true;
    }

    private static bool RepairNumber(ref float value, float min, float max, float fallback)
    {
        float bounded = float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        if (bounded == value) return false;
        value = bounded;
        return true;
    }
}
