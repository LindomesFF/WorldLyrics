using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;

namespace WorldLyrics.Rendering;

internal readonly record struct PlanePose(Vector3 Center, Vector3 Right, Vector3 Up, Vector3 Normal)
{
    // Tight body-capsule intersection against the actual 3D subtitle plane.
    public bool Hit(Vector3 fromFeet, Vector3 toFeet, float halfWidth, float halfHeight, out Vector3 impact)
    {
        impact = default;
        return Vector3.DistanceSquared(toFeet, fromFeet) >= 0.000004f &&
               IntersectBody(fromFeet, toFeet, halfWidth, halfHeight, out impact);
    }

    internal bool IntersectBody(Vector3 fromFeet, Vector3 toFeet, float halfWidth, float halfHeight, out Vector3 impact)
    {
        impact = default;

        float bodyMinY = MathF.Min(fromFeet.Y, toFeet.Y) + 0.18f;
        float bodyMaxY = MathF.Max(fromFeet.Y, toFeet.Y) + 1.88f;
        float planeMinY = Center.Y - halfHeight - 0.15f;
        float planeMaxY = Center.Y + halfHeight + 0.15f;
        if (bodyMaxY < planeMinY || bodyMinY > planeMaxY) return false;

        float hitY = Math.Clamp((bodyMinY + bodyMaxY) * 0.5f, Center.Y - halfHeight, Center.Y + halfHeight);
        var from = new Vector3(fromFeet.X, hitY, fromFeet.Z);
        var to = new Vector3(toFeet.X, hitY, toFeet.Z);

        var start = from - Center;
        var sweep = to - from;
        float enter = 0, leave = 1;
        if (!Slab(Vector3.Dot(start, Right), Vector3.Dot(sweep, Right), halfWidth + 0.44f, ref enter, ref leave) ||
            !Slab(Vector3.Dot(start, Up), Vector3.Dot(sweep, Up), halfHeight + 0.55f, ref enter, ref leave) ||
            !Slab(Vector3.Dot(start, Normal), Vector3.Dot(sweep, Normal), 0.32f, ref enter, ref leave)) return false;

        var hit = start + enter * sweep;
        impact = Center + Right * Math.Clamp(Vector3.Dot(hit, Right), -halfWidth, halfWidth)
                        + Up * Math.Clamp(Vector3.Dot(hit, Up), -halfHeight, halfHeight);
        return true;
    }

    // Test narrow tangent panels against the same curved surface used by the glyph mesh.
    internal bool SurfaceHit(Vector3 from, Vector3 to, float halfWidth, float halfHeight, float curvature, out Vector3 impact)
    {
        if (curvature == 0) return IntersectBody(from, to, halfWidth, halfHeight, out impact);
        const int count = 12;
        float nearest = float.PositiveInfinity;
        impact = default;
        var surface = new RippleField { Size = new(2*halfWidth, 2*halfHeight), Curvature = curvature };
        for (int i = 0; i < count; i++)
        {
            float left = (float)i/count, right = (float)(i+1)/count;
            var a = Center + Right * ((2*left-1)*halfWidth) + Normal * surface.Bend(left);
            var b = Center + Right * ((2*right-1)*halfWidth) + Normal * surface.Bend(right);
            float length = Vector3.Distance(a,b);
            if (length <= 0.00001f) continue;
            var tangent = (b-a)/length;
            var panel = new PlanePose((a+b)*0.5f, tangent, Up, Vector3.Cross(tangent,Up));
            if (!panel.IntersectBody(from, to, length*0.5f, halfHeight, out var hit)) continue;
            float distance = Vector3.DistanceSquared(from, hit);
            if (distance < nearest) { nearest = distance; impact = hit; }
        }
        return float.IsFinite(nearest);
    }

    private static bool Slab(float start, float delta, float extent, ref float enter, ref float leave)
    {
        if (MathF.Abs(delta) < 0.00001f) return MathF.Abs(start) <= extent;
        float a = (-extent - start) / delta, b = (extent - start) / delta;
        enter = MathF.Max(enter, MathF.Min(a, b));
        leave = MathF.Min(leave, MathF.Max(a, b));
        return enter <= leave;
    }
}

internal sealed class ShatterEffect
{
    public const float BodyLifetime = 0.42f, Lifetime = 1.45f;
    private readonly record struct Mote(Vector3 Start, Vector3 Velocity, float Radius, float Phase, float Life);
    internal const int FullCount = 52, HqCount = 40;
    private readonly Mote[] motes = new Mote[FullCount];
    internal int MoteCount { get; private set; }
    private readonly CrystalMesh crystal = new();
    internal bool IsCrystal { get; private set; }
    internal bool IsMeteor { get; private set; }
    internal MeteorEffect Meteor { get; private set; }
    private PlanePose initial;
    private Vector3 push, gravityUp;
    private float startAlpha;
    public IDalamudTextureWrap? Texture;
    public Ink Ink = null!; // Start assigns the style before this pooled effect becomes active.
    public double Born;
    public float HalfWidth, HalfHeight;

