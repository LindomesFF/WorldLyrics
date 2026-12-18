using System.Text.Json.Serialization;
using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

internal readonly record struct CameraFrame(Vector3 Eye, Vector3 Forward, Matrix4x4 ViewProjection, Vector2 ScreenCenter, Vector2 HalfSize)
{
#if WORLDLYRICS_DEPTH
    internal Core.DepthOcclusion.DepthMapping? RenderDepth { get; init; }
    internal string? DepthUnavailableReason { get; init; }
#endif
    public static bool TryRead(out CameraFrame frame) => LocalMemory.TryReadCamera(out frame);
    public Vector3 Clip(Vector3 p) => Homogeneous(Vector4.Transform(new Vector4(p, 1), ViewProjection));
    public Vector3 ClipDirection(Vector3 p) => Homogeneous(Vector4.Transform(new Vector4(p, 0), ViewProjection));
    private static Vector3 Homogeneous(Vector4 p) => new(p.X, p.Y, p.W);
    public Vector2 Screen(Vector3 clip) => ScreenCenter + HalfSize * new Vector2(clip.X, -clip.Y) / clip.Z;
}

internal sealed class PoseAdjustment
{
    internal PoseAdjustment Checked() => new()
    {
        Forward = StyleLimits.Number(Forward,-10,10), Side = StyleLimits.Number(Side,-8,8),
        Height = StyleLimits.Number(Height,-5,5), Pitch = StyleLimits.Number(Pitch,-45,45),
        Yaw = StyleLimits.Number(Yaw,-180,180), Scale = StyleLimits.Number(Scale,0.4f,2.5f),
        Opacity = StyleLimits.Number(Opacity,0.1f,1),
    };
    internal void Sanitize()
    {
        Forward = float.IsFinite(Forward) ? Math.Clamp(Forward, -10f, 10f) : 0f;
        Side = float.IsFinite(Side) ? Math.Clamp(Side, -8f, 8f) : 0f;
        Height = float.IsFinite(Height) ? Math.Clamp(Height, -5f, 5f) : 0f;
        Yaw = float.IsFinite(Yaw) ? Math.Clamp(Yaw, -180f, 180f) : 0f;
        Pitch = float.IsFinite(Pitch) ? Math.Clamp(Pitch, -45f, 45f) : 0f;
        Scale = float.IsFinite(Scale) ? Math.Clamp(Scale, 0.4f, 2.5f) : 1f;
        Opacity = float.IsFinite(Opacity) ? Math.Clamp(Opacity, 0.10f, 1f) : 1f;
    }
    [JsonInclude] public float Forward, Side, Height, Yaw, Pitch;
    [JsonInclude] public float Scale = 1f;
    public float Opacity { get; set => field = StyleLimits.Number(value, 0.10f, 1); } = 1f;
}

internal sealed partial class WorldScene(TextureCache cache, Configuration config, ParticleCatalog? particles = null)
{
    internal sealed record Plane(string Text, Vector3 Center, Vector3 Normal, Vector3 Right,
                                 double Born, double Created, bool Ambient, float Seed, string? Translation = null)
    {
        public Vector3 Center { get; set; } = Center;
        public Vector3 Normal { get; set; } = Normal;
        public Vector3 Right { get; set; } = Right;
        public LayoutPass Layout;
        public double FinishedAt = double.PositiveInfinity;
        public PatternCard? Pattern;
        public TextureCache.Key TextureKey;
        public bool LivePlacement;
        public Vector3? FollowOffset;
        public Vector3 SpringCenter, SpringVelocity;
        public string? Translation { get; set; } = Translation;
        public string Caption = (Translation == null ? Text : Text + "\n" + Translation).Replace('\n', ' ');
        public PoseAdjustment Adjustment = new();
        public ShatterEffect? Burst;
        public Feedback Feedback;
        public BurstRecipe? Recipe;
        public double BurstBorn, SweepOffset;
        public Ink? RestoreInk;
        public PoseAnchor Basis => new(Center, Right, Vector3.Cross(Normal, Right), -Normal);
        public Vector3 Vertical = Vector3.UnitY;
        public double RippleBorn = double.NegativeInfinity;
        public Vector2 RippleContact;
        public bool Touching, OpenLyricOnImport;
        public RippleField Wave;
        public double Exit = double.PositiveInfinity;

        // Prepared and pinned once for all clip rectangles in the current Draw call.
        public Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? Texture;
        public PlanePose Pose;
        public float HalfWidth, HalfHeight, Age, Alpha, Flash, OpacityFactor;
        public Vector2 GlyphSize;
        public Vector4 InkBounds = new(-0.85f, -0.75f, 0.85f, 0.75f);
        public float RowSplit;
        public float Reveal = 1;
        public bool SkipReveal;
        public float ModeScale = 1f;
        public float WidthLimit = 30f, HeightLimit = float.PositiveInfinity;
        public double SweepDuration, LastLyricTime;
        public double? PlaybackElapsed;
        public double ResumeTime, ResumeCorrection;
        public double SweepElapsed(double now) => PlaybackElapsed is { } elapsed
            ? elapsed + ResumeCorrection * (1 - Smooth((float)((now - ResumeTime) / 0.35)))
            : now - Created + SweepOffset;
        public bool FramePin;
        public Vector3 AdjustedCenter
        {
            get
            {
                Adjustment.Sanitize();
                return Center - Normal * Adjustment.Forward + Right * Adjustment.Side + Vertical * Adjustment.Height;
            }
        }
    }

    private Ink ink = new(config);
    internal CompanionBoard Board { get; } = new();
    private int fontGeneration;
    public void RefreshInk(bool fontsChanged = false)
    {
        if (fontsChanged) fontGeneration++;
        if (fontsChanged || !ink.Matches(config)) ink = new(config, fontGeneration);
        cache?.WarmOrnament(config.Raster.Decoration);
    }

    internal const int Capacity = 16;
    private readonly List<Plane> planes = new(Capacity);
    private readonly Stack<ShatterEffect> available = new(Enumerable.Range(0, Capacity * 2).Select(_ => new ShatterEffect()));
    private readonly GameWindowMask mask = new();
    private Vector3? lastFeet;
    private Vector3 smoothedVelocity, instantVelocity, fromFeet, trailHeading;
    private int trailSide = 1;
    private int roadsideSlot;
    private double lastDrawTime, lastStepTime, realTime;
    private Plane? currentLyric;
    public double Time { get; private set; }
    public bool Frozen { get; private set; }
    public IReadOnlyList<Plane> Planes => planes;
    private Plane? selection;
    public Plane? Selected
    {
        get => selection is { Recipe: null } ? selection : planes.FindLast(static p => p.Recipe == null);
        set => selection = value;
    }

