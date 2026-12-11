using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class Release022
{
    private static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException(label);
    }

    internal static CameraFrame Camera(Vector3 eye)
    {
        var view = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 16f/9, 0.1f, 150);
        return new(eye, -Vector3.UnitZ, view * projection, new(640,360), new(640,360));
    }

    internal static unsafe void Run()
    {
        Compatibility();
        Anchors();
        WindowFrames();
        ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1280,720);
            io.Fonts.AddFontDefault();
            Check(io.Fonts.Build(), "headless atlas");
            ImGui.NewFrame();
            var list = ImGui.GetBackgroundDrawList();
            Brushes(list);
            Crystals(list);
            Release025.Run(list);
            Release026.Run(list);
            MeteorTests.Run(list);
            AdaptiveWorldTests.Run(list);
            ImGui.EndFrame();
        }
        finally { ImGui.DestroyContext(); }
    }

    private static void Compatibility()
    {
        Check(new Configuration() is { UseLrclib:true, UseNetEase:false }, "preserve existing source defaults");
        for (int version = 0; version <= 9; version++)
        foreach (string wireMode in new[] { "5", "\"WakeTrail\"" })
        {
            var c = JsonConvert.DeserializeObject<Configuration>($"{{\"Version\":{version},\"Placement\":{wireMode},\"HideInDuty\":false}}")!;
            Check(c.Migrate(), "persist legacy roadside placement");
            Check(c.Version == Math.Max(version,Configuration.CurrentVersion) && !c.Migrate() && c.HideInCutscene && !c.HideInCombat &&
                !c.HideInDuty && c.OccludeByGameWindows && c.Placement == SpawnMode.TrailPath &&
                c.WorldAnchor == WorldAnchorMode.World, "legacy defaults and future config version");
        }
        var corrupt = new Configuration { Placement = (SpawnMode)99, WorldAnchor = (WorldAnchorMode)(-1),
            Distance = float.PositiveInfinity, Elevation = -5, ShatterStrength = float.NaN,
            Dynamics = new() { Interaction = (InteractionMode)91, Shape = (ParticleShape)93 } };
        corrupt.CustomPresets.Add(new("saved",VisualStyle.Capture(corrupt)));
        Check(corrupt.Migrate() && !corrupt.Migrate() && corrupt.WorldAnchor == WorldAnchorMode.World &&
            corrupt.Placement == SpawnMode.ForwardFan && corrupt.ApplyPreset("saved") &&
            corrupt.Dynamics is { Shape: ParticleShape.SoftDot, Interaction: InteractionMode.None } &&
            corrupt.Distance==14 && corrupt.Elevation==0.2f && corrupt.ShatterStrength==1, "invalid config fallbacks");

        // These four codes were emitted from the unmodified baseline binary.
        using var resource = typeof(Release022).Assembly.GetManifestResourceStream("WorldLyrics.LegacyShares.txt");
        using var reader = new StreamReader(resource!);
        byte[] Next() => Encoding.UTF8.GetBytes(reader.ReadLine()!);
        var config = new Configuration { Placement = SpawnMode.WakeTrail, WorldAnchor = WorldAnchorMode.Stage, HideInCombat = true };
        config.Migrate();
        Check(StyleShare.TryImport(Next(),config,out _) && config.Placement == SpawnMode.TrailPath &&
            config.Dynamics.Interaction == InteractionMode.Shatter, "baseline WL1 on migrated roadside mode");
        Check(StyleShare.TryImport(Next(),config,out _) && config.Dynamics.Shape == ParticleShape.CustomPng &&
            config.Dynamics.Interaction == InteractionMode.WaterRipple && config.Dynamics.ParticleTexture == "old.png" &&
            config.Placement == SpawnMode.TrailPath && config.EffectiveAnchor == WorldAnchorMode.World, "baseline WL2 on migrated roadside mode");
        var scene = new WorldScene(null!,config);
        var camera = Camera(Vector3.Zero);
        var frame = PoseAnchor.Resolve(PoseAnchorKind.Camera,camera,default,14,1.38f);
        Check(scene.ImportPortrait(Next(),camera,default) && scene.Planes.Single().Text == "旧版星光", "baseline WLP1");
        Check(scene.ImportScene(Next(),frame) && scene.Planes.Single().Recipe is { Seed:42, MirrorUv:false } &&
            config.WorldAnchor == WorldAnchorMode.Stage && config.HideInCombat, "baseline WLS1");
        foreach (var shape in PatternCard.Geometry)
        {
            config.Dynamics = config.Dynamics with { Shape = shape, Interaction = InteractionMode.Crystal };
            string code = StyleShare.Export(config);
            var dest = new Configuration();
            Check(StyleShare.TryImport(Encoding.UTF8.GetBytes(code),dest,out _) && dest.Dynamics == config.Dynamics, "WL2 new enums");
            foreach (string key in new[] {"Shape","Interaction"})
            {
                var json = JsonNode.Parse(code[4..])!;
                json["Dynamics"]![key] = 99;
                Check(!StyleShare.TryImport(Encoding.UTF8.GetBytes("WL2:"+json),dest,out _) &&
                    StyleShare.Export(dest) == code, "reject illegal enum atomically");
            }
            Check(!StyleShare.TryImport(Encoding.UTF8.GetBytes(code+new string(' ',StyleShare.MaxBytes)),dest,out _) &&
                StyleShare.Export(dest) == code, "raw UTF-8 cap");
        }
        for (int bits = 0; bits < 8; bits++)
        {
            config.HideInDuty = (bits & 1) != 0;
            config.HideInCutscene = (bits & 2) != 0;
            config.HideInCombat = (bits & 4) != 0;
            for (int state = 0; state < 8; state++)
            {
                bool Allowed(bool gpose) => config.AllowsScene(gpose,(state&1)!=0,(state&2)!=0,(state&4)!=0);
                config.EnableGPose = true;
                Check(Allowed(false) == ((state & bits) == 0) && Allowed(true), "visibility combinations");
                config.EnableGPose = false;
                Check(!Allowed(true), "disabled GPose");
            }
        }
        Console.WriteLine("PASS  v0-v9 WakeTrail migration by name and number, four baseline share codes, WL2 enums, atomic rejection and scene visibility");
    }

    private static void Anchors()
    {
        var config = new Configuration { Distance=8, MaxPlanes=16, Placement=SpawnMode.OverheadRing };
        var scene = new WorldScene(null!,config);
        var feet = new Vector3(0,0,-10);
        var camera = Camera(new(0,2,1));
        void Spawn() => scene.Spawn("World",feet,0,camera,false);
        scene.BeginFrame(false,10);
        var slots = new List<Vector3>();
        for (int i = 0; i < 8; i++)
        {
            Spawn();
            var delta = scene.Planes[^1].Center-feet;
            Check(delta.Y >= 0.85f && new Vector2(delta.X,delta.Z).Length() is > 1 and < 3, "overhead radius");
            slots.Add(delta);
        }
        Check(slots.Distinct().Count()==8 && slots.Sum(v=>v.X) is > -0.01f and < 0.01f, "eight ring bearings");
        camera = Camera(feet+new Vector3(0,2,0));
        Spawn();
        Check(PerspectivePlane.LensFade(camera.Clip(scene.Planes[^1].Center).Z) == 1, "near ring clearance");

        config.WorldAnchor = WorldAnchorMode.Stage;
        config.Placement = SpawnMode.CameraFront;
        scene.UpdateStageContext(10,feet);
        scene.LockStage();
        Spawn();
        var fixedCenter = scene.Planes[^1].Center;
        feet += 20*Vector3.UnitX;
        scene.UpdateStageContext(10,feet);
        Spawn();
        Check(scene.Planes[^1].Center == fixedCenter, "stage stays locked");
        scene.UpdateStageContext(11,feet);
        Spawn();
        Check(scene.StagePosition == null && scene.Planes[^1].Center == fixedCenter+20*Vector3.UnitX, "cross-zone fallback");
        scene.LockStage();
        scene.UpdateStageContext(11,new(float.NaN,0,0));
        Check(!scene.CanLockStage && scene.StagePosition == null, "invalid coordinates clear stage");
        scene.UpdateStageContext(11,feet);
        scene.LockStage();
        scene.ClearStage();
        Check(scene.StagePosition == null && scene.CanLockStage, "manual stage clear");

        scene.Clear();
        config.WorldAnchor = WorldAnchorMode.Elastic;
        scene.TrackMovement(feet,camera);
        Spawn();
        var follow = scene.Planes[^1];
        var start = follow.Center;
        feet += 3*Vector3.UnitX;
        scene.BeginFrame(false,10.1);
        scene.TrackMovement(feet,camera);
        Check(follow.Center.X > start.X && follow.Center.X < start.X+3, "elastic partial step");
        for (int i=1;i<=90;i++) { scene.BeginFrame(false,10.1+i/60d); scene.TrackMovement(feet,camera); }
        Check(Vector3.Distance(follow.Center,start+3*Vector3.UnitX)<0.005f, "spring convergence");
        camera = Camera(follow.Center);
        scene.BeginFrame(false,11.62);
        scene.TrackMovement(feet,camera);
        Check(PerspectivePlane.LensFade(camera.Clip(follow.Center).Z)==1, "follow lens clearance");
        var frozen = follow.Center;
        scene.BeginFrame(true,12);
        scene.TrackMovement(feet+2*Vector3.UnitZ,camera);
        Check(follow.Center == frozen, "frozen anchor");
        scene.BeginFrame(false,15);
        scene.Clear();
        camera = Camera(feet + new Vector3(0, 2, 16));
        foreach (var trail in new[] {SpawnMode.TrailPath,SpawnMode.WakeTrail})
        {
            config.Placement = trail;
            int previousCount = scene.Planes.Count;
            Spawn();
            Check(scene.Planes.Count == previousCount + 1, "visible roadside anchor created");
            var p = scene.Planes[^1];
            var original = p.Center;
            feet += Vector3.UnitX;
            scene.TrackMovement(feet,camera);
            Check(!p.LivePlacement && p.Center == original && config.EffectiveAnchor == WorldAnchorMode.World, "fixed trail");
        }
        Console.WriteLine("PASS  Eight overhead slots, stage lock/clear/territory, damped follow, lens clearance and fixed trails");
    }

    private static unsafe void WindowFrames()
    {
        AtkComponentNode frame = default;
        AtkComponentBase component = default;
        Check(!GameWindowMask.HasVisibleFrame(null), "absent WindowNode");
        frame.NodeFlags = NodeFlags.Visible;
        frame.Color.A = 255;
        frame.Width = 300;
        frame.Height = 200;
        Check(!GameWindowMask.HasVisibleFrame(&frame), "empty HUD box");
        frame.Component = &component;
        Check(GameWindowMask.HasVisibleFrame(&frame), "visible window");
        frame.Color.A = 0;
        Check(!GameWindowMask.HasVisibleFrame(&frame), "transparent window");
        frame.Color.A = 255;
        frame.NodeFlags = 0;
        Check(!GameWindowMask.HasVisibleFrame(&frame), "hidden window");
        var screen = new ScreenRect(new(100,200),new(1100,900));
        AtkUnitBase unit = default;
        AtkResNode root = default;
        root.NodeFlags = frame.NodeFlags = NodeFlags.Visible;
        root.Color.A = unit.Alpha = 255;
        unit.RootNode = &root;
        unit.Name[0] = (byte)'A';
        unit.IsVisible = true;
        unit.Flags1A1 = 1;
        unit.WindowCollisionNode = (AtkCollisionNode*)1;
        Check(!GameWindowMask.TryWindow(&unit,screen,out _), "collision-only HUD ignored");
        unit.WindowNode = &frame;
        var child = &root;
        component.UldManager.NodeList = &child;
        component.UldManager.NodeListCount = 1;
        frame.Transform.M11 = frame.Transform.M22 = 1.5f;
        frame.ScreenX = 20;
        frame.ScreenY = 40;
        Check(GameWindowMask.TryWindow(&unit, screen, out var area) &&
            area == new ScreenRect(new(121,241),new(569,539)), "scaled window within viewport");
        unit.RootNode = (AtkResNode*)1;
        Check(!GameWindowMask.TryWindow(&unit,screen,out _) &&
            !GameWindowMask.TryWindow((AtkUnitBase*)1,screen,out _), "unreadable pointers during teardown");
        Console.WriteLine("PASS  Visible scaled frames, empty and transparent HUD boxes, collision-only layers and teardown pointers");
    }

    private static void Brushes(ImDrawListPtr list)
    {
        var outlines = new HashSet<string>();
        var ink = new Ink(new Configuration());
        foreach (var shape in PatternCard.Geometry)
        {
            var style = new DynamicStyle { Shape=shape, ParticleColor=Vector3.UnitX, ParticleSize=2, FollowGlow=false };
            var brush = ParticleBrush.Resolve(style,ink,null);
            int start = list.VtxBuffer.Size;
            brush.Draw(list,new(100,100),3,1);
            var points = new List<Vector2>();
            for (int i=start; i<list.VtxBuffer.Size; i++) points.Add(list.VtxBuffer[i].Pos);
            Check(points.Count>30 && points.All(p=>float.IsFinite(p.LengthSquared())) && brush.Texture==null && brush.Shape == shape &&
                brush.Color==Vector3.UnitX && brush.Scale==2 && outlines.Add(string.Join("|",points)), "distinct native geometry "+shape);
            ParticleBrush.Resolve(style,ink,null).Draw(list,new(100,100),1.5f,0.7f);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int n = 0; n < 3; n++)
                ParticleBrush.Resolve(style,ink,null).Draw(list,new(100,100),1.5f,0.7f);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocated == 0, $"managed bytes in {shape} brush after warmup: {allocated}");
        }
        Console.WriteLine("PASS  All 12 native particle brushes are distinct and allocate zero managed bytes per draw");
    }

    public class TextureProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == "get_Handle" ? new ImTextureID(1UL) : null;
    }

    private static void Crystals(ImDrawListPtr list)
    {
        var camera = Camera(Vector3.Zero);
        var mesh = new CrystalMesh();
        var pose = new PlanePose(new(0,0,-1.4f), Vector3.Normalize(new Vector3(1,0,0.65f)), Vector3.UnitY,
            Vector3.Normalize(new Vector3(-0.65f,0,1)));
        mesh.Start(pose,1.6f,0.45f,pose.Center,Vector3.UnitX,1,new Random(97),Vector3.UnitY,0,false);
        Span<PerspectivePlane.Vertex> quad = stackalloc PerspectivePlane.Vertex[4];
        Span<PerspectivePlane.Vertex> clipped = stackalloc PerspectivePlane.Vertex[6];
        float area=0, startY=0, endY=0;
        int crossings=0, fragments=0;
        for (int i=0; i<mesh.Count; i++)
        {
            fragments++;
            mesh.Sample(i,0,camera,quad);
            for (int j=0; j<4; j++)
            {
                var a=quad[j].Uv; var b=quad[(j+1)%4].Uv;
                area += (a.X*b.Y-b.X*a.Y)*0.5f;
                startY += quad[j].Clip.Y;
            }
            for (int step=0;step<=14;step++)
            {
                mesh.Sample(i,step/10f,camera,quad);
                int n=PerspectivePlane.ClipNear(quad,clipped);
                for (int j=0;j<n;j++)
                {
                    var v=clipped[j];
                    if (v.Clip.Z == PerspectivePlane.Near) crossings++;
                    Check(v.Clip.Z>=PerspectivePlane.Near && float.IsFinite(camera.Screen(v.Clip).LengthSquared()) &&
                        v.Uv.X is >= 0 and <= 1 && v.Uv.Y is >= 0 and <= 0.5f, "clipped UV and depth");
                }
            }
            foreach (var v in quad) endY += v.Clip.Y;
        }
        Check(fragments == 10 && Math.Abs(area-0.5f)<0.0001f && crossings>0 && endY<startY,
            "atlas coverage, near crossings and gravity");

        var config = new Configuration { Placement=SpawnMode.CameraFront, Distance=4, Hover=false,
            Dynamics=new() { Interaction=InteractionMode.Crystal, PlaneCurvature=0.2f } };
        var scene = new WorldScene(null!,config);
        scene.BeginFrame(false,10);
        scene.Spawn("晶石",Vector3.Zero,0,camera,false);
        var p=scene.Planes.Single();
        scene.BeginFrame(false,11);
        scene.TrackMovement(new(0,0,-4.8f));
        scene.BeginFrame(false,11.1);
        scene.TrackMovement(new(0,0,-3.6f));
        Check(scene.Animate(p,new(180,56),new(0,0,-3.6f),20,new(0,0,-8)) && p.Recipe is { MirrorUv:true },
            "actual back-face crystal collision");
        p.Recipe = p.Recipe! with { Seed = 97 };
        var frame=new PoseAnchor(Vector3.Zero,Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ);
        var texture=DispatchProxy.Create<IDalamudTextureWrap,TextureProxy>();
        ImDrawVert[] Draw(WorldScene source, CameraFrame view)
        {
            var line=source.Planes.Single();
            if (line.Burst == null) WorldScene.StartBurst(line,new ShatterEffect(),texture,new Ink(config));
            var burst=line.Burst!;
            Check(burst.IsCrystal, "captured crystal recipe");
            int start=list.VtxBuffer.Size;
            var brush=ParticleBrush.Resolve(line.Recipe!.Style.Dynamics,burst.Ink,null);
            burst.DrawCrystal(list,view,(float)(source.Time-line.BurstBorn),1,brush);
            return Enumerable.Range(start,list.VtxBuffer.Size-start).Select(i=>list.VtxBuffer[i]).ToArray();
        }
        foreach (double age in new[] { 0, 0.035, 0.085, 0.21, 0.62, 1.20 })
        {
            double now = 11.1 + age;
            scene.BeginFrame(false,now);
            scene.BeginFrame(true,now);
            var code=Encoding.UTF8.GetBytes(SceneShare.Encode(scene.CaptureScene(frame)));
            var dest=new WorldScene(null!,new());
            dest.BeginFrame(false,30);
            Check(dest.ImportScene(code,frame) && dest.Frozen, "restore crystal scene");
            var original=Draw(scene,camera);
            Check(original.Length>0, "visible collision at " + age);
            dest.BeginFrame(true,200+age);
            // Same two draw passes used on opposite sides of a game window.
            foreach (var rect in new[] { new ScreenRect(new(0,0),new(580,720)), new ScreenRect(new(700,0),new(1280,720)) })
            {
                list.PushClipRect(rect.Min,rect.Max,true);
                try
                {
                    var replay=Draw(dest,camera);
                    Check(original.Length==replay.Length && original.Zip(replay).All(pair=>
                        pair.First.Pos==pair.Second.Pos && pair.First.Col==pair.Second.Col && pair.First.Uv==pair.Second.Uv),
                        "frozen WLS1 vertices per scissor at " + age);
                }
                finally { list.PopClipRect(); }
            }
            scene.BeginFrame(false,now);
        }
        foreach (var view in new[] { Camera(new(0,0,-2.3f)), Camera(new(1,0,-2.2f)), Camera(new(1000,0,-2.2f)) })
            Check(Draw(scene,view).All(v=>PerspectivePlane.SafeScreen(view,v.Pos)), "safe output vertices");
        Check(Draw(scene,Camera(new(0,0,-12))).Length==0, "all shards behind near plane");
        Console.WriteLine("PASS  Glyph atlas coverage, gravity, near clipping and SafeScreen; six frozen WLS1 collision frames match across scissors");
    }
}
