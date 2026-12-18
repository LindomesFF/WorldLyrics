namespace WorldLyrics.Rendering;

internal sealed partial class WorldScene
{
    internal enum LayoutPass { None, Place, OnPath, FitOnly }
    private bool inGPose, onMount;
    private bool CanCompose => config.SmartComposition && !Frozen && !inGPose &&
        config.EffectiveAnchor != WorldAnchorMode.Stage;

    private float NominalScale(Plane p, Vector2 size) =>
        Math.Min(config.TextHeight * p.ModeScale * (p.Pattern?.Scale ?? 1) / TextRaster.Em,
                 Math.Min(p.WidthLimit / size.X, p.HeightLimit / size.Y));

    // Normalized viewport coordinates, positive Y up. Use the full ink even during
    // a partial reveal; transparent texture padding should not displace another line.
    private static readonly ScreenRect SafeFrame = new(new(-0.93f, -0.88f), new(0.93f, 0.88f));
    internal static ScreenRect ProjectInk(in CameraFrame camera, in PlanePose pose, Vector2 half,
                                          Vector4 inkBounds, float curvature)
    {
        var origin = camera.Clip(pose.Center);
        var dx = camera.ClipDirection(pose.Right * half.X);
        var dy = camera.ClipDirection(pose.Up * half.Y);
        var bend = camera.ClipDirection(pose.Normal * (curvature * half.X * 0.32f));
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        int columns = curvature == 0 ? 1 : 8;
        for (int col = 0; col <= columns; col++)
        {
            float x = float.Lerp(inkBounds.X, inkBounds.Z, (float)col / columns);
            var middle = origin + dx * x + bend * (x * x);
            var bottom = middle + dy * inkBounds.Y;
            var top = middle + dy * inkBounds.W;
            if (!(bottom.Z > PerspectivePlane.Near && top.Z > PerspectivePlane.Near)) return default;
            var a = new Vector2(bottom.X, bottom.Y) / bottom.Z;
            var b = new Vector2(top.X, top.Y) / top.Z;
            min = Vector2.Min(min, Vector2.Min(a, b));
            max = Vector2.Max(max, Vector2.Max(a, b));
        }
        if (!float.IsFinite(min.LengthSquared() + max.LengthSquared())) return default;
        var pad = new Vector2(0.012f, 0.022f);
        return new(min - pad, max + pad);
    }

    internal static ScreenRect ActorBounds(in CameraFrame camera, Vector3 feet, bool mounted)
    {
        var side = Vector3.Cross(camera.Forward, Vector3.UnitY);
        side = side.LengthSquared() > 0.0001f ? Vector3.Normalize(side) : Vector3.UnitX;
        float height = mounted ? 3.25f : 2.15f;
        var pose = new PlanePose(feet + Vector3.UnitY * (height / 2), side, Vector3.UnitY, -camera.Forward);
        return ProjectInk(camera, pose, new(mounted ? 1.05f : 0.55f, height / 2), new(-1, -1, 1, 1), 0);
    }

    private static float Overlap(ScreenRect a, ScreenRect b)
    {
        var intersection = a.Intersect(b);
        return intersection.HasArea ? intersection.Area / Math.Min(a.Area, b.Area) : 0;
    }

    private ScreenRect VisibleInk(Plane p, in CameraFrame camera) =>
        ProjectInk(camera, p.Pose, new(p.HalfWidth, p.HalfHeight), p.InkBounds, config.Dynamics.PlaneCurvature);

    private static bool Fits(ScreenRect r) => r.HasArea && r.Min.X >= SafeFrame.Min.X && r.Max.X <= SafeFrame.Max.X &&
                                             r.Min.Y >= SafeFrame.Min.Y && r.Max.Y <= SafeFrame.Max.Y;

    private ScreenRect FitInk(in CameraFrame camera, PlanePose pose, Vector2 half, Vector4 bounds, float minimum, out float scale)
    {
        float curvature = config.Dynamics.PlaneCurvature;
        scale = 1;
        var full = ProjectInk(camera, pose, half, bounds, curvature);
        if (Fits(full)) return full;
        var fitted = ProjectInk(camera, pose, half * minimum, bounds, curvature);
        if (!Fits(fitted)) return full;

        // Find the largest readable fit. Perspective and curved edges do not scale linearly.
        scale = minimum;
        float high = 1;
        for (int i = 0; i < 6; i++)
        {
            float test = (scale + high) * 0.5f;
            var area = ProjectInk(camera, pose, half * test, bounds, curvature);
            if (!Fits(area)) high = test;
            else { scale = test; fitted = area; }
        }
        return fitted;
    }