    private static float Smooth(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

    public void BeginFrame(bool freeze) => BeginFrame(freeze, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    internal void BeginFrame(bool freeze, double now)
    {
        if (realTime == 0) Time = now;
        else if (!Frozen && !freeze) Time += now - realTime;
        realTime = now;
        if (freeze != Frozen)
        {
            if (!freeze) foreach (var p in planes) p.OpenLyricOnImport = false;
            Frozen = freeze;
            if (freeze) SetLifestyleContext(Lifestyle.None, default);
            lastFeet = null;
            sampleFeet = null;
            travelVelocity = default;
            smoothedVelocity = Vector3.Zero;
        }
    }

    public void EndLyric()
    {
        if (currentLyric != null)
        {
            currentLyric.FinishedAt = Time;
            currentLyric.SkipReveal = true;
            currentLyric.SweepDuration = 0;
        }
        currentLyric = null;
    }

    public void UpdateLyric(double elapsed, bool resumed, string? translation = null)
    {
        if (currentLyric is not { } p) return;
        // Warm the bilingual face while the original stays visible. Keep position, timing and animation.
        if (p.Translation == null && translation is { Length: > 0 } && p.Recipe == null && !Frozen)
        {
            var key = new TextureCache.Key(p.Text, translation, ink);
            if (cache.Get(ref key, out _, out _) != null)
            {
                p.Translation = translation;
                p.Caption = (p.Text + "\n" + translation).Replace('\n', ' ');
                if (p.Layout == LayoutPass.None && p.GlyphSize != default && CanCompose)
                    p.Layout = LayoutPass.FitOnly;
            }
        }
        if (resumed && p.PlaybackElapsed.HasValue)
        {
            p.ResumeCorrection = p.SweepElapsed(Time) - elapsed;
            p.ResumeTime = Time;
        }
        p.PlaybackElapsed = elapsed;
        if (elapsed < p.SweepDuration) p.LastLyricTime = Time;
    }

    public void TrackMovement(Vector3 player, CameraFrame? camera = null, bool inFlight = false, bool gpose = false,
                              bool mounted = false)
    {
        inGPose = gpose;
        onMount = mounted || inFlight;
        float dt = lastDrawTime > 0 ? (float)Math.Clamp(realTime - lastDrawTime, 0.0005, 0.25) : 1f / 60f;
        SampleTravel(player, dt, inFlight, gpose);
        fromFeet = lastFeet ?? player;
        // When position updates are slower than rendering, test a step against the
        // elapsed movement time. Keep the original frame delta for anchor animation.
        float stepDt = travelVelocity == default ? dt : Math.Max(dt, (float)Math.Min(0.05, realTime - lastStepTime));
        if (player != fromFeet || travelVelocity == default) lastStepTime = realTime;
        if (Frozen || realTime - lastDrawTime > 0.25 || Vector3.DistanceSquared(player, fromFeet) > 900f * stepDt * stepDt)
            fromFeet = player;
        lastFeet = player;
        lastDrawTime = realTime;
        if (!Frozen && camera is { } view) UpdateWorldAnchors(player, view, dt);
        instantVelocity = (player - fromFeet) / stepDt;
        if (instantVelocity != default || travelVelocity == default)
            smoothedVelocity = Vector3.Lerp(smoothedVelocity, instantVelocity, 1f - MathF.Exp(-16f * stepDt));
        var heading = new Vector3(instantVelocity.X, 0, instantVelocity.Z);
        if (!Frozen && heading.LengthSquared() > 0.0004f)
            trailHeading = Vector3.Normalize(heading);
    }

    public void Clear(bool keepMovement = false)
    {
        SetLifestyleContext(Lifestyle.None, default);
        while (planes.Count > 0) Remove(planes.Count - 1);
        trailSide = 1;
        roadsideSlot = 0;
        ringSlot = 0;
        if (keepMovement) return;
        lastFeet = sampleFeet = null;
        smoothedVelocity = trailHeading = travelVelocity = Vector3.Zero;
        lastDrawTime = 0;
    }

    private void Remove(int index)
    {
        var p = planes[index];
        ClearFeedback(p);
        if (p.Burst is { } burst)
        {
            cache.Unpin(p.TextureKey);
            burst.Texture = null;
            p.Burst = null;
            available.Push(burst);
        }
        if (ReferenceEquals(selection, p)) selection = null;
        if (ReferenceEquals(currentLyric, p)) EndLyric();
        planes.RemoveAt(index);
    }

    private float Spacing(Vector3 center)
    {
        float distance = float.PositiveInfinity;
        foreach (var p in planes)
            if (Time <= ExitTime(p))
                distance = MathF.Min(distance, Vector3.DistanceSquared(p.AdjustedCenter, center));
        return distance;
    }

    private (Vector3 Center, Vector3 Front) RandomPlacement(Vector3 player, TravelPlacement placement, bool around)
    {
        var heading = placement.Heading;
        float baseAngle = MathF.Atan2(heading.X, heading.Z);
        float distanceRange = float.Lerp(config.RandomDistanceRange, Math.Min(config.RandomDistanceRange, 0.35f), placement.Focus);
        float heightRange = float.Lerp(config.RandomElevationRange, Math.Min(config.RandomElevationRange, 0.10f), placement.Focus);
        float best = -1f;
        var result = (player, heading);
        for (int i = 0; i < 8; ++i)
        {
            float angle = around ? Random.Shared.NextSingle() * MathF.Tau : baseAngle + Signed() * placement.Spread;
            var front = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle));
            float dist = MathF.Max(around ? 2.2f : 3f, placement.Distance + Signed() * distanceRange);
            float elev = MathF.Max(0.55f, config.Elevation + Signed() * heightRange) + placement.Rise;
            var center = player + front * dist + Vector3.UnitY * elev;
            float spacing = Spacing(center);
            if (spacing > best) { best = spacing; result = (center, front); }
            if (spacing >= 36f) break;
        }
        return result;
    }

