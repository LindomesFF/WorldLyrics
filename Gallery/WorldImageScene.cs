using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using WorldLyrics.Rendering;
using static WorldLyrics.Rendering.WorldAnchors;

namespace WorldLyrics.Gallery;

internal sealed class WorldImageScene(ImageTextureCache cache, GalleryOptions config)
{
    internal const int Capacity = 12;

    internal sealed class Plane(ImageItem item, Vector3 center, Vector3 normal, Vector3 right, double born, float seed)
    {
        public ImageItem Item { get; } = item;
        public Vector3 Center { get; set; } = center;
        public Vector3 Normal { get; } = normal;
        public Vector3 Right { get; } = right;
        public Vector3 Vertical { get; } = Vector3.UnitY;
        public double Born { get; } = born;
        public float Seed { get; } = seed;
        public double Exit { get; set; } = double.PositiveInfinity;
        public bool LivePlacement { get; set; }
        public float ModeScale { get; set; } = 1f;
        public Vector3? FollowOffset { get; set; }
        public Vector3 SpringCenter;
        public Vector3 SpringVelocity;

        public ImageTextureCache.Key TextureKey;
        public IDalamudTextureWrap? Texture;
        public bool FramePin;
        public Vector3 PoseCenter, PoseRight, PoseUp, PoseNormal;
        public float HalfWidth, HalfHeight, Alpha, Reveal;
    }

    private readonly List<Plane> planes = new(Capacity);
    private Vector3? lastFeet;
    private Vector3 smoothedVelocity, instantVelocity, fromFeet, trailHeading;
    private int trailSide = 1;
    private int roadsideSlot;
    private int ringSlot;
    private double lastDrawTime, realTime;
    public bool Frozen { get; private set; }

    public double Time { get; private set; }
    public IReadOnlyList<Plane> Planes => planes;
    private readonly WorldAnchors anchors = new();
    public Vector3? StagePosition => anchors.StagePosition;
    public bool CanLockStage => anchors.CanLockStage;
    public void UpdateStageContext(uint id, Vector3? feet) => anchors.UpdateStageContext(id, feet);
    public void LockStage() => anchors.LockStage();
    public void ClearStage() => anchors.ClearStage();

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Signed() => 2f * Random.Shared.NextSingle() - 1f;