    // Resolve only after the asynchronous raster job completes, before the first
    // visible frame. Never reflow existing world anchors on camera movement.
    internal void Compose(Plane p, Vector3 player, in CameraFrame camera)
    {
        var pass = p.Layout;
        p.Layout = LayoutPass.None;
        if (pass == LayoutPass.None || !CanCompose || p.Recipe != null || p.GlyphSize == default) return;
        bool fixedCenter = pass == LayoutPass.FitOnly;
        bool onPath = pass == LayoutPass.OnPath;
        var half = p.GlyphSize * (NominalScale(p, p.GlyphSize) * 0.5f);
        var actor = ActorBounds(camera, player, onMount);
        Span<ScreenRect> occupied = stackalloc ScreenRect[Capacity];
        int count = 0;
        foreach (var other in planes)
        {
            if (ReferenceEquals(other, p) || other.Recipe != null || other.Pattern != null || other.HalfWidth <= 0 ||
                Time >= ExitTime(other) + config.FadeOut) continue;
            var rect = VisibleInk(other, camera);
            if (rect.HasArea) occupied[count++] = rect;
        }

        var best = new PlanePose(p.Center, p.Right, p.Vertical, p.Normal);
        float bestScore = float.PositiveInfinity, bestScale = 1;
        var up = camera.ClipDirection(Vector3.UnitY);
        var cameraFront = camera.Forward with { Y = 0 };
        bool fan = !onPath && config.Placement == SpawnMode.ForwardFan && cameraFront.LengthSquared() > 0.0001f;
        if (fan) cameraFront = Vector3.Normalize(cameraFront);
        float radius = new Vector2(p.Center.X - player.X, p.Center.Z - player.Z).Length();
        ReadOnlySpan<float> lanes = [0, -1, 1, -2, 2];
        ReadOnlySpan<float> rows = [0, 0.18f, 0.36f, 0.54f, 0.72f, -0.18f, -0.36f, -0.54f];
        for (int lane = -1; lane < (fixedCenter ? 0 : lanes.Length); lane++)
        {
            var center = p.Center;
            var right = p.Right;
            var normal = p.Normal;
            if (lane >= 0 && fan)
            {
                float angle = lanes[lane] * Math.Min(0.34f, config.RandomSpreadDeg * MathF.PI / 360f);
                var forward = cameraFront * MathF.Cos(angle) + Vector3.Cross(cameraFront, Vector3.UnitY) * MathF.Sin(angle);
                center = new Vector3(player.X, center.Y, player.Z) + forward * radius;
                normal = -forward;
                right = Vector3.Cross(forward, Vector3.UnitY);
            }
            else if (lane >= 0)
            {
                if (lanes[lane] == 0) continue;
                // Keep the predicted crossing point inside the face, including after fitting.
                float stepX = onPath ? Math.Min(1.5f, half.X * 0.3f) : Math.Clamp(half.X + 1, 1.5f, 3.5f);
                center += right * (lanes[lane] * stepX);
            }
            var clip = camera.Clip(center);
            if (clip.Z <= PerspectivePlane.Near) continue;
            for (int row = -1; row < (fixedCenter || onPath ? 0 : rows.Length); row++)
            {
                var target = center;
                if (row >= 0)
                {
                    // Solve (clip.Y + h * up.Y) / (clip.Z + h * up.Z) for the desired screen row.
                    float denominator = up.Y - rows[row] * up.Z;
                    if (Math.Abs(denominator) < 0.001f) continue;
                    target.Y += (rows[row] * clip.Z - clip.Y) / denominator;
                    if (target.Y - player.Y is < 0.55f or > 8f) continue;
                }
                var pose = new PlanePose(target, right, Vector3.Cross(normal, right), normal);
                float minimum = onPath ? Math.Max(0.25f, Vector3.Distance(center, p.Center) / (half.X * 0.7f)) : 0.25f;
                var rect = FitInk(camera, pose, half, p.InkBounds, minimum, out float scale);
                if (!rect.HasArea) continue;
                var visible = rect.Intersect(SafeFrame);
                if (!visible.HasArea) continue;
                // Keep a complete line ahead of a cropped one even on a crowded screen.
                float crop = Fits(rect) ? 0 : 1000 + 1000 * (1 - visible.Area / rect.Area);
                var mid = (rect.Min + rect.Max) * 0.5f;
                float score = crop + Overlap(rect, actor) * 100 + (1 - scale) * 18 +
                    Vector3.Distance(p.Center, target) * 0.26f + mid.LengthSquared() * 2;
                float crowding = 0;
                for (int i = 0; i < count; ++i) crowding += Overlap(rect, occupied[i]);
                score += Math.Min(1.8f, crowding) * 40;
                if (score < bestScore)
                {
                    best = pose;
                    bestScore = score;
                    bestScale = scale;
                }
            }
        }
        var shift = best.Center - p.Center;
        p.Center = best.Center;
        p.Right = best.Right;
        p.Normal = best.Normal;
        if (p.FollowOffset.HasValue)
        {
            p.FollowOffset += shift;
            p.SpringCenter += shift;
        }
        if (bestScale < 1) p.WidthLimit = Math.Min(p.WidthLimit, half.X * 2 * bestScale);
    }

    // Both render paths call this after all faces have a pose, before submitting vertices.
    internal void ApplyLyricFocus(in CameraFrame camera)
    {
        if (!CanCompose) return;
        var active = currentLyric is { Recipe: null, Texture: not null } current ? VisibleInk(current, camera) : default;
        foreach (var old in planes)
        {
            if (!double.IsFinite(old.FinishedAt) || old.Recipe != null || old.Texture == null) continue;
            float overlap = active.HasArea ? Overlap(active, VisibleInk(old, camera)) : 0;
            float fade = Smooth((float)(Time - old.FinishedAt) / 0.75f);
            float factor = float.Lerp(1, 0.48f - 0.38f * Smooth(overlap * 2), fade);
            old.OpacityFactor *= factor;
            old.Alpha *= factor;
        }
    }
}
