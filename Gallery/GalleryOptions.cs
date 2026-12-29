namespace WorldLyrics.Gallery;

public enum GallerySpawnMode
{
    CameraFront = 0,
    PlayerFront = 1,
    ForwardFan = 2,
    Around360 = 3,
    TrailPath = 4,
    OverheadRing = 5,
}

public enum GalleryEntryEffect
{
    SmoothFade = 0,
    FloatUp = 1,
    ScaleFade = 2,
    SweepReveal = 3,
}

[Serializable]
public sealed class GalleryOptions
{
    internal const int CurrentVersion = 1;
    public int Version { get; set; } = CurrentVersion;

    public bool Enabled;
    public string ImageDirectory = "";
    public bool IncludeSubdirectories;

    public bool HideInDuty = true;
    public bool HideInCutscene = true;
    public bool HideInCombat, EnableGPose = true;
    public bool ShowImagesWhenUiHidden = true;
    public bool OccludeByGameWindows = true;
    public bool DepthOcclusion;

    public GallerySpawnMode Placement = GallerySpawnMode.ForwardFan;
    public WorldAnchorMode WorldAnchor = WorldAnchorMode.World;
    internal bool LeavesTrail => Placement == GallerySpawnMode.TrailPath;
    internal WorldAnchorMode EffectiveAnchor => LeavesTrail ? WorldAnchorMode.World : WorldAnchor;

    public float Distance = 12f;
    public float Elevation = 1.55f;
    public float ImageHeight = 1.65f;
    public float RandomSpreadDeg = 55f;
    public float RandomDistanceRange = 3.5f;
    public float RandomElevationRange = 0.6f;
    public int MaxPlanes = 4;

    public bool AutoSpawn = true;
    public bool RandomOrder = true;
    public float Interval = 6.5f;
    public float FadeIn = 0.45f;
    public float Hold = 14f;
    public float FadeOut = 0.65f;

    public FrameMode FrameMode = FrameMode.Auto;
    public Vector3 FrameColor = new(1f, 1f, 1f);
    public float FrameOpacity = 0.45f;
    public float CornerRadius = 10f;
    public bool SoftShadow = true;
    public int MaxTextureSide = 1024;

    public float Opacity = 1f;
    public bool DistanceFade;
    public bool ReadableBackface = true;
    public float PlaneCurvature;
    public GalleryEntryEffect EntryEffect = GalleryEntryEffect.SmoothFade;
    public bool Hover = true;
    public float BreathSpeed = 1f;
    public float BreathAmplitude = 1f;

    internal ImageStyle ImageStyle => new(FrameMode, FrameColor, FrameOpacity, CornerRadius, SoftShadow, MaxTextureSide);

    internal bool AllowsScene(bool gpose, bool duty, bool cutscene, bool combat) =>
        gpose ? EnableGPose : !(HideInDuty && duty || HideInCutscene && cutscene || HideInCombat && combat);

    public bool Migrate()
    {
        bool repaired = false;
        if (ImageDirectory == null)
        {
            ImageDirectory = "";
            repaired = true;
        }
        if (ImageDirectory.Length > 512)
        {
            ImageDirectory = "";
            repaired = true;
        }
        if (!Enum.IsDefined(Placement)) { Placement = GallerySpawnMode.ForwardFan; repaired = true; }
        if (!Enum.IsDefined(WorldAnchor)) { WorldAnchor = WorldAnchorMode.World; repaired = true; }
        if (!Enum.IsDefined(EntryEffect)) { EntryEffect = GalleryEntryEffect.SmoothFade; repaired = true; }
        if (!Enum.IsDefined(FrameMode)) { FrameMode = FrameMode.Auto; repaired = true; }

        repaired |= Configuration.RepairNumber(ref Distance, 2.5f, 35f, 12f);
        repaired |= Configuration.RepairNumber(ref Elevation, 0.2f, 8f, 1.55f);
        repaired |= Configuration.RepairNumber(ref ImageHeight, 0.4f, 6f, 1.65f);
        repaired |= Configuration.RepairNumber(ref RandomSpreadDeg, 10f, 180f, 55f);
        repaired |= Configuration.RepairNumber(ref RandomDistanceRange, 0f, 12f, 3.5f);
        repaired |= Configuration.RepairNumber(ref RandomElevationRange, 0f, 4f, 0.6f);
        if (MaxPlanes is < 1 or > 12) { MaxPlanes = Math.Clamp(MaxPlanes, 1, 12); repaired = true; }

        repaired |= Configuration.RepairNumber(ref Interval, 1f, 60f, 6.5f);
        repaired |= Configuration.RepairNumber(ref FadeIn, 0.05f, 3f, 0.45f);
        repaired |= Configuration.RepairNumber(ref Hold, 1.5f, 60f, 14f);
        repaired |= Configuration.RepairNumber(ref FadeOut, 0.05f, 3f, 0.65f);

        repaired |= RepairColor(ref FrameColor, Vector3.One);
        repaired |= Configuration.RepairNumber(ref FrameOpacity, 0.05f, 1f, 0.45f);
        repaired |= Configuration.RepairNumber(ref CornerRadius, 0f, 32f, 10f);
        if (MaxTextureSide is not (512 or 1024 or 1536)) { MaxTextureSide = 1024; repaired = true; }

        repaired |= Configuration.RepairNumber(ref Opacity, 0.15f, 1f, 1f);
        repaired |= Configuration.RepairNumber(ref PlaneCurvature, -1f, 1f, 0f);
        repaired |= Configuration.RepairNumber(ref BreathSpeed, 0f, 4f, 1f);
        repaired |= Configuration.RepairNumber(ref BreathAmplitude, 0f, 4f, 1f);

        if (Version < CurrentVersion)
        {
            Version = CurrentVersion;
            repaired = true;
        }
        return repaired;
    }

    private static bool RepairColor(ref Vector3 color, Vector3 fallback)
    {
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z))
        {
            color = fallback;
            return true;
        }
        var clamped = Vector3.Clamp(color, Vector3.Zero, Vector3.One);
        if (clamped == color) return false;
        color = clamped;
        return true;
    }
}