    private static float Smooth(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

    public void Start(in PlanePose pose, float halfWidth, float halfHeight, Vector3 contact,
                      Vector3 playerVelocity, float strength, float alpha, double now, IDalamudTextureWrap texture, Ink ink, int seed, Vector3 vertical,
                      DynamicStyle? style = null, bool mirrorUv = false, float rowSplit = 0, Vector3? outward = null,
                      int moteCount = FullCount, float spread = 1)
    {
        gravityUp = vertical;
        Born = now;
        HalfWidth = halfWidth;
        HalfHeight = halfHeight;
        Texture = texture;
        Ink = ink;
        initial = pose;
        startAlpha = alpha;
        IsCrystal = style?.Interaction == InteractionMode.Crystal;
        IsMeteor = style?.Interaction == InteractionMode.Meteor;
        MoteCount = IsMeteor || IsCrystal ? 0 : Math.Clamp(moteCount, 0, FullCount);
        if (IsMeteor)
        {
            Meteor = new(pose, halfWidth, contact, outward ?? -pose.Normal, vertical, seed);
            return;
        }
        var random = new Random(seed);
        float Rand() => random.NextSingle();
        if (IsCrystal)
        {
            crystal.Start(pose, halfWidth, halfHeight, contact, playerVelocity, strength, random, vertical,
                         style!.PlaneCurvature, mirrorUv, rowSplit);
            return;
        }
        var horizontal = playerVelocity - gravityUp * Vector3.Dot(playerVelocity, gravityUp);
        float speed = horizontal.Length();
        var forward = speed > 0.01f ? horizontal / speed : Vector3.Zero;
        push = forward * (Math.Clamp(speed * 0.065f, 0, 0.65f) * strength) + gravityUp * 0.12f;
        float impactX = Math.Clamp(Vector3.Dot(contact - pose.Center, pose.Right), -halfWidth, halfWidth);
        float impactY = Math.Clamp(Vector3.Dot(contact - pose.Center, pose.Up), -halfHeight, halfHeight);

        for (int i = 0; i < MoteCount; ++i)
        {
            // Stratify across the whole line, then pull samples towards the impact point.
            float target = ((i + Rand()) / MoteCount * 2f - 1f) * halfWidth;
            float fraction = MathF.Sqrt(Rand());
            if ((i & 3) != 0) fraction = Rand() * Rand();
            float x = impactX + (target - impactX) * fraction * spread;
            float y = float.Lerp(impactY, (2f * Rand() - 1f) * halfHeight, (0.35f + 0.65f * Rand()) * spread);
            float side = target >= impactX ? 1 : -1;
            var velocity = forward * Math.Min(speed, 12f) * (0.17f + 0.25f * Rand())
                         + pose.Right * side * (0.45f + 1.45f * Rand())
                         + gravityUp * (0.38f + 1.18f * Rand());
            motes[i] = new(pose.Center + pose.Right * x + pose.Up * y, velocity * strength,
                           0.65f + 0.8f * Rand(), MathF.Tau * Rand(), 1.25f + 0.20f * Rand());
        }
    }

    public PlanePose Body(float age, out float expansion, out float alpha, out float flash)
    {
        if (IsMeteor)
        {
            expansion = 1;
            alpha = age < MeteorEffect.SweepEnd ? startAlpha : 0;
            flash = 0;
            return initial;
        }
        if (IsCrystal)
        {
            expansion = 1;
            alpha = flash = 0;
            return initial with { Center = initial.Center - gravityUp * (2.8f * age * age) };
        }
        float t = Math.Clamp(age / BodyLifetime, 0, 1);
        float eased = 1f - (1f - t) * (1f - t);
        expansion = 1f + 0.12f * eased;
        alpha = startAlpha * (1f - Smooth(t));
        flash = 0.23f * (1f - Smooth(age / 0.14f));
        return initial with { Center = initial.Center + push * eased };
    }

    internal Vector3 DustPosition(int index, float age) => DustPosition(motes[index], age, Travel(age));
    private static float Travel(float age) => (1f - MathF.Exp(-2.15f * age)) / 2.15f;
    private Vector3 DustPosition(in Mote mote, float age, float travel) =>
        mote.Start + mote.Velocity * travel + gravityUp * (0.12f * age);

    internal void DrawCrystal(ImDrawListPtr list, in CameraFrame camera, float age, float opacity, in ParticleBrush brush) =>
        crystal.Draw(list, camera, Texture!.Handle, age, opacity * startAlpha, brush);

    internal void DrawMeteor(ImDrawListPtr list, in CameraFrame camera, float age, float opacity, in ParticleBrush brush) =>
        Meteor.Draw(list, camera, age, opacity * startAlpha, brush);

    public void DrawDust(ImDrawListPtr list, in CameraFrame camera, float age, float opacity, in ParticleBrush brush)
    {
        // Integrated exponential drag makes repeated clip passes and frozen frames identical.
        float travel = Travel(age);
        foreach (ref readonly var mote in motes.AsSpan(0, MoteCount))
        {
            if (age >= mote.Life) continue;
            var pos = DustPosition(mote, age, travel);
            var clip = camera.Clip(pos);
            if (clip.Z <= PerspectivePlane.Near) continue;
            float fade = 1f - Smooth((age / mote.Life - 0.12f) / 0.88f);
            float glint = 0.82f + 0.18f * MathF.Sin(age * 7.5f + mote.Phase);
            float alpha = opacity * startAlpha * fade * glint * PerspectivePlane.LensFade(clip.Z);
            if (alpha <= 0.005f) continue;
            var screen = camera.Screen(clip);
            if (!PerspectivePlane.SafeScreen(camera, screen)) continue;
            float radius = ParticleBrush.BaseRadius(clip.Z, camera.HalfSize.Y) * mote.Radius;
            int start = list.VtxBuffer.Size;
            brush.Draw(list, screen, radius, alpha);
            DepthCapture.RecordUniform(list, start, clip.Z);
        }
    }
}
