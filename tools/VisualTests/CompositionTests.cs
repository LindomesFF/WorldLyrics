using System.Numerics;
using System.Reflection;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class CompositionTests
{
    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException(label);
    }

    private static Configuration Settings() => new()
    {
        SmartComposition = true, Placement = SpawnMode.CameraFront, Distance = 13.47f, Elevation = 2.24f, TextHeight = 0.64f,
        MaxPlanes = 9, Hold = 8, RandomSpreadDeg = 66.235f, RandomDistanceRange = 4.788f,
        RandomElevationRange = 1.017f, Hover = false, EntryEffect = EntryEffect.SweepReveal,
    };

    private static CameraFrame View(float aspect = 16f / 9, float back = 7, float pitch = 0)
    {
        var eye = new Vector3(0, 1.65f + back * MathF.Tan(pitch), back);
        var forward = Vector3.Normalize(new Vector3(0, 1.65f, 0) - eye);
        var vp = Matrix4x4.CreateLookAt(eye, eye + forward, Vector3.UnitY) *
                 Matrix4x4.CreatePerspectiveFieldOfView(1, aspect, 0.1f, 150);
        return new(eye, forward, vp, new(700, 460), new(360 * aspect, 360));
    }

    private static WorldScene.Plane Place(WorldScene scene, CameraFrame camera, Pixels pixels, Vector3 feet = default)
    {
        scene.EndLyric();
        scene.Spawn("First line", feet, MathF.PI, camera, false, 3, true, "第二行", remainingSeconds: 2);
        var p = scene.Planes[^1];
        p.GlyphSize = pixels.GlyphSize;
        p.InkBounds = pixels.InkBounds;
        scene.Compose(p, feet, camera);
        scene.UpdateLyric(0.8, false);
        scene.Animate(p, p.GlyphSize, feet, double.PositiveInfinity);
        return p;
    }

    private static ScreenRect Bounds(WorldScene.Plane p, CameraFrame camera) =>
        WorldScene.ProjectInk(camera, p.Pose, new(p.HalfWidth, p.HalfHeight), p.InkBounds, p.Wave.Curvature);

    private static bool Fits(ScreenRect r) => r.HasArea && r.Min.X > -0.94f && r.Max.X < 0.94f &&
                                           r.Min.Y > -0.89f && r.Max.Y < 0.89f;

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("WorldLyrics-compose-");
        try
        {
            using var fonts = new FontCatalog(temp.FullName);
            var ink = new Ink(Settings());
            var small = TextRaster.Make("Take the long way home", "沿着这条路回家", ink, fonts, default);
            var large = TextRaster.Make("Follow the light across the sky and all the way to the horizon",
                "从脚下的微光一直到远方的地平线，星光在我们身后慢慢散开", ink, fonts, default);
            Avoidance(small);
            NarrowView(large);
            Travel(small);
            Focus(small);
            Isolation(small);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void Avoidance(Pixels glyph)
    {
        var c = Settings();
        var scene = new WorldScene(null!, c);
        var camera = View();
        var actor = WorldScene.ActorBounds(camera, default, false);
        Check(actor.HasArea && WorldScene.ActorBounds(camera, default, true).Area > actor.Area, "larger mounted silhouette");
        scene.BeginFrame(false, 10);
        var first = Place(scene, camera, glyph);
        var fixedCenter = first.Center;
        var a = Bounds(first, camera);
        Check(Fits(a) && !a.Intersect(actor).HasArea, $"first projected line clears player {a} {actor}");
        c.Distance = 21;
        scene.BeginFrame(false, 11);
        var second = Place(scene, camera, glyph);
        var b = Bounds(second, camera);
        Check(Fits(b) && !a.Intersect(b).HasArea && !b.Intersect(actor).HasArea,
              $"different world depths do not overlap on screen {a} {b}");
        Check(first.Center == fixedCenter && double.IsPositiveInfinity(first.Exit), "old anchor and lifetime retained");
        var center = second.Center;
        scene.Compose(second, default, View(4f / 3, 3, 0.45f));
        Check(second.Center == center && second.Layout == WorldScene.LayoutPass.None, "camera does not reflow settled lines");
        Console.WriteLine("PASS  Real bilingual ink, player and mount projection, different world depths, stable anchors");
    }

    private static void NarrowView(Pixels glyph)
    {
        var c = Settings();
        c.Distance = 5;
        c.TextHeight = 1.6f;
        c.Dynamics = new() { PlaneCurvature = 0.5f };
        var scene = new WorldScene(null!, c);
        var camera = View(4f / 3, 4);
        scene.BeginFrame(false, 1);
        var p = Place(scene, camera, glyph);
        var bounds = Bounds(p, camera);
        Check(Fits(bounds) && p.WidthLimit < 30 && c.TextHeight == 1.6f && p.Adjustment.Scale == 1,
              $"fit wide curved line without changing global or manual scale {bounds} {p.WidthLimit}");
        for (int i = 0; i <= 24; i++)
        {
            float x = float.Lerp(p.InkBounds.X, p.InkBounds.Z, i / 24f);
            foreach (float y in new[] { p.InkBounds.Y, p.InkBounds.W })
            {
                var world = p.Pose.Center + p.Pose.Right * (p.HalfWidth * x) + p.Pose.Up * (p.HalfHeight * y) +
                            p.Pose.Normal * p.Wave.Bend((x + 1) / 2);
                var screen = camera.Screen(camera.Clip(world));
                var unit = Vector2.Abs((screen - camera.ScreenCenter) / camera.HalfSize);
                Check(unit.X < 0.94f && unit.Y < 0.89f, $"actual projected curve inside viewport {unit}");
            }
        }
        c = Settings();
        c.Placement = SpawnMode.ForwardFan;
        scene = new WorldScene(null!, c);
        foreach (float aspect in new[] { 4f / 3, 16f / 9, 21f / 9 })
        foreach (float pitch in new[] { 0f, 0.24f })
        {
            camera = View(aspect, 7, pitch);
            scene.Clear();
            for (int i = 0; i < 9; i++)
            {
                scene.BeginFrame(false, 2 + i * 0.5);
                p = Place(scene, camera, glyph);
                Check(Fits(Bounds(p, camera)), $"fan clipping at {aspect} / {pitch} for {p.Center} {Bounds(p, camera)}");
            }
        }
        Console.WriteLine("PASS  Curved long lyrics, nine coexisting bilingual cards, 4:3/16:9/21:9 and pitched cameras");
    }

    private static void Travel(Pixels glyph)
    {
        var c = Settings();
        c.Placement = SpawnMode.ForwardFan;
        var scene = new WorldScene(null!, c);
        var camera = View();
        var velocity = new Vector3(0, 0, -10);
        for (int i = 0; i <= 60; i++)
        {
            scene.BeginFrame(false, 10 + i / 60d);
            scene.TrackMovement(velocity * ((i - 60) / 60f), camera, mounted: true);
        }
        for (int i = 0; i < 16; ++i)
        {
            var p = Place(scene, camera, glyph);
            Check(p.Pose.SurfaceHit(velocity * 1.9f, velocity * 2.1f, p.HalfWidth, p.HalfHeight, 0, out _),
                  $"composition keeps the predicted crossing {p.Center}");
        }
        Console.WriteLine("PASS  Smart composition and speed adaptation preserve the mounted crossing path");
    }

    private static void Focus(Pixels glyph)
    {
        var c = Settings();
        var scene = new WorldScene(null!, c);
        var camera = View();
        scene.BeginFrame(false, 1);
        var old = Place(scene, camera, glyph);
        scene.BeginFrame(false, 2);
        var active = Place(scene, camera, glyph);
        var texture = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
        old.Texture = active.Texture = texture;
        float Factor(double time, bool freeze = false)
        {
            scene.BeginFrame(freeze, time);
            old.Alpha = active.Alpha = old.OpacityFactor = active.OpacityFactor = 1;
            scene.ApplyLyricFocus(camera);
            Check(active.Alpha == 1 && active.OpacityFactor == 1, "active line stays bright");
            return old.Alpha;
        }
        Check(Factor(2) == 1 && Factor(2.375) is > 0.7f and < 0.8f && Factor(2.8) is > 0.47f and < 0.49f,
              "ended line fades smoothly over 750 ms");
        old.Pose = active.Pose;
        Check(Factor(2.9) is > 0.09f and < 0.11f && Factor(3, true) == 1, "extra fade at overlap, freeze excluded");
        c.SmartComposition = false;
        Check(Factor(4) == 1, "opt-out restores unmodified opacity");
        Console.WriteLine("PASS  Gradual history dimming, active-line priority, overlapping ink, freeze and opt-out");
    }

    private static void Isolation(Pixels glyph)
    {
        var c = JsonConvert.DeserializeObject<Configuration>("""{"Version":13,"Distance":14,"Placement":0}""")!;
        Check(!c.SmartComposition && c.Distance == 14, "default without rewriting legacy settings");
        var camera = View();
        var scene = new WorldScene(null!, c);
        scene.BeginFrame(false, 1);
        c.SmartComposition = false;
        var baseline = Place(scene, camera, glyph).Center;
        Check(baseline == new Vector3(0, c.Elevation, -14) &&
              !JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(c))!.SmartComposition, "off persists");
        c.SmartComposition = true;
        scene.TrackMovement(default, camera, gpose: true);
        Check(Place(scene, camera, glyph).Center == baseline, "GPose bypass");
        scene.TrackMovement(default, camera);
        c.WorldAnchor = WorldAnchorMode.Stage;
        Check(Place(scene, camera, glyph).Center == baseline, "stage bypass");
        scene.Clear();
        c.WorldAnchor = WorldAnchorMode.Elastic;
        var p = Place(scene, camera, glyph);
        var center = p.Center;
        scene.BeginFrame(false, 1.1);
        scene.TrackMovement(default, camera);
        Check(Vector3.Distance(p.Center, center) < 0.0001f && p.FollowOffset == center, "elastic target moves with initial composition");
        scene.Clear();
        c.WorldAnchor = WorldAnchorMode.World;
        Check(Place(scene, camera with { ViewProjection = default }, glyph).Center == baseline, "invalid projection fallback");
        foreach (var mode in new[] { SpawnMode.TrailPath, SpawnMode.Around360, SpawnMode.OverheadRing })
        {
            scene.Clear();
            c.Placement = mode;
            scene.Spawn("Stay here", default, 0, camera, false, 3, true);
            p = scene.Planes.Single();
            var slot = (p.Center, p.Right, p.Normal);
            p.GlyphSize = glyph.GlyphSize;
            p.InkBounds = glyph.InkBounds;
            scene.Compose(p, default, camera);
            Check(slot == (p.Center, p.Right, p.Normal), $"preserve {mode} pose");
        }
        Console.WriteLine("PASS  Settings compatibility, disabled layout, stage, GPose, elastic follow, fixed slots and invalid projection");
    }
}
