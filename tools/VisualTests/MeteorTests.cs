using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class MeteorTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(ImDrawListPtr list)
    {
        var cfg = new Configuration { Dynamics = new() { Interaction = InteractionMode.Meteor } };
        var imported = new Configuration();
        Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(StyleShare.Export(cfg)), imported, out _) &&
              imported.Dynamics.Interaction == InteractionMode.Meteor, "WL2 meteor round trip");
        var brush = ParticleBrush.Resolve(cfg.Dynamics with { Shape = ParticleShape.Paw }, new Ink(cfg), null);
        CheckBrushAndCount(list, cfg);
        foreach (int side in new[] { -1, 1 })
        {
            var outward = Vector3.Normalize(new Vector3(side, 0, -0.45f));
            var normal = -outward;
            var pose = new PlanePose(new(side * 3, 1, -8), Vector3.Cross(outward, Vector3.UnitY), Vector3.UnitY, normal);
            var hit = pose.Center - pose.Right;
            const int seed = 38;
            var meteor = new MeteorEffect(pose, 2, hit, outward, pose.Up, seed);
            var mask = meteor.Wipe(0.31f);
            Check(meteor.Wipe(0.10f).Weight(0.25f) == 1 && mask.Weight(0.25f) == 0 && mask.Weight(1) == 1 &&
                  meteor.Wipe(0.42f).Weight(1) > 0.9f &&
                  meteor.Wipe(MeteorEffect.SweepEnd).Weight(1) < 1e-5f, "wipe from contact to the remote edge");
            Check((mask with { Light = true }).Weight(mask.ContactU + mask.Radius) > 0.99f, "luminous wipe edge");
            Check(meteor.Position(0, 0) == hit, "lead star starts at the contact");
            for (int star = 0; star < meteor.StarCount; star++)
            {
                var origin = meteor.Position(0, star);
                float launch = 0.29f + star * 0.085f;
                Check(meteor.Position(launch - 0.01f, star) == origin &&
                      meteor.Position(launch + 0.01f, star).Y < origin.Y, "staggered launch " + star);
                var delta = meteor.Position(launch + 0.61f, star) - origin;
                Check(side * delta.X > 0.5f && delta.Y < -0.8f, "each meteor falls outside the roadside");
            }
            var camera = Release022.Camera(Vector3.Zero);
            int VerticesAt(float age)
            {
                int first = list.VtxBuffer.Size;
                meteor.Draw(list, camera, age, 1, brush);
                return list.VtxBuffer.Size - first;
            }
            int one = VerticesAt(0.36f), two = VerticesAt(0.45f), three = VerticesAt(0.55f);
            Check(one > 0 && one < two && two < three, "three visible flights enter in sequence");
            var start = list.VtxBuffer.Size;
            meteor.Draw(list, camera, 0.60f, 1, brush);
            int count = list.VtxBuffer.Size - start;
            Check(count > 0, "visible meteor and trail");
            for (int i = 0; i < count; i++)
                Check(PerspectivePlane.SafeScreen(camera, list.VtxBuffer[start + i].Pos), "safe meteor geometry");
            long before = GC.GetAllocatedBytesForCurrentThread();
            meteor.Draw(list, camera, 0.60f, 1, brush);
            Check(before == GC.GetAllocatedBytesForCurrentThread(), "allocation-free flight drawing");
            Check(list.VtxBuffer.Size == start + 2 * count, "repeatable meteor vertex count");
            for (int i = 0; i < count; i++)
            {
                var a = list.VtxBuffer[start + i];
                var b = list.VtxBuffer[start + count + i];
                Check(a.Pos == b.Pos && a.Col == b.Col, "repeatable frozen flight");
            }
            int end = list.VtxBuffer.Size;
            meteor.Draw(list, camera, MeteorEffect.LifetimeFor(seed), 1, brush);
            meteor.Draw(list, Release022.Camera(new(0, 0, -20)), 0.48f, 1, brush);
            Check(list.VtxBuffer.Size == end, "expired and behind-camera meteor");
        }
        Console.WriteLine("PASS  Meteor ambient brushes and PNGs, seeded 3-6 counts, staggered flight, clipping, freeze, allocation and WL2");
    }

    private static void CheckBrushAndCount(ImDrawListPtr list, Configuration cfg)
    {
        var camera = Release022.Camera(Vector3.Zero);
        var pose = new PlanePose(new(0, 1, -8), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        MeteorEffect Impact(int seed) => new(pose, 2, pose.Center, Vector3.UnitX, pose.Up, seed);
        var ink = new Ink(cfg);
        var png = System.Reflection.DispatchProxy.Create<Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap, Release023.Wrap>();
        var pngBrush = new ParticleBrush(ParticleShape.CustomPng, Vector3.UnitX, Vector3.UnitY, 1.6f, png);
        foreach (var shape in Enum.GetValues<ParticleShape>())
        {
            var style = cfg.Dynamics with { Shape = shape, ParticleSize = 1.6f, FollowGlow = false, ParticleColor = Vector3.UnitX };
            var brush = shape == ParticleShape.CustomPng ? pngBrush : ParticleBrush.Resolve(style, ink, null);
            var clip = camera.Clip(pose.Center);
            int start = list.VtxBuffer.Size;
            brush.Draw(list, camera.Screen(clip), ParticleBrush.BaseRadius(clip.Z, camera.HalfSize.Y), 1);
            int second = list.VtxBuffer.Size;
            Impact(0).Draw(list, camera, 0.20f, 1, brush);
            Check(second > start && list.VtxBuffer.Size - second == second - start, "matching glyph geometry " + shape);
            for (int i = 0; i < second - start; i++)
            {
                var a = list.VtxBuffer[start + i];
                var b = list.VtxBuffer[second + i];
                Check(a.Pos == b.Pos && a.Col == b.Col && a.Uv == b.Uv, "matching particle shape, size, color and UV " + shape);
            }
        }

        var counts = new HashSet<int>();
        for (int seed = 0; seed < 8; seed++)
        {
            var meteor = Impact(seed);
            int start = list.VtxBuffer.Size;
            meteor.Draw(list, camera, 0.78f, 1, pngBrush);
            int heads = 0;
            for (int i = start; i < list.VtxBuffer.Size; i++)
                if (list.VtxBuffer[i].Uv == Vector2.One) heads++; // One bottom-right UV per PNG head.
            Check(heads == meteor.StarCount && heads == Impact(seed).StarCount, "seeded count matches visible heads");
            counts.Add(heads);
            float end = MeteorEffect.LifetimeFor(seed);
            start = list.VtxBuffer.Size;
            meteor.Draw(list, camera, end - 0.05f, 1, pngBrush);
            Check(list.VtxBuffer.Size > start, "last meteor reaches its fade");
            start = list.VtxBuffer.Size;
            meteor.Draw(list, camera, end, 1, pngBrush);
            Check(list.VtxBuffer.Size == start, "effect expires with its last meteor");
        }
        Check(counts.SetEquals([3, 4, 5, 6]), "all four meteor counts");
    }
}