    private static float Signed() => 2f * Random.Shared.NextSingle() - 1f;

    private enum RoadsideZone { Ahead, Beside, Behind }

    private Vector3? RoadsideCenter(Vector3 player, TravelPlacement placement, Vector3 side, float speed, CameraFrame camera)
    {
        const float spacing = 5f, eyeClearance = 4.6f;
        var heading = placement.Heading;
        float lateralOffset = 3.0f + Math.Max(0f, config.TextHeight - 0.85f) * 0.9f + 1.2f * Random.Shared.NextSingle();
        var lane = player + side * lateralOffset + Vector3.UnitY * config.Elevation;
        ReadOnlySpan<RoadsideZone> zones = (RoadsideZone)roadsideSlot switch
        {
            RoadsideZone.Ahead  => [RoadsideZone.Ahead, RoadsideZone.Beside, RoadsideZone.Behind],
            RoadsideZone.Beside => [RoadsideZone.Beside, RoadsideZone.Ahead, RoadsideZone.Behind],
            _                   => [RoadsideZone.Behind, RoadsideZone.Beside, RoadsideZone.Ahead],
        };
        roadsideSlot = (roadsideSlot + 1) % 3;

        foreach (var zone in zones)
        {
            if (zone == RoadsideZone.Ahead)
            {
                float ahead = Math.Clamp(config.Distance * 0.55f, 3.5f, 9.5f) + Math.Clamp(speed * 0.35f, 0f, 4.5f);
                ahead = float.Lerp(ahead, Math.Max(ahead, placement.Distance), placement.Focus);
                for (int i = 0; i <= Capacity / 2 + 1; i++)
                    if (VisibleSlot(ahead + i * spacing) is { } center) return center;
            }
            else
            {
                float first = zone == RoadsideZone.Beside ? -0.5f : -4.5f;
                if (VisibleSlot(first + 3f * Random.Shared.NextSingle()) is { } preferred) return preferred;
                for (int i = 0; i <= 4; i++)
                    if (VisibleSlot(first + i * 0.75f) is { } center) return center;
            }
        }
        return null;

        Vector3? VisibleSlot(float along)
        {
            float rise = Math.Clamp(along / placement.Distance, -1, 1) * placement.Rise;
            var candidate = lane + heading * along + Vector3.UnitY * rise;
            var clip = camera.Clip(candidate);
            return clip.Z >= PerspectivePlane.Near + PerspectivePlane.FadeRange + 1.5f &&
                   MathF.Abs(clip.X) <= clip.Z * 0.88f && MathF.Abs(clip.Y) <= clip.Z * 0.88f &&
                   Vector3.DistanceSquared(candidate, camera.Eye) >= eyeClearance * eyeClearance &&
                   Spacing(candidate) >= spacing * spacing ? candidate : null;
        }
    }

    private double ExitTime(Plane p) =>
        (p.OpenLyricOnImport && Frozen || ReferenceEquals(p, currentLyric) && p.PlaybackElapsed < p.SweepDuration)
            ? p.Exit : Math.Min(p.Exit, Math.Max(p.Born + config.FadeIn + config.Hold, p.LastLyricTime));

    internal void SpawnPattern(Vector3 player, float yaw, CameraFrame camera)
    {
        if (Frozen) return;
        Spawn("图案牌", player, yaw, camera, false, pattern: PatternCard.Select(config));
    }

    public void Spawn(string text, Vector3 player, float yaw, CameraFrame camera, bool ambient,
                      double sweepDuration = 0, bool synced = false, string? translation = null, PatternCard? pattern = null,
                      double? remainingSeconds = null)
    {
        if (!float.IsFinite(player.LengthSquared()) || !float.IsFinite(yaw)) return;
        var feet = player;
        if (config.EffectiveAnchor == WorldAnchorMode.Stage && StagePosition is { } stage) player = stage;
        var playerFront = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
        var horizontal = new Vector3(camera.Forward.X, 0, camera.Forward.Z);
        var cameraFront = horizontal.LengthSquared() > 0.0001f ? Vector3.Normalize(horizontal) : playerFront;
        var front = config.Placement == SpawnMode.PlayerFront ? playerFront : cameraFront;
        if (config.LeavesTrail && trailHeading != Vector3.Zero) front = trailHeading;
        var placement = PredictPlacement(front, remainingSeconds);
        var center = player + front * placement.Distance + Vector3.UnitY * (config.Elevation + placement.Rise);
        int slot = ringSlot;
        if (config.LeavesTrail)
        {
            var heading = placement.Heading;
            var side = Vector3.Cross(heading, Vector3.UnitY) * trailSide;
            float speed = new Vector2(smoothedVelocity.X, smoothedVelocity.Z).Length();
            if (RoadsideCenter(player, placement, side, speed, camera) is not { } roadside) return;
            center = roadside;
            var (sin, cos) = MathF.SinCos((24f + 8f * Random.Shared.NextSingle()) * MathF.PI / 180f);
            front = Vector3.Normalize(side * cos + heading * sin);
            trailSide = -trailSide;
        }
        else if (config.Placement is SpawnMode.ForwardFan or SpawnMode.Around360)
        {
            bool around = config.Placement == SpawnMode.Around360;
            (center, front) = RandomPlacement(player, placement, around);
            var fromCamera = new Vector3(center.X - camera.Eye.X, 0, center.Z - camera.Eye.Z);
            if (around && fromCamera.LengthSquared() > 0.01f) front = Vector3.Normalize(fromCamera);
        }
        else if (config.Placement == SpawnMode.OverheadRing)
        {
            float angle = (slot % 8) * (MathF.Tau / 8);
            ringSlot = (slot + 1) % 24;
            float radius = 1.2f + (config.Distance - 3) * 0.045f;
            float low = Math.Max(0.85f, config.Elevation * 0.45f);
            float high = config.Elevation * 0.75f + 2.35f;
            float height = float.Lerp(low, high, slot % 3 * 0.5f);
            center = player + new Vector3(MathF.Sin(angle) * radius, height, MathF.Cos(angle) * radius);
        }
        var spawnOffset = center - feet;
        if (config.Placement == SpawnMode.OverheadRing || config.EffectiveAnchor == WorldAnchorMode.Elastic)
            center = WithLensClearance(center, camera);
        if (!float.IsFinite(center.LengthSquared())) return;

        var right = Vector3.Cross(front, Vector3.UnitY);
        right = right.LengthSquared() > 0.000001f ? Vector3.Normalize(right) : Vector3.Cross(playerFront, Vector3.UnitY);
        if (config.Placement == SpawnMode.OverheadRing)
        {
            float sign = (slot & 1) == 0 ? 1 : -1;
            float pitch = sign * (6 + slot % 5) * MathF.PI / 180;
            float roll = sign * (10 + slot % 9) * MathF.PI / 180;
            front = Vector3.Normalize(Vector3.Transform(front, Quaternion.CreateFromAxisAngle(right, pitch)));
            right = Vector3.Normalize(Vector3.Transform(right, Quaternion.CreateFromAxisAngle(-front, roll)));
        }
        bool compose = CanCompose && !ambient && pattern == null;
        bool fixedSlot = config.LeavesTrail || config.Placement is SpawnMode.Around360 or SpawnMode.OverheadRing;
        if (!Frozen && (!compose || fixedSlot))
            foreach (var other in planes)
                if (Vector3.DistanceSquared(other.AdjustedCenter, center) < 1) other.Exit = Math.Min(other.Exit, Time);
        var p = AddPlane(text, center, front, right, ambient, false, translation);
        if (compose)
            p.Layout = fixedSlot ? LayoutPass.FitOnly :
                placement.Focus > 0.35f ? LayoutPass.OnPath : LayoutPass.Place;
        p.Pattern = pattern;
        p.LivePlacement = !config.LeavesTrail && !Frozen;
        if (config.Placement == SpawnMode.OverheadRing) p.ModeScale = 0.65f;
        if (p.LivePlacement && config.EffectiveAnchor == WorldAnchorMode.Elastic)
        {
            p.SpringCenter = feet + spawnOffset;
            p.FollowOffset = spawnOffset;
        }
        p.SweepDuration = sweepDuration;
        if (synced) currentLyric = p;
    }

