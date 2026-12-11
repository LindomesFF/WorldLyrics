using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

// ContactU is measured along the physical face, before any readable-backface UV flip.
internal readonly record struct MeteorWipe(float ContactU, float Radius, bool Active, bool Light = false)
{
    internal const float Feather = 0.085f;

    internal float Weight(float u)
    {
        float distance = Math.Abs(u - ContactU) - Radius;
        return Light ? 1 - Motion.Ease(Math.Abs(distance) / Feather, MotionCurve.Smooth)
                     : Motion.Ease((distance + Feather) / Feather, MotionCurve.Smooth);
    }
}

internal readonly struct MeteorEffect
{
    internal const float SweepEnd = 0.52f;
    private const float Launch = 0.29f, Stagger = 0.085f, FlightTime = 0.64f;
    internal int StarCount { get; }
    private static readonly float[] Lanes = [0f, -1f, 1f, -0.5f, 0.5f, -0.25f];
    // The low bit selects the flight direction; the next two select the count for this impact and its replay.
    private static int CountFor(int seed) => 3 + ((seed >> 1) & 3);
    internal static float LifetimeFor(int seed) => LaunchTime(CountFor(seed) - 1) + FlightTime;
    private readonly Vector3 contact, direction, up, tangent, leftOffset, rightOffset;
    private readonly float contactU;

    internal MeteorEffect(in PlanePose pose, float halfWidth, Vector3 contact, Vector3 outward, Vector3 up, int seed)
    {
        this.contact = contact;
        this.up = up;
        StarCount = CountFor(seed);
        contactU = Math.Clamp(0.5f + Vector3.Dot(contact - pose.Center, pose.Right) / (2 * halfWidth), 0, 1);
        // Bound the launch offsets to the text on either side of the impact.
        leftOffset = -pose.Right * Math.Min(0.75f, halfWidth * contactU);
        rightOffset = pose.Right * Math.Min(0.75f, halfWidth * (1 - contactU));
        var horizontal = outward - up * Vector3.Dot(outward, up);
        if (horizontal.LengthSquared() < 0.0001f)
            horizontal = pose.Right - up * Vector3.Dot(pose.Right, up);
        if (horizontal.LengthSquared() < 0.0001f)
            horizontal = pose.Up - up * Vector3.Dot(pose.Up, up);
        horizontal = Vector3.Normalize(horizontal);
        tangent = Vector3.Cross(horizontal, up);
        float sign = (seed & 1) == 0 ? 1 : -1;
        direction = Vector3.Normalize(horizontal + tangent * (0.65f * sign));
    }

    internal MeteorWipe Wipe(float age)
    {
        const float hold = 0.10f;
        float t = Motion.Ease((age - hold) / (SweepEnd - hold), MotionCurve.Smooth);
        float radius = t * (Math.Max(contactU, 1 - contactU) + MeteorWipe.Feather);
        return new(contactU, radius, true);
    }

    internal Vector3 Position(float age, int star)
    {
        float t = Math.Max(0, age - LaunchTime(star));
        float lane = Lanes[star];
        var spread = (lane < 0 ? leftOffset : rightOffset) * Math.Abs(lane) + tangent * (lane * 0.60f * t);
        return contact + spread + direction * (3.3f * t) - up * (0.65f * t + 3.2f * t * t);
    }

    private static float LaunchTime(int star) => Launch + star * Stagger;

    internal void Draw(ImDrawListPtr list, in CameraFrame camera, float age, float opacity, in ParticleBrush brush)
    {
        if (!(age >= 0 && age < LaunchTime(StarCount - 1) + FlightTime) || opacity <= 0) return;
        for (int star = 0; star < StarCount; star++)
        {
            float launch = LaunchTime(star);
            float flight = age - launch;
            if ((star != 0 && flight <= 0) || flight >= FlightTime) continue;
            float scale = star == 0 ? 1f : (star & 1) == 1 ? 0.78f : 0.68f;
            float fadeIn = star == 0 ? 1 : Motion.Ease(flight / 0.045f, MotionCurve.Smooth);
            float alpha = opacity * fadeIn * (1 - Motion.Ease((flight - 0.45f) / (FlightTime - 0.45f), MotionCurve.Smooth));
            if (flight > 0)
            {
                const int segments = 8;
                float tailAge = Math.Max(launch, age - 0.145f * scale);
                var last = camera.Clip(Position(tailAge, star));
                for (int i = 1; i <= segments; i++)
                {
                    float fraction = (float)i / segments;
                    var next = camera.Clip(Position(float.Lerp(tailAge, age, fraction), star));
                    TrailSegment(list, camera, last, next, fraction, scale * brush.Scale, alpha, brush.Halo, brush.Color);
                    last = next;
                }
            }
            float spark = star == 0 ? Math.Clamp(1 - age / 0.14f, 0, 1) : 0;
            DrawHead(list, camera, Position(age, star), scale + 0.45f * spark, alpha, brush);
        }
    }

    private static void DrawHead(ImDrawListPtr list, in CameraFrame camera, Vector3 point, float scale, float alpha,
                                 in ParticleBrush brush)
    {
        var clip = camera.Clip(point);
        alpha *= PerspectivePlane.LensFade(clip.Z);
        if (alpha < 0.004f || !PerspectivePlane.ClipNear(clip)) return;
        var at = camera.Screen(clip);
        float r = scale * ParticleBrush.BaseRadius(clip.Z, camera.HalfSize.Y);
        var extent = new Vector2(3.2f * r * brush.Scale + 2);
        if (!PerspectivePlane.SafeScreen(camera, at - extent) || !PerspectivePlane.SafeScreen(camera, at + extent)) return;
        int start = list.VtxBuffer.Size;
        brush.Draw(list, at, r, alpha);
        DepthCapture.RecordUniform(list, start, clip.Z);
    }

    private static void TrailSegment(ImDrawListPtr list, in CameraFrame camera, Vector3 a, Vector3 b, float fraction,
                                     float scale, float alpha, Vector3 glow, Vector3 core)
    {
        if (Math.Max(a.Z, b.Z) <= PerspectivePlane.Near) return;
        if (a.Z < PerspectivePlane.Near) a = Vector3.Lerp(a, b, (PerspectivePlane.Near - a.Z) / (b.Z - a.Z));
        if (b.Z < PerspectivePlane.Near) b = Vector3.Lerp(b, a, (PerspectivePlane.Near - b.Z) / (a.Z - b.Z));
        float depth = (a.Z + b.Z) * 0.5f;
        float weight = alpha * fraction * PerspectivePlane.LensFade(depth);
        if (weight < 0.004f) return;
        float width = ParticleBrush.BaseRadius(depth, camera.HalfSize.Y) * fraction * scale;
        var from = camera.Screen(a);
        var to = camera.Screen(b);
        var pad = new Vector2(2 * width + 2);
        if (!PerspectivePlane.SafeScreen(camera, Vector2.Min(from, to) - pad) ||
            !PerspectivePlane.SafeScreen(camera, Vector2.Max(from, to) + pad)) return;
        int start = list.VtxBuffer.Size;
        list.AddLine(from, to, Tint(glow, 0.22f * weight), Math.Max(1, 3.2f * width));
        list.AddLine(from, to, Tint(core, 0.9f * weight), Math.Max(0.8f, width));
        DepthCapture.RecordSegment(list, start, from, a.Z, to, b.Z);
    }

    private static uint Tint(Vector3 rgb, float alpha) => ImGui.ColorConvertFloat4ToU32(new Vector4(rgb, alpha));
}
