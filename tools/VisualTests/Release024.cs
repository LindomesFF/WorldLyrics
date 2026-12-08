using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class Release024
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static unsafe void Run()
    {
        MigrationAndShares();
        var temp = Directory.CreateTempSubdirectory("WorldLyrics-reveal-");
        ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1280,720);
            io.Fonts.AddFontDefault();
            Check(io.Fonts.Build(), "ImGui atlas");
            using var fonts = new FontCatalog(temp.FullName);
            using var cache = new TextureCache(_ =>
            {
                var wrap = DispatchProxy.Create<IDalamudTextureWrap,Release023.Wrap>();
                ((Release023.Wrap)(object)wrap).Released = () => { };
                return wrap;
            }, e => throw new InvalidOperationException("texture upload", e), fonts);
            TestScene(cache, pattern: false);
            TestScene(cache, pattern: true);
        }
        finally { ImGui.DestroyContext(); temp.Delete(true); }
        Console.WriteLine("PASS  SweepReveal ImGui vertices: three reading directions, curvature, ripple, every extrusion slice, leading light and lyric sweep");
        Console.WriteLine("PASS  SweepReveal timing, near plane, scissor, freeze, GPose generation and WLP1/WLS1 replay");
    }

    private static void MigrationAndShares()
    {
        Check((int)SpawnMode.WakeTrail == 5 && SettingsUi.Placements.Select(p => (int)p.Mode).SequenceEqual(new[] { 0,1,2,3,4,7 }) &&
              SettingsUi.Placements[4] == (SpawnMode.TrailPath,"路侧广告牌（沿路两侧）") &&
              SettingsUi.Placements[^1] == (SpawnMode.OverheadRing,"周身环绕漂浮"), "UI placement indices");
        Check((int)EntryEffect.SmoothFade == 0 && (int)EntryEffect.FloatUp == 1 && (int)EntryEffect.StarGather == 2 &&
              (int)EntryEffect.Custom == 3 && (int)EntryEffect.SweepReveal == 4, "entry wire values");
        foreach (int version in Enumerable.Range(0,12))
        foreach (string mode in new[] { "6", "\"Skyward\"", "-42", "99", "7" })
        {
            var c = JsonConvert.DeserializeObject<Configuration>(
                $"{{\"Version\":{version},\"Placement\":{mode},\"EntryEffect\":4,\"Distance\":19}}")!;
            c.Migrate();
            Check(c.Placement == (mode == "7" ? SpawnMode.OverheadRing : SpawnMode.ForwardFan) &&
                c.Distance == 19 && c.EntryEffect == EntryEffect.SweepReveal && !c.Migrate() &&
                c.Version == Math.Max(Configuration.CurrentVersion, version), "idempotent placement migration " + mode);
        }
        var src = new Configuration { EntryEffect = EntryEffect.SweepReveal, FadeIn = 1.7f, FadeOut = 2.1f };
        var dest = new Configuration();
        string code = StyleShare.Export(src);
        Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(code), dest, out _) && StyleShare.Export(dest) == code &&
              dest.EntryEffect == EntryEffect.SweepReveal, "WL2 reveal round trip");
        foreach (string prefix in new[] { "WL1:", "WL2:" })
        {
            var json = JsonNode.Parse(code[4..])!.AsObject();
            if (prefix == "WL1:") json.Remove("Dynamics");
            byte[] Input() => Encoding.UTF8.GetBytes(prefix + json.ToJsonString());
            dest.EntryEffect = EntryEffect.FloatUp;
            Check(StyleShare.TryImport(Input(),dest,out _) && dest.EntryEffect == EntryEffect.SweepReveal, prefix + " reveal");
            dest.SavePreset("kept");
            var before = JsonConvert.SerializeObject(dest);
            json["EntryEffect"] = 5;
            Check(!StyleShare.TryImport(Input(),dest,out _) && before == JsonConvert.SerializeObject(dest), prefix + " atomic rejection");
        }
        dest.EntryEffect = (EntryEffect)(-1);
        dest.SavePreset("invalid");
        Check(dest.Migrate() && dest.EntryEffect == EntryEffect.SmoothFade && dest.ApplyPreset("invalid") &&
              dest.EntryEffect == EntryEffect.SmoothFade, "invalid active and preset effects repaired");
        Console.WriteLine("PASS  Skyward numeric/name migration v0-v11, stable overhead/UI indices and SweepReveal style compatibility");
    }

    private static CameraFrame Camera(Vector3 eye, Vector3 direction)
    {
        var view = Matrix4x4.CreateLookAt(eye,eye+direction,Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1,16f/9,0.1f,120);
        return new(eye,direction,view*projection,new(640,360),new(640,360));
    }

    private static ImDrawVert[] Draw(WorldScene scene, CameraFrame camera, bool maskCorner = false)
    {
        ImGui.NewFrame();
        try
        {
            var list = ImGui.GetBackgroundDrawList();
            if (maskCorner) list.PushClipRect(Vector2.Zero,new(2,2),true);
            try { scene.Draw(camera,Vector3.Zero); }
            finally { if (maskCorner) list.PopClipRect(); }
            var vertices = Enumerable.Range(0,list.VtxBuffer.Size).Select(i => list.VtxBuffer[i]).ToArray();
            Check(vertices.All(v => PerspectivePlane.SafeScreen(camera,v.Pos) && float.IsFinite(v.Uv.LengthSquared())), "safe projected vertices");
            return vertices;
        }
        finally { ImGui.EndFrame(); }
    }

    private static uint Rgb(ImDrawVert v) => v.Col & 0x00FFFFFFu;

    private static void CheckLayers(ImDrawVert[] full, ImDrawVert[] partial, float edge, int layers, SweepDirection direction)
    {
        // The atlas top half is the face. Each backing slice has its own RGB tint.
        var faces = full.Chunk(4).Where(q => q.All(v => v.Uv.Y <= 0.5f)).SelectMany(q => q).GroupBy(Rgb).ToArray();
        Check(faces.Length == layers + 1, "all reference slices present");
        foreach (var face in faces)
        {
            var reference = face.Chunk(4).ToArray();
            var clipped = partial.Where(v => Rgb(v) == face.Key).ToArray();
            uint maxAlpha = face.Max(v => v.Col >> 24);
            float lo = direction == SweepDirection.LeftToRight ? 0 : direction == SweepDirection.RightToLeft ? 1-edge : (1-edge)/2;
            float hi = direction == SweepDirection.LeftToRight ? edge : direction == SweepDirection.RightToLeft ? 1 : (1+edge)/2;
            Check(clipped.Length > 0 && Math.Abs(clipped.Min(v => v.Uv.X)-lo) < 0.0001f &&
                  Math.Abs(clipped.Max(v => v.Uv.X)-hi) < 0.0001f, "same U cut on every slice");
            Check(clipped.Where(v => Math.Abs(Distance(v.Uv.X,direction)-edge) < 0.00001f).All(v => (v.Col >> 24) == 0) &&
                  clipped.Any(v => (v.Col >> 24) > 0 && (v.Col >> 24) < maxAlpha && Distance(v.Uv.X,direction) > edge-PerspectivePlane.RevealWidth) &&
                  clipped.Max(v => v.Col >> 24) == maxAlpha, "transparent tip, feather and full opacity");
            float leftX = clipped.Where(v => Math.Abs(v.Uv.X-lo) < 0.00001f).Average(v => v.Pos.X);
            Check(clipped.Where(v => Math.Abs(v.Uv.X-hi) < 0.00001f).Average(v => v.Pos.X) > leftX, "readable screen order");
            for (int i = 0; i < clipped.Length; i += Math.Max(1,clipped.Length / 24))
            {
                var v = clipped[i];
                Check(reference.Any(q => PortraitTests.MatchesFace(v,q[0],q[1],q[2],0) ||
                                         PortraitTests.MatchesFace(v,q[0],q[2],q[3],0)), "reveal aligned with projected source triangle");
            }
        }
    }

    private static float Distance(float u, SweepDirection direction) => direction switch
    {
        SweepDirection.CenterOut => Math.Abs(2 * u - 1),
        SweepDirection.RightToLeft => 1 - u,
        _ => u,
    };

    private static void TestScene(TextureCache cache, bool pattern)
    {
        var c = new Configuration { Placement = SpawnMode.CameraFront, Distance = 8, EntryEffect = EntryEffect.SweepReveal,
            FadeIn = 2, FadeOut = 2, Hold = 8, Hover = false, Particles = false, LyricSweep = false,
            OccludeByGameWindows = false, ExtrusionLayers = 5, PatternSource = PatternSource.BuiltIn };
        var front = Camera(new(0,c.Elevation,0),-Vector3.UnitZ);
        var scene = new WorldScene(cache,c);
        scene.BeginFrame(false,10);
        if (pattern) scene.SpawnPattern(Vector3.Zero,0,front);
        else scene.Spawn("Starlight 星光",Vector3.Zero,0,front,false);
        var p = scene.Planes.Single();
        p.Adjustment.Yaw = 20;
        var back = Camera(p.Center-8*Vector3.UnitZ,Vector3.UnitZ);
        scene.BeginFrame(false,11);
        var timer = Stopwatch.StartNew();
        while (Draw(scene,front).Length == 0)
        {
            if (timer.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for reveal texture");
            Thread.Sleep(1);
        }
        const float edge = (1 + PerspectivePlane.RevealWidth) * 0.5f;
        uint lightRgb = ImGui.ColorConvertFloat4ToU32(new Vector4(Vector3.Lerp(c.Glow,Vector3.One,0.55f),1)) & 0xFFFFFFu;
        foreach (var direction in Enum.GetValues<SweepDirection>())
        foreach (float bend in new[] { 0, -0.75f, 0.85f })
        foreach (bool ripple in new[] { false, true })
        foreach (var camera in new[] { front, back })
        {
            c.Dynamics = c.Dynamics with { PlaneCurvature = bend, SweepDirection = direction, Interaction = InteractionMode.WaterRipple };
            p.RippleBorn = ripple ? scene.Time-0.25 : double.NegativeInfinity;
            p.RippleContact = new(0.32f,0.5f);
            var partial = Draw(scene,camera);
            Check(p.Wave.HasImpact == ripple && partial.All(v => Distance(v.Uv.X,direction) <= edge + 0.00001f), "all geometry follows reveal");
            var light = partial.Where(v => Rgb(v) == lightRgb && (v.Col >> 24) > 0).ToArray();
            Check(light.Length > 0 && light.All(v => Distance(v.Uv.X,direction) >= edge-PerspectivePlane.RevealWidth-0.00001f &&
                v.Uv.Y >= 0.5f && (v.Col >> 24) < 128), "soft leading light on the glyph mask");
            c.FadeIn = 0.1f;
            var full = Draw(scene,camera);
            c.FadeIn = 2;
            Check(full.All(v => Rgb(v) != lightRgb), "leading light leaves the face after entry");
            if (direction == SweepDirection.CenterOut)
                Check(light.Any(v => v.Uv.X < 0.5f) && light.Any(v => v.Uv.X > 0.5f), "both outward light fronts");
            CheckLayers(full,partial,edge,c.ExtrusionLayers,direction);
        }

        c.Dynamics = c.Dynamics with { SweepDirection = SweepDirection.LeftToRight, PlaneCurvature = 0, OwnSweepColor = true, SweepColor = Vector3.UnitY };
        p.RippleBorn = double.NegativeInfinity;
        p.SweepDuration = 5;
        p.PlaybackElapsed = 2.3;
        c.LyricSweep = true;
        var overlay = Draw(scene,front);
        Check(overlay.Any(v => Rgb(v) == 0x00FF00 && (v.Col >> 24) != 0) && overlay.All(v => v.Uv.X <= edge+0.00001f),
            "independent lyric sweep confined to revealed glyphs");
        Check(Draw(scene,front,true).Length == 0, "window scissor culls reveal");
        p.Adjustment.Yaw = 62;
        var near = Camera(p.Center+Vector3.UnitZ*1.65f,-Vector3.UnitZ);
        var slice = Draw(scene,near);
        Check(slice.Length > 0 && slice.All(v => v.Uv.X <= edge+0.00001f) && slice.Max(v => v.Col >> 24) < 255,
            "near-clipped and lens-faded reveal");
        Check(Draw(scene,Camera(front.Eye,Vector3.UnitZ)).Length == 0, "behind lens");
        p.Adjustment.Yaw = 0;
        scene.BeginFrame(true,11.1);
        var held = Draw(scene,front);
        Check(held.Max(v => v.Uv.X) == 1 && held.Any(v => Rgb(v) == 0x00FF00 && (v.Col >> 24) != 0) &&
              held.All(v => Rgb(v) != lightRgb), "freeze during entry shows full face with lyric sweep");
        var frame = PoseAnchor.Resolve(c.Anchor,front,default,c.Distance,c.Elevation);
        var wls = Encoding.UTF8.GetBytes(SceneShare.Encode(scene.CaptureScene(frame)));
        var wlp = Encoding.UTF8.GetBytes(PortraitShare.Export(scene.CapturePortrait(frame)));
        Check(scene.ImportScene(wls,frame) && c.EntryEffect == EntryEffect.SweepReveal && Draw(scene,front).Max(v => v.Uv.X) == 1,
            "WLS1 partial-age import displays full face");
        scene.BeginFrame(false,14);
        Check(Draw(scene,front).Max(v => v.Uv.X) == 1, "resume without re-entering");
        Check(scene.ImportPortrait(wlp,front,default) && c.EntryEffect == EntryEffect.SweepReveal && Draw(scene,front).Max(v => v.Uv.X) == 1,
            "WLP1 preserves active reveal style and displays full face");
        scene.Clear();
        scene.BeginFrame(false,15);
        scene.SpawnPortrait("Starlight 星光",front,frame);
        var posed = scene.Planes.Single();
        c.FadeIn = 3;
        scene.Animate(posed,new(160,80),default,double.PositiveInfinity);
        Check(posed.Reveal == 1 && posed.Alpha == 1, "fresh unfrozen GPose card stays complete after a duration change");
        var quarter = Motion.Sample(c.EntryEffect,c.Dynamics,0.25f,0);
        var exit = Motion.Sample(c.EntryEffect,c.Dynamics,1,0.25f);
        Check(quarter.Reveal == 0.15625f && quarter.Alpha == 1 && exit.Reveal == 1 && exit.Alpha == 0.84375f &&
              Motion.Sample(c.EntryEffect,c.Dynamics,1,1).Alpha == 0, "eased entry and exit endpoints");
    }
}