    private int PlaneLimit => Frozen ? Capacity : Math.Clamp(config.MaxPlanes, 1, Capacity);

    private Plane AddPlane(string text, Vector3 center, Vector3 front, Vector3 right, bool ambient, bool portrait, string? translation = null)
    {
        while (planes.Count >= PlaneLimit) Remove(0);
        var p = new Plane(text, center, -front, right, Time - (portrait || Frozen ? config.FadeIn : 0),
                          Time, ambient, Random.Shared.NextSingle() * 1000, translation) { SkipReveal = portrait || Frozen };
        planes.Add(p);
        if (portrait) Selected = p;
        return p;
    }


    public void SpawnPortrait(string text, in CameraFrame camera, PoseAnchor frame)
    {
        var blocks = PortraitLayout.Split(text, config.Formation, config.Split, PlaneLimit);
        SpawnBlocks(blocks, camera, frame);
    }

    internal void SpawnSelected(IReadOnlyList<PortraitLine> lines, in CameraFrame camera, PoseAnchor frame)
    {
        SpawnBlocks(PortraitLayout.SplitSelected(lines, config.Formation, config.Split, PlaneLimit), camera, frame);
    }

    private void SpawnBlocks(IReadOnlyList<PortraitLine> lines, in CameraFrame camera, PoseAnchor frame)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var slot = FormationSlot(i, lines.Count, camera, frame);
            var p = AddPlane(lines[i].Text, slot.Center, slot.Facing, slot.Right, false, true, lines[i].Translation);
            p.WidthLimit = slot.Width;
            p.HeightLimit = slot.Height;
        }
    }

    internal int Rearrange(in CameraFrame camera, PoseAnchor frame)
    {
        int count = planes.Count(p => p.Recipe == null);
        int slotIndex = 0;
        for (int i = 0; i < planes.Count; i++)
        {
            var old = planes[i];
            if (old.Recipe != null) continue;
            var slot = FormationSlot(slotIndex++, count, camera, frame);
            var moved = old with { Center = slot.Center, Normal = -slot.Facing, Right = slot.Right,
                LivePlacement = false, FollowOffset = null, Layout = LayoutPass.None, FinishedAt = double.PositiveInfinity,
                Vertical = Vector3.UnitY, WidthLimit = slot.Width, HeightLimit = slot.Height,
                ModeScale = 1f, Adjustment = new() { Opacity = old.Adjustment.Opacity }, RippleBorn = double.NegativeInfinity, Touching = false };
            planes[i] = moved;
            if (ReferenceEquals(currentLyric, old)) currentLyric = moved;
            if (ReferenceEquals(selection, old)) selection = moved;
        }
        return count;
    }

    private (Vector3 Center, Vector3 Facing, Vector3 Right, float Width, float Height) FormationSlot(
        int i, int count, in CameraFrame camera, PoseAnchor frame)
    {
        var forward = frame.Forward;
        var right = frame.Right;
        var up = frame.Up;
        var anchor = frame.Origin;
        float distance = Math.Max(3, config.Distance);
        var eye = anchor - forward * distance;
        if (config.Formation == PoseFormation.Multiline)
        {
            var level = Vector3.Cross(forward, Vector3.UnitY);
            // Reflow keeps one independently adjustable card per original line.
            float spacing = config.TextHeight * 1.35f;
            return (frame.MultilineOrigin + up * ((0.5f * (count-1) - i) * spacing), forward,
                level.LengthSquared() > 0.000001f ? Vector3.Normalize(level) : right,
                12, count == 1 ? float.PositiveInfinity : spacing);
        }
        var vp = camera.ViewProjection;
        float halfW = distance / Math.Max(0.01f, new Vector3(vp.M11, vp.M21, vp.M31).Length());
        float halfH = distance / Math.Max(0.01f, new Vector3(vp.M12, vp.M22, vp.M32).Length());
        float arc = MathF.Atan(0.78f * halfW / distance);
        float t = count == 1 ? 0 : 2f * i / (count - 1) - 1;
        var center = anchor;
        float width = 12, height = float.PositiveInfinity;
        switch (config.Formation)
        {

            case PoseFormation.Ring360:
                float theta = MathF.Tau * i / count;
                var radial = forward * MathF.Cos(theta) + right * MathF.Sin(theta);
                float radius = Math.Clamp(distance * 0.42f, 2, 10);
                center = anchor + radial * radius;
                width = count == 1 ? 12 : 1.8f * radius * MathF.Sin(MathF.PI / count);
                break;
            case PoseFormation.TwinWings:
            case PoseFormation.VerticalFlanks:
                int pairs = count / 2;
                bool middle = count % 2 == 1 && i == count - 1;
                int row = i / 2;
                float side = (i % 2 == 0 ? -1 : 1);
                float step = (row + 1f) / Math.Max(1, pairs);
                bool wings = config.Formation == PoseFormation.TwinWings;
                if (!middle || !wings)
                    center += right * side * halfW * (wings ? 0.24f + 0.6f * step : 0.46f)
                            + up * halfH * (wings ? 0.58f * step : 0.68f - row * 1.36f / Math.Max(1, (count+1)/2-1) + side * 0.06f)
                            + forward * (wings ? step * 0.7f : 0);
                width = halfW * (wings ? 0.6f : 0.76f);
                height = halfH * (wings ? 0.48f : 0.94f) / Math.Max(1, pairs);
                break;
            case PoseFormation.Arc when count > 1:
                float angle = t * arc;
                center = eye + distance * (forward * MathF.Cos(angle) + right * MathF.Sin(angle));
                width = 1.8f * distance * MathF.Sin(arc / (count - 1));
                break;
            case PoseFormation.Stairs when count > 1:
                center += right * (((i & 1) == 0 ? -1 : 1) * halfW * 0.43f) - up * (t * halfH * 0.68f);
                width = halfW * 0.78f;
                height = 2.5f * halfH / (count - 1);
                break;
            case PoseFormation.DepthDiagonal when count > 1:
                float depth = 1 + 0.32f * t;
                center = eye + depth * (forward * distance + right * (t * halfW * 0.57f) + up * (t * halfH * 0.62f));
                width = depth * halfW * 0.70f;
                height = depth * 1.12f * halfH / (count - 1);
                break;
        }
        var facing = Vector3.Normalize(center - (config.Formation == PoseFormation.Ring360 ? anchor : eye));
        var baseline = config.Formation == PoseFormation.Ring360 ? Vector3.Normalize(Vector3.Cross(facing, up))
            : Vector3.Normalize(right - facing * Vector3.Dot(right, facing));
        return (center, facing, baseline, Math.Min(12, width), height);
    }

    private PlanePose Pose(Plane p, Motion motion)
    {
        var adjust = p.Adjustment;
        var rotation = Quaternion.CreateFromAxisAngle(p.Vertical, adjust.Yaw * MathF.PI / 180f)
                     * Quaternion.CreateFromAxisAngle(p.Right, adjust.Pitch * MathF.PI / 180f)
                     * Quaternion.CreateFromAxisAngle(p.Normal, motion.Roll);
        var center = p.AdjustedCenter + p.Right * motion.Offset.X + p.Vertical * motion.Offset.Y + p.Normal * motion.Offset.Z;
        if (config.Hover)
        {
            var d = config.Dynamics;
            float phase = p.Seed + (float)(Time - p.Created) * (MathF.Tau * d.BreathHz);
            float weight = d.BreathAmplitude / 0.045f;
            rotation *= Quaternion.CreateFromAxisAngle(p.Right, weight * 0.016f * MathF.Sin(phase))
                      * Quaternion.CreateFromAxisAngle(p.Normal, weight * 0.009f * MathF.Cos(phase * 0.8f));
            center += p.Vertical * (d.BreathAmplitude * MathF.Sin(phase));
        }
        return new(center, Vector3.Transform(p.Right, rotation), Vector3.Transform(Vector3.Cross(p.Normal, p.Right), rotation),
                   Vector3.Transform(p.Normal, rotation));
    }
    // Start beyond the usual 14 m spawn distance. Smoothstep keeps both ends free of visible jumps.
    internal static float OpacityFactor(float global, float local, bool distanceFade, float squaredDistance)
    {
        float ceiling = Math.Clamp(global, 0.15f, 1) * Math.Clamp(local, 0.10f, 1);
        if (!distanceFade || squaredDistance <= 25 * 25) return ceiling;
        float far = Smooth((MathF.Sqrt(squaredDistance) - 25) / (75 - 25));
        return ceiling * (1 - 0.65f * far);
    }

    public void Submit(CameraFrame camera, Vector3 player, WorldDrawList drawList, bool suppressBoard = false,
        bool skipWindowMask = false)
    {
        if (!Frozen)
            while (planes.Count > Math.Clamp(config.MaxPlanes, 1, Capacity)) Remove(0);
        drawList.AfterFrame(ReleaseFramePins);
        AdvanceLifestylePulses();
        for (int i = 0; i < planes.Count;)
        {
            var p = planes[i];
            double exit = ExitTime(p);
            double end = p.Recipe is { } recipe ? p.BurstBorn +
                (recipe.Style.Dynamics.Interaction == InteractionMode.Meteor ? MeteorEffect.LifetimeFor(recipe.Seed) : ShatterEffect.Lifetime) : exit + config.FadeOut;
            if (!Frozen && Time >= end) { Remove(i); continue; }
            Prepare(p, ink, player, exit, camera);
            if (p.Texture != null)
            {
                float depth = Vector3.DistanceSquared(camera.Eye, p.Pose.Center);
                p.OpacityFactor = OpacityFactor(config.Opacity, p.Adjustment.Opacity, config.DistanceFade, depth);
                p.Alpha *= p.OpacityFactor;
                drawList.Add("lyrics", camera.Clip(p.Pose.Center).Z, camera, (list, cam) => DrawSinglePlane(list, cam, p),
                    !skipWindowMask && config.OccludeByGameWindows, config.DepthOcclusion);
            }
            ++i;
        }
        ApplyLyricFocus(camera);
        if (!suppressBoard && PrepareBoard() is var companion && companion != default)
        {
            var center = Board.Center;
            if ((Frozen || Board.Mode == BoardMode.Stay) && Vector3.DistanceSquared(center, camera.Eye) < 9)
                center = WithLensClearance(center, camera);
            bool boardDepth = config.Board.DepthOcclusion && (Frozen || Board.Mode is BoardMode.Stay or BoardMode.Showcase);
            drawList.Add("board", camera.Clip(center).Z, camera, (list, cam) => DrawBoard(list, cam, companion),
                config.OccludeByGameWindows, boardDepth);
        }
    }

    private void ReleaseFramePins()
    {
        foreach (var p in planes)
        {
            if (p.FramePin) cache.Unpin(p.TextureKey);
            p.FramePin = false;
            if (p.Burst == null) p.TextureKey = default;
            p.Texture = null;
        }
    }

    private void DrawSinglePlane(ImDrawListPtr list, in CameraFrame camera, Plane p)
    {
        var prismNear = Vector3.Clamp(config.Glow * 0.72f + config.Color * 0.28f, Vector3.Zero, Vector3.One);
        var prismFar = Vector3.Clamp(config.Glow * 0.36f + new Vector3(0.06f, 0.08f, 0.14f), Vector3.Zero, Vector3.One);
        if (p.Alpha > 0.002f)
        {
            DrawBody(list, camera, p, prismNear, prismFar);
            if (p.Burst == null && (!p.Ambient || config.AmbientStars)) Stars(list, camera, p);
        }
        if (p.Burst is { } burst)
        {
            var brush = ParticleBrush.Resolve(p.Recipe!.Style.Dynamics, burst.Ink, particles);
            if (burst.IsMeteor) burst.DrawMeteor(list, camera, p.Age, p.OpacityFactor, brush);
            else if (burst.IsCrystal) burst.DrawCrystal(list, camera, p.Age, p.OpacityFactor, brush);
            else burst.DrawDust(list, camera, p.Age, p.OpacityFactor, brush);
        }
    }

    public void Draw(CameraFrame camera, Vector3 player)
    {
        if (!Frozen)
            while (planes.Count > Math.Clamp(config.MaxPlanes, 1, Capacity)) Remove(0);
        Span<int> order = stackalloc int[Capacity];
        Span<float> depths = stackalloc float[Capacity];
        int count = 0;
        try
        {
            AdvanceLifestylePulses();
            for (int i = 0; i < planes.Count;)
            {
                var p = planes[i];
                double exit = ExitTime(p);
                double end = p.Recipe is { } recipe ? p.BurstBorn +
                    (recipe.Style.Dynamics.Interaction == InteractionMode.Meteor ? MeteorEffect.LifetimeFor(recipe.Seed) : ShatterEffect.Lifetime) : exit + config.FadeOut;
                if (!Frozen && Time >= end) { Remove(i); continue; }
                Prepare(p, ink, player, exit, camera);
                if (p.Texture != null)
                {
                    float depth = Vector3.DistanceSquared(camera.Eye, p.Pose.Center);
                    p.OpacityFactor = OpacityFactor(config.Opacity, p.Adjustment.Opacity, config.DistanceFade, depth);
                    p.Alpha *= p.OpacityFactor;
                    int j = count++;
                    while (j > 0 && depths[j - 1] < depth)
                    {
                        order[j] = order[j - 1];
                        depths[j] = depths[j - 1];
                        --j;
                    }
                    order[j] = i;
                    depths[j] = depth;
                }
                ++i;
            }
            ApplyLyricFocus(camera);
            var companion = PrepareBoard();
            if (count == 0 && companion == default) return;
            var list = ImGui.GetBackgroundDrawList();
            var sorted = order[..count];
            if (!config.OccludeByGameWindows || !mask.TryRead())
                DrawPrepared(list, camera, sorted, companion);
            else
                for (int i = 0; i < mask.Visible.Count; ++i)
                {
                    var rect = mask.Visible[i];
                    list.PushClipRect(rect.Min, rect.Max, true);
                    try { DrawPrepared(list, camera, sorted, companion); }
                    finally { list.PopClipRect(); }
                }
        }
        finally
        {
            foreach (var p in planes)
            {
                if (p.FramePin) cache.Unpin(p.TextureKey);
                p.FramePin = false;
                if (p.Burst == null) p.TextureKey = default;
                p.Texture = null;
            }
        }
    }

    private void Prepare(Plane p, Ink ink, Vector3 player, double exit, in CameraFrame camera)
    {
        if (p.Recipe is { } recipe && p.Burst == null)
        {
            if (p.RestoreInk == null)
            {
                var saved = new Configuration();
                recipe.Style.Apply(saved);
                p.RestoreInk = new(saved, fontGeneration);
            }
            p.TextureKey = TextureCache.Key.For(p, p.RestoreInk, particles);
            var pinned = cache.Get(ref p.TextureKey, out _, out p.RowSplit);
            if (pinned == null || !available.TryPop(out var restored)) return;
            cache.Pin(p.TextureKey);
            StartBurst(p, restored, pinned, p.RestoreInk);
        }
        Vector2 glyphSize = default;
        Vector4 inkBounds = default;
        if (p.Burst == null) p.TextureKey = TextureCache.Key.For(p, ink, particles);
        p.Texture = p.Burst?.Texture ?? cache.Get(ref p.TextureKey, out glyphSize, out p.RowSplit, out inkBounds);
        if (p.Texture == null) return;
        if (p.Burst == null)
        {
            p.GlyphSize = glyphSize;
            if (inkBounds != default) p.InkBounds = inkBounds;
            if (p.Layout != LayoutPass.None) Compose(p, player, camera);
            cache.Pin(p.TextureKey);
            p.FramePin = true;
            if (!Animate(p, glyphSize, player, exit, camera.Eye))
                return;
            ClearFeedback(p);
            if (!available.TryPop(out var collision)) { p.Recipe = null; return; }
            StartBurst(p, collision, p.Texture, ink);
            p.FramePin = false; // Transfer this texture pin to the effect until Remove.
            p.Exit = Time;
        }
        p.Age = (float)(Time - p.Burst!.Born);
        p.Reveal = 1;
        p.Pose = p.Burst.Body(p.Age, out float expansion, out p.Alpha, out p.Flash);
        p.HalfWidth = p.Burst.HalfWidth * expansion;
        p.HalfHeight = p.Burst.HalfHeight * expansion;
        p.Wave = new() { Size = new(2*p.HalfWidth, 2*p.HalfHeight), Curvature = config.Dynamics.PlaneCurvature };
    }

    internal bool Animate(Plane p, Vector2 glyphSize, Vector3 player, double exit, Vector3? eye = null)
    {
        p.Adjustment.Sanitize();
        p.Age = (float)(Time - p.Born);
        bool reveal = config.EntryEffect == EntryEffect.SweepReveal;
        if (reveal && Frozen) p.SkipReveal = true;
        float entry = p.Age / config.FadeIn;
        if (reveal && p.SkipReveal) entry = 1;
        else if (reveal && p.SweepDuration > 0 && ReferenceEquals(p, currentLyric))
        {
            float duration = Math.Clamp((float)(p.SweepDuration * 0.72), config.FadeIn, 3.2f);
            entry = (float)(p.SweepElapsed(Time) / duration);
        }
        var motion = Motion.Sample(config.EntryEffect, config.Dynamics, entry,
            reveal && Frozen ? 0 : (float)(Time - exit) / config.FadeOut);
        p.Reveal = motion.Reveal;
        p.Alpha = motion.Alpha;
        p.Flash = motion.Flash;
        p.Pose = Pose(p, motion);
        float scale = NominalScale(p, glyphSize) * p.Adjustment.Scale * motion.Scale;
        if (!float.IsFinite(scale) || scale <= 0) scale = 0.0001f;
        p.HalfWidth = glyphSize.X * scale * 0.5f;
        p.HalfHeight = glyphSize.Y * scale * 0.5f;
        if (p.GlyphSize == default) p.GlyphSize = glyphSize;
        var d = config.Dynamics;
        var mode = d.Interaction;
        bool hit = false;
        Vector3 contact = default;
        if (!Frozen && Time < exit && mode != InteractionMode.None)
            hit = Vector3.DistanceSquared(fromFeet, player) >= 0.000004f &&
                  p.Pose.SurfaceHit(fromFeet, player, p.HalfWidth, p.HalfHeight, d.PlaneCurvature, out contact);
        if (mode == InteractionMode.WaterRipple && hit && !p.Touching)
        {
            var delta = contact - p.Pose.Center;
            p.RippleContact = new(0.5f + Vector3.Dot(delta, p.Pose.Right) / (2*p.HalfWidth),
                                  0.5f - Vector3.Dot(delta, p.Pose.Up) / (2*p.HalfHeight));
            p.RippleBorn = Time;
        }
        if (!Frozen && mode == InteractionMode.WaterRipple)
            p.Touching = p.Pose.SurfaceHit(player, player, p.HalfWidth, p.HalfHeight, d.PlaneCurvature, out _);
        p.Wave = new(p.RippleContact, new(2*p.HalfWidth, 2*p.HalfHeight), (float)(Time-p.RippleBorn),
                     d.RippleStrength, d.RippleFrequency,
                     mode == InteractionMode.WaterRipple, d.RippleSpeed, d.PlaneCurvature);
        if (!hit || mode is not (InteractionMode.Shatter or InteractionMode.Crystal or InteractionMode.Meteor)) return false;
        var velocity = smoothedVelocity.LengthSquared() > instantVelocity.LengthSquared() ? smoothedVelocity : instantVelocity;
        var basis = p.Basis;
        p.BurstBorn = Time;
        bool back = eye.HasValue && Vector3.Dot(eye.Value - p.Pose.Center, p.Pose.Normal) < 0;
        var face = p.Pose.Center;
        if (mode == InteractionMode.Crystal && config.Extrusion)
            face += p.Pose.Normal * ((back ? -0.5f : 0.5f) * config.Thickness * p.Adjustment.Scale);
        p.Recipe = new(basis.ToLocal(face-p.Center), basis.ToLocal(p.Pose.Normal), basis.ToLocal(p.Pose.Right),
                       basis.ToLocal(velocity), basis.ToLocal(contact-p.Center), p.HalfWidth, p.HalfHeight,
                       p.Alpha, Math.Clamp(config.ShatterStrength, 0.25f, 2), Random.Shared.Next(), VisualStyle.Capture(config))
        { MirrorUv = mode == InteractionMode.Crystal && back && config.ReadableBackface };
        return true;
    }

    private void DrawPrepared(ImDrawListPtr list, in CameraFrame camera, ReadOnlySpan<int> order, in BoardFrame companion)
    {
        var prismNear = Vector3.Clamp(config.Glow * 0.72f + config.Color * 0.28f, Vector3.Zero, Vector3.One);
        var prismFar = Vector3.Clamp(config.Glow * 0.36f + new Vector3(0.06f, 0.08f, 0.14f), Vector3.Zero, Vector3.One);
        foreach (int index in order)
        {
            var p = planes[index];
            if (p.Alpha > 0.002f)
            {
                DrawBody(list, camera, p, prismNear, prismFar);
                if (p.Burst == null && (!p.Ambient || config.AmbientStars)) Stars(list, camera, p);
            }
            if (p.Burst is { } burst)
            {
                var brush = ParticleBrush.Resolve(p.Recipe!.Style.Dynamics, burst.Ink, particles);
                if (burst.IsMeteor) burst.DrawMeteor(list, camera, p.Age, p.OpacityFactor, brush);
                else if (burst.IsCrystal) burst.DrawCrystal(list, camera, p.Age, p.OpacityFactor, brush);
                else burst.DrawDust(list, camera, p.Age, p.OpacityFactor, brush);
            }
        }
        if (companion != default) DrawBoard(list, camera, companion);
    }

    private void DrawBody(ImDrawListPtr list, in CameraFrame camera, Plane p, Vector3 prismNear, Vector3 prismFar)
    {
        p.Adjustment.Sanitize();
        var pose = p.Pose;
        float viewSign = Vector3.Dot(camera.Eye - pose.Center, pose.Normal) >= 0 ? 1 : -1;
        bool flip = viewSign < 0 && config.ReadableBackface;
        var right = (flip ? -pose.Right : pose.Right) * p.HalfWidth;
        var up = pose.Up * p.HalfHeight;
        var handle = p.Texture!.Handle;
        var wipe = p.Burst is { IsMeteor: true } meteor ? meteor.Meteor.Wipe(p.Age) : default;
        var face = pose.Center;
        var lighting = p.Feedback.Lighting(Time);
        if (config.Extrusion && config.Thickness > 0)
        {
            int layers = Math.Clamp(config.ExtrusionLayers, 2, 8);
            float thickness = Math.Clamp(config.Thickness, 0, 0.45f) * p.Adjustment.Scale;
            // Symmetric slab: sort the slices far-to-near from either face.
            for (int layer = layers; layer > 0; --layer)
            {
                float fraction = (float)layer / layers;
                float offset = (0.5f - fraction) * thickness * viewSign;
                var color = Vector3.Lerp(prismNear, prismFar, fraction);
                float alpha = p.Alpha * (0.48f * (1.05f - 0.55f * fraction));
                PerspectivePlane.DrawPlane(list, camera, handle, pose.Center + pose.Normal * offset, right, up,
                                          Vector2.Zero, TextRaster.FaceUvMax, ImGui.ColorConvertFloat4ToU32(new Vector4(color, alpha)), p.Wave, pose.Normal, flip: flip, reveal: p.Reveal, direction: config.Dynamics.SweepDirection, wipe: wipe,
                                          lighting: lighting.Cue == LifestyleCue.Poor ? lighting : default);
            }
            face += pose.Normal * (0.5f * thickness * viewSign);
        }
        int firstFaceVertex = list.VtxBuffer.Size;
        PerspectivePlane.DrawPlane(list, camera, handle, face, right, up, Vector2.Zero, TextRaster.FaceUvMax,
                                   ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, p.Alpha)), p.Wave, pose.Normal, flip: flip, reveal: p.Reveal, direction: config.Dynamics.SweepDirection, wipe: wipe, lighting: lighting);
        int endFaceVertex = list.VtxBuffer.Size;
        if (wipe.Active)
            PerspectivePlane.DrawPlane(list, camera, handle, face, right, up, new(0, 0.5f), Vector2.One,
                ImGui.ColorConvertFloat4ToU32(new Vector4(Vector3.Lerp(p.Burst!.Ink.Halo, Vector3.One, 0.8f), p.Alpha)),
                p.Wave, pose.Normal, flip: flip, wipe: wipe with { Light = true });
        if (p.Wave.HasImpact)
            PerspectivePlane.DrawPlane(list, camera, handle, face, right, up, new(0, 0.5f), Vector2.One,
                ImGui.ColorConvertFloat4ToU32(new Vector4(config.Glow, p.Alpha)),
                p.Wave, pose.Normal, ring: true, flip: flip, reveal: p.Reveal, direction: config.Dynamics.SweepDirection);
        if (p.Reveal is > 0 and < 1)
            PerspectivePlane.DrawRevealLight(list, handle, firstFaceVertex, endFaceVertex, p.Reveal,
                ImGui.ColorConvertFloat4ToU32(new Vector4(Vector3.Lerp(config.Glow, Vector3.One, 0.55f), 0.48f)), config.Dynamics.SweepDirection);
        // A short second exposure brightens the translucent glyph edges even at full face alpha.
        if (p.Flash > 0.002f)
            PerspectivePlane.DrawPlane(list, camera, handle, face, right, up,
                                       p.Burst == null ? new(0, 0.5f) : Vector2.Zero,
                                       p.Burst == null ? Vector2.One : TextRaster.FaceUvMax,
                                       ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, p.Alpha * p.Flash)), p.Wave, pose.Normal, flip: flip);
        if (config.LyricSweep && p.Burst == null && p.SweepDuration > 0)
        {
            float progress = (float)(p.SweepElapsed(Time) / p.SweepDuration);
            var style = config.Dynamics;
            var tint = new Vector4(style.OwnSweepColor ? style.SweepColor : Vector3.One, 0.42f * style.SweepBrightness);
            PerspectivePlane.DrawSweep(list, handle, firstFaceVertex, endFaceVertex, progress,
                                       ImGui.ColorConvertFloat4ToU32(tint), style);
        }
        if (p.Burst == null && p.Pattern == null)
        {
            var raster = config.Raster;
            if (RasterStyle.IsActiveDecoration(raster.Decoration) && raster.Decoration != DecorationKind.None)
            {
                bool allowLifestyle = config.LifestyleEffects && !Frozen &&
                    (p.Feedback.Source == Lifestyle.Craft && config.CraftEffects ||
                     p.Feedback.Source == Lifestyle.Fish && config.FishingEffects ||
                     p.Feedback.Source == Lifestyle.Gather && config.GatheringEffects);
                var ornamentState = SideOrnament.EvaluateState(p.Feedback, Time, raster, allowLifestyle);
                if ((ornamentState.BodyAlpha > 0.002f || ornamentState.CoreAlpha > 0.002f) &&
                    cache.GetOrnament(raster.Decoration) is { } ornamentTexture)
                {
                    var unitRight = flip ? -pose.Right : pose.Right;
                    SideOrnament.Draw(list, camera, ornamentTexture.Handle, p, face, unitRight, pose.Up,
                                      flip, raster, ornamentState, config.Dynamics.SweepDirection);
                }
            }
        }
    }

    private void Stars(ImDrawListPtr list, in CameraFrame camera, Plane p)
    {
        if (!config.Particles || config.ParticleCount <= 0) return;
        var pose = p.Pose;
        var right = pose.Right * p.HalfWidth;
        var up = pose.Up * p.HalfHeight;
        float alpha = p.Alpha * p.Reveal;
        var style = config.Dynamics;
        var brush = ParticleBrush.Resolve(style, ink, particles);
        float t = p.Age * style.ParticleSpeed;
        int count = Math.Min(config.ParticleCount, VisualStyle.MaxParticles);
        for (int i = 0; i < count; i++)
        {
            float seed = p.Seed + i * 2.39996f;
            var point = Motion.ParticlePosition(style.Drift, pose, right, up, t, seed, out float cycle);
            var clip = camera.Clip(point);
            if (clip.Z <= PerspectivePlane.Near) continue;
            float vis = PerspectivePlane.LensFade(clip.Z);
            var screen = camera.Screen(clip);
            if (vis <= 0.005f || !PerspectivePlane.SafeScreen(camera, screen)) continue;
            float shimmer = 0.82f + 0.18f * MathF.Sin(t * 2 + seed);
            float a = alpha * vis * MathF.Sqrt(Math.Max(0, MathF.Sin(MathF.PI * cycle))) * shimmer;
            int start = list.VtxBuffer.Size;
            brush.Draw(list, screen, ParticleBrush.BaseRadius(clip.Z, camera.HalfSize.Y), a);
            DepthCapture.RecordUniform(list, start, clip.Z);
        }
    }
}
