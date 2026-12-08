using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class Release023
{
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    private static CameraFrame Camera(Vector3 eye)
    {
        var view = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 16f/9, 0.1f, 150);
        return new(eye, -Vector3.UnitZ, view * projection, new(640,360), new(640,360));
    }

    internal static unsafe void Run()
    {
        MigrationAndFill();
        ShapeCompatibility();
        CadenceAndPlacement();
        Raster();
        ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1280,720);
            io.Fonts.AddFontDefault();
            Check(io.Fonts.Build(), "ImGui atlas");
            DrawAndCollide();
        }
        finally { ImGui.DestroyContext(); }
    }

    private static void MigrationAndFill()
    {
        var camera = Camera(new(0,2,1));
        for (int version = 0; version <= 10; version++)
        foreach (string old in new[] { "2", "\"Target\"", "96" })
        {
            var c = JsonConvert.DeserializeObject<Configuration>(
                $"{{\"Version\":{version},\"Anchor\":{old},\"Atmosphere\":false,\"TitleFormat\":\"my title\"}}")!;
            c.SavePreset("saved");
            Check(c.Migrate() && !c.Migrate() && c.Anchor == PoseAnchorKind.Camera &&
                c.Version == Math.Max(version, Configuration.CurrentVersion) && c.ApplyPreset("saved") &&
                c.TitleFormat == "my title" && !c.ShowsTitles && !c.ShowsPatterns &&
                c.InstrumentalDisplay == InstrumentalMode.Title && c.PatternScale == 1.5f && c.PatternInterval == 4.5f,
                "legacy config " + version);
        }
        Check(PoseAnchor.Resolve((PoseAnchorKind)2, camera, default, 14, 1) ==
              PoseAnchor.Resolve(PoseAnchorKind.Camera, camera, default, 14, 1), "legacy snapshot anchor resolution");
        var corrupt = new Configuration { Anchor = PoseAnchorKind.Player, InstrumentalDisplay = (InstrumentalMode)8,
            PatternSource = (PatternSource)(-1), PatternShape = ParticleShape.CustomPng, PatternTexture = "../bad.png",
            PatternInterval = float.NaN, PatternScale = float.PositiveInfinity };
        Check(corrupt.Migrate() && !corrupt.Migrate() && corrupt.Anchor == PoseAnchorKind.Player && corrupt.ShowsTitles &&
            !corrupt.ShowsPatterns && corrupt.PatternSource == PatternSource.FollowParticles && corrupt.PatternTexture == "" &&
            corrupt.PatternShape == ParticleShape.SoftDot && corrupt.PatternInterval == 4.5f && corrupt.PatternScale == 1.5f,
            "config repair");
        corrupt.PatternInterval = 70;
        corrupt.PatternScale = -1;
        Check(corrupt.Migrate() && corrupt.PatternInterval == 30 && corrupt.PatternScale == 0.6f, "finite clamps");

        using var input = typeof(Release023).Assembly.GetManifestResourceStream("WorldLyrics.LegacyShares.txt");
        using var reader = new StreamReader(input!);
        foreach (string code in new[] { reader.ReadLine()!, reader.ReadLine()! })
        foreach (var mode in Enum.GetValues<FillMode>())
        {
            var json = JsonNode.Parse(code[4..])!;
            json["Raster"]!["Gradient"] = mode == FillMode.Gradient;
            json["Raster"]!["Rainbow"] = mode == FillMode.Rainbow;
            Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(code[..4]+json.ToJsonString()), corrupt, out _) &&
                  corrupt.Raster.Fill == mode, "legacy fill read");
            foreach (var next in Enum.GetValues<FillMode>())
            {
                corrupt.Raster = corrupt.Raster.WithFill(next);
                var dest = new Configuration();
                Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(StyleShare.Export(corrupt)), dest, out _) &&
                    dest.Raster.Fill == next && dest.Raster.Gradient == (next == FillMode.Gradient) &&
                    dest.Raster.Rainbow == (next == FillMode.Rainbow), "mutually exclusive fill round trip");
            }
            json["Raster"]!["Gradient"] = true;
            json["Raster"]!["Rainbow"] = true;
            Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(code[..4]+json.ToJsonString()), corrupt, out _) &&
                corrupt.Raster is { Gradient:false, Rainbow:true }, "legacy double flags retain rainbow precedence");
        }
        Console.WriteLine("PASS  v0-v10 numeric/named target migration, instrumental validation, WL1/WL2 fill mappings");
    }

    private static void CadenceAndPlacement()
    {
        var c = new Configuration();
        Check(InstrumentalCue.Due(c,0,null,null,0) == new InstrumentalCue(true,false), "default title");
        c.InstrumentalDisplay = InstrumentalMode.Both;
        Check(InstrumentalCue.Due(c,10,null,null,0) == new InstrumentalCue(true,false) &&
              InstrumentalCue.Due(c,14.49,10,10,0) == default &&
              InstrumentalCue.Due(c,14.5,10,10,0) == new InstrumentalCue(false,true) &&
              InstrumentalCue.Due(c,42,10,40,0).Title && InstrumentalCue.Due(c,42.01,42,35,0) == default && InstrumentalCue.Due(c,15,10,10,75).Title,
              "mixed title and pattern clocks");
        c.InstrumentalDisplay = InstrumentalMode.Pattern;
        Check(InstrumentalCue.Due(c,0,null,null,200) == new InstrumentalCue(false,true), "pattern only");
        c.Atmosphere = false;
        Check(InstrumentalCue.Due(c,100,null,null,200) == default, "old disable switch");
        c.Dynamics = c.Dynamics with { Shape = ParticleShape.CustomPng, ParticleTexture = "star.png" };
        Check(PatternCard.Select(c) is { Shape:ParticleShape.CustomPng, Texture:"star.png" }, "follow custom particle");
        c.PatternSource = PatternSource.RandomGeometry;
        Check(PatternCard.Geometry.Length == 12 && !PatternCard.Geometry.Contains(ParticleShape.CustomPng) &&
            PatternCard.Geometry.Contains(ParticleShape.Lightning) && PatternCard.Geometry.Contains(ParticleShape.Clover) &&
            Enumerable.Range(0,100).All(_ =>
            PatternCard.Geometry.Contains(PatternCard.Select(c).Shape)), "random geometry pool");
        c.MaxPlanes = 2;
        var camera = Camera(new(0,2,5));
        var scene = new WorldScene(null!,c);
        scene.BeginFrame(false,10);
        foreach (var anchor in Enum.GetValues<WorldAnchorMode>())
        foreach (var (mode, _) in SettingsUi.Placements)
        {
            c.WorldAnchor = anchor;
            c.Placement = mode;
            scene.SpawnPattern(Vector3.Zero,0,camera);
            var p = scene.Planes[^1];
            Check(p.Pattern != null && float.IsFinite(p.Center.LengthSquared()) && scene.Planes.Count <= 2 &&
                p.FollowOffset.HasValue == (c.EffectiveAnchor == WorldAnchorMode.Elastic), "card placement "+mode);
        }
        var last = scene.Planes[^1];
        scene.BeginFrame(true,12);
        scene.SpawnPattern(Vector3.Zero,0,camera);
        Check(ReferenceEquals(last,scene.Planes[^1]), "no automatic pattern while frozen");
        Console.WriteLine("PASS  Instrumental display modes, first/repeat cues, twelve random geometries, six placements, anchors, capacity and freeze");
    }

    private static void Raster()
    {
        var c = new Configuration { Color = Vector3.One };
        var hashes = new HashSet<string>();
        foreach (var shape in PatternCard.Geometry)
        {
            var p = PatternRaster.Make(shape,null,new(c),default);
            int half = p.Rgba.Length / 2;
            Check(p.Rgba.Length < TextureCache.CardBudget / WorldScene.Capacity &&
                Enumerable.Range(0,half/4).Any(i => p.Rgba[4*i+3] > 100 && p.Rgba[half+4*i+3] > 0) &&
                hashes.Add(Convert.ToHexString(SHA256.HashData(p.Rgba))), "distinct painted face and light mask "+shape);
        }
        var colors = new HashSet<string>();
        foreach (var mode in Enum.GetValues<FillMode>())
        {
            c.Raster = (c.Raster with { GradientEnd = Vector3.UnitZ }).WithFill(mode);
            var p = PatternRaster.Make(ParticleShape.Star,null,new(c),default);
            Check(colors.Add(Convert.ToHexString(SHA256.HashData(p.Rgba))), "pattern fill " + mode);
        }

        var dir = Directory.CreateTempSubdirectory("WorldLyrics-pattern-");
        try
        {
            using var catalog = new ParticleCatalog(dir.FullName);
            catalog.Refresh();
            string path = Path.Combine(catalog.DirectoryPath,"mark.png");
            using (var bitmap = new Bitmap(4,2))
            {
                bitmap.SetPixel(1,1,Color.Red);
                bitmap.Save(path, ImageFormat.Png);
            }
            byte[] broken = File.ReadAllBytes(path);
            broken[^1] ^= 1;
            File.WriteAllBytes(Path.Combine(catalog.DirectoryPath,"broken.png"),broken);
            catalog.Refresh();
            var scene = new WorldScene(null!,c,catalog);
            c.PatternSource = PatternSource.LocalPng;
            c.PatternTexture = "mark.png";
            c.Raster = new();
            c.GlowStrength = 0;
            scene.SpawnPattern(default,0,Camera(Vector3.Zero));
            var p = scene.Planes[^1];
            var key = TextureCache.Key.For(p,new(c),catalog);
            Check(key is { Shape:ParticleShape.CustomPng, Image.Width:4, Image.Height:2 }, "verified image only");
            var paint = PatternRaster.Make(key.Shape!.Value,key.Image,key.Style,default);
            Check(Enumerable.Range(0,paint.Rgba.Length/8).Any(i => paint.Rgba[4*i] == 255 &&
                paint.Rgba[4*i+1] == 0 && paint.Rgba[4*i+3] == 255), "custom PNG keeps color and coverage");
            var frame = PoseAnchor.Resolve(PoseAnchorKind.Camera,Camera(Vector3.Zero),default,14,1);
            byte[] code = Encoding.UTF8.GetBytes(PortraitShare.Export(scene.CapturePortrait(frame)));
            var dest = new WorldScene(null!,new());
            Check(dest.ImportPortrait(code,Camera(Vector3.Zero),default) && dest.Planes.Single().Pattern == p.Pattern,
                "WLP1 pattern settings retained without local file");
            var json = JsonNode.Parse(Encoding.UTF8.GetString(code)[5..])!;
            json["Cards"]![0]!["Pattern"]!["Texture"] = "../bad.png";
            var original = dest.Selected;
            Check(!dest.ImportPortrait(Encoding.UTF8.GetBytes("WLP1:"+json.ToJsonString()),Camera(Vector3.Zero),default) &&
                ReferenceEquals(dest.Selected,original) && dest.Frozen, "invalid pattern import is atomic");
            foreach (var missing in new[] { "broken.png", "absent.png" })
            {
                c.PatternTexture = missing;
                scene.SpawnPattern(default,0,Camera(Vector3.Zero));
                Check(TextureCache.Key.For(scene.Planes[^1],new(c),catalog) is { Shape:ParticleShape.SoftDot, Image:null },
                    "missing or CRC-invalid PNG uses the dot raster");
            }
        }
        finally { dir.Delete(true); }
        Console.WriteLine("PASS  Twelve unique pattern atlases, three fills, RGBA PNG, CRC/missing fallback and atomic WLP1 replay");
    }

    private static void ShapeCompatibility()
    {
        string[] wireNames = ["SoftDot", "Diamond", "Filament", "Shard", "Star", "Halo", "CustomPng",
                              "Paw", "Note", "Bubble", "Snowflake", "Lightning", "Clover"];
        var camera = Camera(Vector3.Zero);
        var frame = PoseAnchor.Resolve(PoseAnchorKind.Camera, camera, default, 14, 1.38f);
        for (int id = 0; id < wireNames.Length; id++)
        {
            var shape = (ParticleShape)id;
            Check(shape.ToString() == wireNames[id], "stable wire name and integer " + id);
            if (shape == ParticleShape.CustomPng) continue;
            foreach (string token in new[] { id.ToString(), JsonConvert.ToString(wireNames[id]) })
            {
                var c = JsonConvert.DeserializeObject<Configuration>(
                    $$"""{"PatternShape":{{token}},"Dynamics":{"Shape":{{token}} } }""")!;
                c.Migrate();
                var saved = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(c))!;
                Check(!saved.Migrate() && saved.PatternShape == shape && saved.Dynamics.Shape == shape,
                    "configuration round trip " + token);
            }
            var config = new Configuration { PatternSource = PatternSource.BuiltIn, PatternShape = shape };
            var scene = new WorldScene(null!, config);
            scene.BeginFrame(false, 1);
            scene.SpawnPattern(default, 0, camera);
            scene.BeginFrame(true, 2);
            var replay = new WorldScene(null!, new());
            var portrait = Encoding.UTF8.GetBytes(PortraitShare.Export(scene.CapturePortrait(frame)));
            var snapshot = Encoding.UTF8.GetBytes(SceneShare.Encode(scene.CaptureScene(frame)));
            Check(replay.ImportPortrait(portrait, camera, default) && replay.Planes.Single().Pattern?.Shape == shape &&
                  replay.ImportScene(snapshot, frame) && replay.Planes.Single().Pattern?.Shape == shape,
                  "WLP1 and WLS1 retain " + shape);
        }
        foreach (var invalid in new[] { (ParticleShape)(-1), (ParticleShape)13 })
        {
            var c = new Configuration { PatternShape = invalid, Dynamics = new() { Shape = invalid } };
            Check(ParticleBrush.Resolve(c.Dynamics, new(c), null).Shape == ParticleShape.SoftDot &&
                  c.Migrate() && c.PatternShape == ParticleShape.SoftDot && c.Dynamics.Shape == ParticleShape.SoftDot,
                  "invalid particle and pattern shapes fall back to SoftDot");
        }
        Console.WriteLine("PASS  Stable shape IDs 0-12, named and numeric configs, pattern share replay and bounds repair");
    }

    public class Wrap : DispatchProxy
    {
        internal Action? Released;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Dispose") Released!();
            return method?.Name switch { "get_Handle" => new ImTextureID(7UL), "get_Width" => 160, "get_Height" => 320, _ => null };
        }
    }

    private static void DrawAndCollide()
    {
        var c = new Configuration { OccludeByGameWindows = false, Particles = false, Hover = false, Distance = 4,
            Placement = SpawnMode.CameraFront, PatternSource = PatternSource.BuiltIn, PatternShape = ParticleShape.Snowflake };
        int uploads = 0, released = 0, failures = 0;
        bool failOnce = true;
        using var cache = new TextureCache(pixels =>
        {
            if (failOnce) { failOnce = false; throw new IOException("test upload failure"); }
            var wrap = DispatchProxy.Create<IDalamudTextureWrap,Wrap>();
            ((Wrap)(object)wrap).Released = () => released++;
            uploads++;
            return wrap;
        }, _ => failures++, null!);
        var scene = new WorldScene(cache,c);
        var camera = Camera(new(0,c.Elevation,0));
        var feet = new Vector3(0,0,-3.4f);
        ImDrawVert[] Draw(CameraFrame view)
        {
            ImGui.NewFrame();
            try
            {
                scene.Draw(view,feet);
                var list = ImGui.GetBackgroundDrawList();
                var vertices = Enumerable.Range(0,list.VtxBuffer.Size).Select(i => list.VtxBuffer[i]).ToArray();
                Check(vertices.All(v => PerspectivePlane.SafeScreen(view,v.Pos) &&
                    float.IsFinite(v.Uv.LengthSquared())), "actual finite submitted vertices");
                return vertices;
            }
            finally { ImGui.EndFrame(); }
        }
        void WaitForFace()
        {
            var timer = Stopwatch.StartNew();
            while (Draw(camera).Length == 0)
            {
                if (timer.Elapsed.TotalSeconds > 5) throw new TimeoutException("pattern texture");
                Thread.Sleep(1);
            }
        }
        foreach (var mode in new[] { InteractionMode.Shatter, InteractionMode.Crystal, InteractionMode.WaterRipple, InteractionMode.Meteor })
        {
            scene.BeginFrame(false,10);
            c.Dynamics = c.Dynamics with { Interaction = mode };
            scene.SpawnPattern(Vector3.Zero,0,camera);
            var p = scene.Planes.Single();
            scene.BeginFrame(false,11);
            feet.Z = -4.8f;
            scene.TrackMovement(feet,camera);
            WaitForFace();
            Check(p.HalfHeight > c.TextHeight * 0.5f && failures == 1, "scaled body and fallback upload");
            p.Adjustment.Yaw = 55;
            Check(Draw(Camera(p.Center+Vector3.UnitZ*1.7f)).Length != 0, "visible partial near-plane slice");
            Check(Draw(Camera(p.Center-Vector3.UnitZ*3)).Length == 0, "fully behind lens");
            p.Adjustment.Yaw = 0;
            feet.Z = -3.4f;
            scene.BeginFrame(false,11.1);
            scene.TrackMovement(feet,camera);
            Draw(camera);
            if (mode == InteractionMode.WaterRipple)
                Check(p.Burst == null && p.RippleBorn == scene.Time, "water contact");
            else
                Check(p.Burst != null && p.Burst.IsCrystal == (mode == InteractionMode.Crystal) &&
                      p.Burst.IsMeteor == (mode == InteractionMode.Meteor), "burst kind " + mode);
            scene.BeginFrame(false,11.28);
            scene.BeginFrame(true,11.29);
            var vertices = Draw(camera);
            Check(vertices.Length > 0, "visible impact " + mode);
            Draw(Camera(p.Center+Vector3.UnitZ*1.6f));
            var frame = PoseAnchor.Resolve(PoseAnchorKind.Camera,camera,default,4,c.Elevation);
            byte[] code = Encoding.UTF8.GetBytes(SceneShare.Encode(scene.CaptureScene(frame)));
            Check(scene.ImportScene(code,frame) && scene.Frozen && scene.Planes.Single().Pattern == p.Pattern &&
                scene.Planes.Single().Recipe?.Seed == p.Recipe?.Seed, "WLS1 pattern collision replay");
            Check(Draw(camera).Length == vertices.Length, "frozen replay geometry " + mode);
            scene.Clear();
            // Start the next independent timeline with a fresh scene, retaining the hot cache.
            scene = new WorldScene(cache,c);
        }
        cache.Clear();
        Check(uploads > 0 && released == uploads, "all uploaded wrap owners released after burst unpin");
        Console.WriteLine("PASS  Pattern GPU upload fallback, actual ImGui near clipping, dust/crystal/ripple/meteor collisions, WLS1 replay and texture disposal");
    }
}