    public void BeginFrame(bool freeze = false) =>
        BeginFrame(freeze, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    internal double PredictTime(bool freeze)
    {
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (realTime == 0) return now;
        return freeze ? Time : Time + Math.Max(0, now - realTime);
    }

    internal void BeginFrame(bool freeze, double now)
    {
        if (realTime == 0) Time = now;
        else if (!freeze) Time += Math.Max(0, now - realTime);
        realTime = now;
        Frozen = freeze;
    }

    public void TrackMovement(Vector3 player, CameraFrame? camera = null)
    {
        float dt = lastDrawTime > 0 ? (float)Math.Clamp(realTime - lastDrawTime, 0.0005, 0.25) : 1f / 60f;
        fromFeet = lastFeet ?? player;
        if (realTime - lastDrawTime > 0.25 || Vector3.DistanceSquared(player, fromFeet) > 900f * dt * dt)
            fromFeet = player;
        lastFeet = player;
        lastDrawTime = realTime;
        if (!Frozen && camera is { } view) UpdateWorldAnchors(player, view, dt);
        instantVelocity = (player - fromFeet) / dt;
        smoothedVelocity = Vector3.Lerp(smoothedVelocity, instantVelocity, 1f - MathF.Exp(-16f * dt));
        var heading = new Vector3(instantVelocity.X, 0f, instantVelocity.Z);
        if (heading.LengthSquared() > 0.0004f)
            trailHeading = Vector3.Normalize(heading);
    }

    public void Clear()
    {
        planes.Clear();
        lastFeet = null;
        smoothedVelocity = trailHeading = Vector3.Zero;
        trailSide = 1;
        roadsideSlot = 0;
        ringSlot = 0;
        lastDrawTime = 0;
    }

    private double ExitTime(Plane p) => Math.Min(p.Exit, p.Born + config.FadeIn + config.Hold);

    private float Spacing(Vector3 center)
    {
        float distance = float.PositiveInfinity;
        foreach (var p in planes)
            if (Time <= ExitTime(p))
                distance = MathF.Min(distance, Vector3.DistanceSquared(p.Center, center));
        return distance;
    }

    private (Vector3 Center, Vector3 Front) RandomPlacement(Vector3 player, Vector3 heading, bool around)
    {
        float baseAngle = MathF.Atan2(heading.X, heading.Z);
        float spread = Math.Clamp(config.RandomSpreadDeg, 5f, 180f) * MathF.PI / 180f;
        float best = -1f;
        var result = (player, heading);
        for (int i = 0; i < 8; ++i)
        {
            float angle = around ? Random.Shared.NextSingle() * MathF.Tau : baseAngle + Signed() * spread;
            var front = new Vector3(MathF.Sin(angle), 0f, MathF.Cos(angle));
            float dist = MathF.Max(around ? 2.2f : 2.5f, config.Distance + Signed() * config.RandomDistanceRange);
            float elev = MathF.Max(0.55f, config.Elevation + Signed() * config.RandomElevationRange);
            var center = player + front * dist + Vector3.UnitY * elev;
            float spacing = Spacing(center);
            if (spacing > best) { best = spacing; result = (center, front); }
            if (spacing >= 36f) break;
        }
        return result;
    }

    private enum RoadsideZone { Ahead, Beside, Behind }

    private Vector3? RoadsideCenter(Vector3 player, Vector3 heading, Vector3 side, float speed, CameraFrame camera)
    {
        const float spacing = 5.5f, eyeClearance = 4.6f;
        float lateralOffset = 3.2f + Math.Max(0f, config.ImageHeight - 1.2f) * 0.6f + 1.2f * Random.Shared.NextSingle();
        var lane = player + side * lateralOffset + Vector3.UnitY * config.Elevation;
        ReadOnlySpan<RoadsideZone> zones = (RoadsideZone)roadsideSlot switch
        {
            RoadsideZone.Ahead => [RoadsideZone.Ahead, RoadsideZone.Beside, RoadsideZone.Behind],
            RoadsideZone.Beside => [RoadsideZone.Beside, RoadsideZone.Ahead, RoadsideZone.Behind],
            _ => [RoadsideZone.Behind, RoadsideZone.Beside, RoadsideZone.Ahead],
        };
        roadsideSlot = (roadsideSlot + 1) % 3;

        foreach (var zone in zones)
        {
            if (zone == RoadsideZone.Ahead)
            {
                float ahead = Math.Clamp(config.Distance * 0.55f, 3.5f, 9.5f) + Math.Clamp(speed * 0.35f, 0f, 4.5f);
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
            var candidate = lane + heading * along;
            var clip = camera.Clip(candidate);
            return clip.Z >= PerspectivePlane.Near + PerspectivePlane.FadeRange + 1.5f &&
                   MathF.Abs(clip.X) <= clip.Z * 0.88f && MathF.Abs(clip.Y) <= clip.Z * 0.88f &&
                   Vector3.DistanceSquared(candidate, camera.Eye) >= eyeClearance * eyeClearance &&
                   Spacing(candidate) >= spacing * spacing
                ? candidate
                : null;
        }
    }

    private void UpdateWorldAnchors(Vector3 feet, in CameraFrame camera, float dt)
    {
        const float damping = 7f;
        foreach (var p in planes)
        {
            if (!p.LivePlacement) continue;
            if (config.EffectiveAnchor != WorldAnchorMode.Elastic)
            {
                p.FollowOffset = null;
                p.SpringVelocity = Vector3.Zero;
                continue;
            }
            if (p.FollowOffset == null)
            {
                p.FollowOffset = p.Center - fromFeet;
                p.SpringCenter = p.Center;
            }
            var target = feet + p.FollowOffset.Value;
            Spring(ref p.SpringCenter, ref p.SpringVelocity, target, damping, dt);
            p.Center = WithLensClearance(p.SpringCenter, camera);
        }
    }

    public bool Spawn(ImageItem item, Vector3 player, float yaw, in CameraFrame camera)
    {
        if (!float.IsFinite(player.LengthSquared()) || !float.IsFinite(yaw)) return false;
        var feet = player;
        if (config.EffectiveAnchor == WorldAnchorMode.Stage && StagePosition is { } stage) player = stage;

        var playerFront = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
        var horizontal = new Vector3(camera.Forward.X, 0f, camera.Forward.Z);
        var cameraFront = horizontal.LengthSquared() > 0.0001f ? Vector3.Normalize(horizontal) : playerFront;
        var front = config.Placement == GallerySpawnMode.PlayerFront ? playerFront : cameraFront;
        var center = player + front * config.Distance + Vector3.UnitY * config.Elevation;
        int slot = ringSlot;

        if (config.LeavesTrail)
        {
            var heading = trailHeading == Vector3.Zero ? cameraFront : trailHeading;
            var side = Vector3.Cross(heading, Vector3.UnitY) * trailSide;
            float speed = new Vector2(smoothedVelocity.X, smoothedVelocity.Z).Length();
            if (RoadsideCenter(player, heading, side, speed, camera) is not { } roadside) return false;
            center = roadside;
            var (sin, cos) = MathF.SinCos((24f + 8f * Random.Shared.NextSingle()) * MathF.PI / 180f);
            front = Vector3.Normalize(side * cos + heading * sin);
            trailSide = -trailSide;
        }
        else if (config.Placement is GallerySpawnMode.ForwardFan or GallerySpawnMode.Around360)
        {
            bool around = config.Placement == GallerySpawnMode.Around360;
            (center, front) = RandomPlacement(player, cameraFront, around);
            var fromCamera = new Vector3(center.X - camera.Eye.X, 0f, center.Z - camera.Eye.Z);
            if (around && fromCamera.LengthSquared() > 0.01f) front = Vector3.Normalize(fromCamera);
        }
        else if (config.Placement == GallerySpawnMode.OverheadRing)
        {
            float angle = (slot % 8) * (MathF.Tau / 8f);
            ringSlot = (slot + 1) % 24;
            float radius = 1.6f + (config.Distance - 2.5f) * 0.05f;
            float low = Math.Max(0.95f, config.Elevation * 0.55f);
            float high = config.Elevation * 0.85f + 2.2f;
            float height = float.Lerp(low, high, slot % 3 * 0.5f);
            center = player + new Vector3(MathF.Sin(angle) * radius, height, MathF.Cos(angle) * radius);
        }

        var spawnOffset = center - feet;
        if (config.Placement == GallerySpawnMode.OverheadRing || config.EffectiveAnchor == WorldAnchorMode.Elastic)
            center = WithLensClearance(center, camera);
        if (!float.IsFinite(center.LengthSquared())) return false;

        var right = Vector3.Cross(front, Vector3.UnitY);
        right = right.LengthSquared() > 0.000001f ? Vector3.Normalize(right) : Vector3.Cross(playerFront, Vector3.UnitY);
        if (config.Placement == GallerySpawnMode.OverheadRing)
        {
            float sign = (slot & 1) == 0 ? 1f : -1f;
            float pitch = sign * (5f + slot % 4) * MathF.PI / 180f;
            float roll = sign * (7f + slot % 6) * MathF.PI / 180f;
            front = Vector3.Normalize(Vector3.Transform(front, Quaternion.CreateFromAxisAngle(right, pitch)));
            right = Vector3.Normalize(Vector3.Transform(right, Quaternion.CreateFromAxisAngle(-front, roll)));
        }

        foreach (var other in planes)
            if (Vector3.DistanceSquared(other.Center, center) < 1f)
                other.Exit = Math.Min(other.Exit, Time);

        int limit = Math.Clamp(config.MaxPlanes, 1, Capacity);
        while (planes.Count >= limit) planes.RemoveAt(0);

        var plane = new Plane(item, center, -front, right, Time, Random.Shared.NextSingle() * 1000f)
        {
            LivePlacement = !config.LeavesTrail,
            ModeScale = config.Placement == GallerySpawnMode.OverheadRing ? 0.65f : 1f,
        };
        if (plane.LivePlacement && config.EffectiveAnchor == WorldAnchorMode.Elastic)
        {
            plane.SpringCenter = feet + spawnOffset;
            plane.FollowOffset = spawnOffset;
        }
        planes.Add(plane);
        return true;
    }

    internal static float OpacityFactor(float global, bool distanceFade, float squaredDistance)
    {
        float ceiling = Math.Clamp(global, 0.15f, 1f);
        if (!distanceFade || squaredDistance <= 25f * 25f) return ceiling;
        float far = Smooth((MathF.Sqrt(squaredDistance) - 25f) / (75f - 25f));
        return ceiling * (1f - 0.65f * far);
    }

    internal static (float HalfWidth, float HalfHeight) ComputeHalfExtents(float aspectRatio, float baseHeight, float modeScale)
    {
        float safeAspect = float.IsFinite(aspectRatio) && aspectRatio > 0f ? Math.Clamp(aspectRatio, 0.05f, 6f) : 1f;
        float height = Math.Max(0.1f, baseHeight * modeScale);
        float width = height * safeAspect;
        float maxWidth = height * 2.6f;
        if (width > maxWidth)
        {
            float shrink = maxWidth / width;
            width *= shrink;
            height *= shrink;
        }
        return (width * 0.5f, height * 0.5f);
    }

    public void Submit(CameraFrame camera, WorldDrawList drawList, bool skipWindowMask = false)
    {
        if (!Frozen)
        {
            int limit = Math.Clamp(config.MaxPlanes, 1, Capacity);
            while (planes.Count > limit) planes.RemoveAt(0);
        }

        var style = config.ImageStyle;
        drawList.AfterFrame(ReleaseFramePins);
        for (int i = 0; i < planes.Count;)
        {
            var p = planes[i];
            double exit = ExitTime(p);
            if (!Frozen && Time >= exit + config.FadeOut)
            {
                planes.RemoveAt(i);
                continue;
            }

            p.TextureKey = ImageTextureCache.Key.For(p.Item, style);
            p.Texture = cache.Get(p.TextureKey, out float aspectRatio, out bool failed);
            if (failed)
            {
                planes.RemoveAt(i);
                continue;
            }
            if (p.Texture != null)
            {
                cache.Pin(p.TextureKey);
                p.FramePin = true;
                UpdatePoseAndMotion(p, aspectRatio, exit);

                float depth = Vector3.DistanceSquared(camera.Eye, p.PoseCenter);
                p.Alpha *= OpacityFactor(config.Opacity, config.DistanceFade, depth);

                drawList.AddPlane(camera.Clip(p.PoseCenter).Z, camera, () => PrepareImage(camera, p),
                    !skipWindowMask && config.OccludeByGameWindows, config.DepthOcclusion);
            }
            ++i;
        }
    }

    private void ReleaseFramePins()
    {
        foreach (var p in planes)
        {
            if (p.FramePin) cache.Unpin(p.TextureKey);
            p.FramePin = false;
            p.Texture = null;
        }
    }

    private void UpdatePoseAndMotion(Plane p, float aspectRatio, double exit)
    {
        float age = (float)(Time - p.Born);
        float entry = Frozen ? 1f : Smooth(age / Math.Max(0.05f, config.FadeIn));
        float leave = Frozen ? 0f : Smooth((float)(Time - exit) / Math.Max(0.05f, config.FadeOut));

        float scale = 1f;
        float rise = 0f;
        p.Reveal = 1f;
        p.Alpha = entry * (1f - leave);

        switch (config.EntryEffect)
        {
            case GalleryEntryEffect.FloatUp:
                rise = -0.32f * (1f - entry) + 0.14f * leave;
                break;
            case GalleryEntryEffect.ScaleFade:
                scale = 0.88f + 0.12f * entry;
                break;
            case GalleryEntryEffect.SweepReveal:
                p.Reveal = entry;
                p.Alpha = 1f - leave;
                break;
        }

        var rotation = Quaternion.Identity;
        var center = p.Center + p.Vertical * rise;
        if (config.Hover)
        {
            float hz = Math.Clamp(config.BreathSpeed, 0f, 4f) * (1.1f / MathF.Tau);
            float amp = Math.Clamp(config.BreathAmplitude, 0f, 4f) * 0.045f;
            float phase = p.Seed + age * (MathF.Tau * hz);
            float weight = amp / 0.045f;
            rotation *= Quaternion.CreateFromAxisAngle(p.Right, weight * 0.014f * MathF.Sin(phase))
                      * Quaternion.CreateFromAxisAngle(p.Normal, weight * 0.008f * MathF.Cos(phase * 0.8f));
            center += p.Vertical * (amp * MathF.Sin(phase));
        }

        p.PoseCenter = center;
        p.PoseRight = Vector3.Transform(p.Right, rotation);
        p.PoseUp = Vector3.Transform(Vector3.Cross(p.Normal, p.Right), rotation);
        p.PoseNormal = Vector3.Transform(p.Normal, rotation);

        var (hw, hh) = ComputeHalfExtents(aspectRatio, config.ImageHeight, p.ModeScale);
        p.HalfWidth = hw * scale;
        p.HalfHeight = hh * scale;
    }

    private ImagePlane? PrepareImage(in CameraFrame camera, Plane p)
    {
        if (p.Alpha <= 0.002f || p.Texture == null) return null;
        bool flip = config.ReadableBackface && PerspectivePlane.IsBackFacing(camera.Eye, p.PoseCenter, p.PoseNormal);
        var right = (flip ? -p.PoseRight : p.PoseRight) * p.HalfWidth;
        var up = p.PoseUp * p.HalfHeight;
        uint tint = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, p.Alpha));
        return new(p.Texture.Handle, p.PoseCenter, right, up, tint,
            new RippleField { Size = new(p.HalfWidth * 2, p.HalfHeight * 2), Curvature = config.PlaneCurvature },
            p.PoseNormal, p.Reveal);
    }
}
