using System.Drawing.Imaging;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class PhaseTwo
{
    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static bool Near(float a, float b) => Math.Abs(a-b) < 0.0001f;
    private static bool Near(Vector3 a, Vector3 b) => Vector3.Distance(a,b) < 0.00015f;
    private static readonly CameraFrame Camera = new(Vector3.Zero, -Vector3.UnitZ, Matrix4x4.Identity, new(512), new(512));
    private static readonly ActorAnchor Actor = new(new(4,5,6), 0.6f);

    internal static void Run()
    {
        EffectsAndStyles();
        Collisions();
        Png();
        Formations();
        Snapshots();
        PortraitTests.Run();
    }

    private static void EffectsAndStyles()
    {
        var d = new DynamicStyle { EntryOffset = new(1,2,3), ExitOffset = new(-1,2,-1), StartScale = 0.5f,
            EndScale = 1.4f, EntryRoll = -15, ExitRoll = 20, PlaneCurvature = -0.69f, EntryFlash = 0.86f, OwnSweepColor = true, RippleSpeed = 6.5f,
            SweepDirection = SweepDirection.CenterOut,
            Shape = ParticleShape.Shard, Drift = ParticleDrift.Orbit, ParticleTexture = "粒子.png", FollowGlow = false,
            ParticleColor = Vector3.UnitZ, SweepColor = Vector3.UnitY, BreathAmplitude = 0.2f, BreathHz = 0.7f };
        foreach (var curve in Enum.GetValues<MotionCurve>())
        {
            d = d with { Curve = curve };
            var start = Motion.Sample(EntryEffect.Custom,d,-1,0);
            var middle = Motion.Sample(EntryEffect.Custom,d,2,-1);
            var end = Motion.Sample(EntryEffect.Custom,d,2,2);
            Assert(Near(start.Offset,d.EntryOffset) && Near(start.Scale,0.5f) && Near(start.Alpha,0) &&
                   Near(middle.Scale,1) && Near(middle.Alpha,1) && Near(middle.Offset,Vector3.Zero) &&
                   Near(end.Offset,d.ExitOffset) && Near(end.Scale,1.4f) && Near(end.Alpha,0) && end.Roll > 0, "motion endpoints "+curve);
            for (int i=0; i<=100; i++)
            {
                var motion = Motion.Sample(EntryEffect.Custom,d,i/100f,0);
                Assert(motion.Alpha is >= 0 and <= 1 && motion.Scale > 0, "bounded overshoot");
            }
        }
        Assert(Near(Motion.Ease(0.5f,MotionCurve.Linear),0.5f) && Near(Motion.Ease(0.5f,MotionCurve.OutCubic),0.875f) &&
               Near(Motion.Ease(0.25f,MotionCurve.EaseInOutSine),0.1464466f) && Motion.Ease(0.6f,MotionCurve.BackOut)>1, "curve profiles");
        Assert(Near(Motion.SweepPeak(0,0.1f,SweepDirection.LeftToRight),-0.1f) &&
               Near(Motion.SweepPeak(1,0.1f,SweepDirection.LeftToRight),1.1f) &&
               Near(Motion.SweepPeak(0,0.1f,SweepDirection.CenterOut),0) &&
               Near(Motion.SweepPeak(1,0.1f,SweepDirection.CenterOut),0.6f), "sweep crest reach");

        float crest = Motion.SweepPeak(0.4f,0.1f,SweepDirection.CenterOut);
        Assert(Near(Motion.SweepWeight(0.5f-crest,crest,0.1f,SweepDirection.CenterOut),1) &&
               Near(Motion.SweepWeight(0.5f+crest,crest,0.1f,SweepDirection.CenterOut),1) &&
               Motion.SweepWeight(0.5f,crest,0.1f,SweepDirection.CenterOut)==0 &&
               Motion.SweepWeight(0.1f,0.1f,0.05f,SweepDirection.LeftToRight)==1 &&
               Motion.SweepWeight(0.9f,0.1f,0.05f,SweepDirection.LeftToRight)==0, "actual sweep weights including mirrored peaks");
        var pose = new PlanePose(Vector3.Zero,Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ);
        Vector3 Point(ParticleDrift drift, float time) => Motion.ParticlePosition(drift,pose,pose.Right,pose.Up,time,0,out _);
        Assert(Point(ParticleDrift.Rise,1).Y>Point(ParticleDrift.Rise,0).Y &&
               Point(ParticleDrift.Fall,1).Y<Point(ParticleDrift.Fall,0).Y &&
               Point(ParticleDrift.Orbit,1)!=Point(ParticleDrift.Orbit,0), "rise, fall and orbit trajectories");
        var limited = (d with { RippleFrequency=99, RippleStrength=-1, EntryRoll=90, EndScale=-10, BreathAmplitude=100,
            SweepWidth=-1, SweepBrightness=5, ParticleSize=88, ParticleSpeed=-1, EntryOffset=new(90,-80,0) }).Checked();
        Assert(limited.RippleFrequency==5 && limited.RippleStrength==0 && limited.EntryRoll==30 && limited.EndScale==0.25f &&
               limited.BreathAmplitude==0.3f && limited.SweepWidth==0.03f && limited.SweepBrightness==2 &&
               limited.ParticleSize==3 && limited.ParticleSpeed==0 && limited.EntryOffset==new Vector3(3,-3,0), "dynamic ranges");

        var c = new Configuration { Dynamics = d, Raster = new() { Rainbow = true, GradientAngle = 125 },
            Shatter = false, EntryEffect = EntryEffect.Custom };
        var dest = new Configuration();
        string code = StyleShare.Export(c);
        Assert(StyleShare.TryImport(Encoding.UTF8.GetBytes(" \t\r\n"+code+"\u3000"),dest,out _) && VisualStyle.Capture(c)==VisualStyle.Capture(dest), "WL2 round trip");
        var old = JsonNode.Parse(code[4..])!.AsObject();
        old["Raster"]!.AsObject().Remove("Rainbow");
        old["Dynamics"]!["IdleRipple"] = true;
        bool ImportOld() => StyleShare.TryImport(Encoding.UTF8.GetBytes("WL2:" + old.ToJsonString()), dest, out _);
        Assert(ImportOld() && !dest.Raster.Rainbow && !dest.Dynamics.IdleRipple && dest.Dynamics == d, "legacy WL2");
        foreach (string key in new[] { "EntryFlash", "PlaneCurvature", "RippleSpeed", "OwnSweepColor" })
            old["Dynamics"]!.AsObject().Remove(key);
        Assert(ImportOld() && !dest.Dynamics.IdleRipple && dest.Dynamics.Shape == ParticleShape.CustomPng, "previous WL2");
        old.Remove("Dynamics");
        old["EntryEffect"] = (int)EntryEffect.SmoothFade;
        Assert(StyleShare.TryImport(Encoding.UTF8.GetBytes("WL1:"+old.ToJsonString()),dest,out _) &&
               !dest.Shatter && dest.Dynamics==new DynamicStyle { Interaction=InteractionMode.None }, "WL1 restores phase-one collision choice");
        var invalidLegacy = old.DeepClone();
        invalidLegacy["Dynamics"] = JsonNode.Parse("{}");
        Assert(!StyleShare.TryImport(Encoding.UTF8.GetBytes("WL1:"+invalidLegacy.ToJsonString()),dest,out _), "WL1 rejects extra fields");
        Assert(!StyleShare.TryImport(Encoding.UTF8.GetBytes("WL2:"+old.ToJsonString()),dest,out _), "new schema remains strict");
        Assert(c.SavePreset("motion") && c.ApplyPreset("海盐奶霜狼") && c.ApplyPreset("motion") && c.Dynamics==d, "saved preset dynamics");
        Console.WriteLine("PASS  Motion curves, sweep crests, parameter limits, WL1/WL2 styles and presets");
    }

    private static void Collisions()
    {
        var config = new Configuration { Hover=false, Dynamics=new() { Interaction=InteractionMode.WaterRipple } };
        var scene = new WorldScene(null!,config);
        scene.BeginFrame(false,10);
        var p = new WorldScene.Plane("line",Vector3.UnitY,Vector3.UnitZ,Vector3.UnitX,9,9,false,0);
        var glyph = new Vector2(180,56);
        scene.TrackMovement(new(0,0,-1));
        scene.BeginFrame(false,10.1);
        scene.TrackMovement(new(0,0,1));
        Assert(!scene.Animate(p,glyph,new(0,0,1),20) && p.RippleBorn==scene.Time && p.Wave.Sample(0.5f,0.5f)==default, "contact starts continuous ripple");
        float width = p.HalfWidth;
        scene.BeginFrame(false,10.35);
        scene.TrackMovement(new(0,0,1));
        scene.Animate(p,glyph,new(0,0,1),20);
        var field = p.Wave;
        var at = field.Sample(field.Contact.X+0.7f/field.Size.X,field.Contact.Y);
        var radial = field.Sample(field.Contact.X,field.Contact.Y+0.7f/field.Size.Y);
        Assert(at.Ring>0.1f && Near(at.Depth,radial.Depth) && Near(at.Ring,radial.Ring) && p.HalfWidth==width, "radial wave in world units");
        scene.BeginFrame(true,11);
        scene.BeginFrame(true,70);
        scene.Animate(p,glyph,Vector3.Zero,20);
        Assert(p.Wave==field && p.HalfWidth==width, "frozen collision state and size");
        scene.BeginFrame(false,71);
        scene.Animate(p,glyph,new(0,0,1),20);
        Assert(p.Wave==field, "continuous first thaw frame");
        scene.BeginFrame(false,73);
        scene.Animate(p,glyph,new(0,0,1),20);
        Assert(!p.Wave.Active && p.Recipe==null && p.HalfWidth==width, "wave settles on intact plane");
        var resting = field with { Impact=false };
        Assert(!resting.Active && resting.Sample(0.2f,0.3f)==default, "flat resting mesh");

        config.Dynamics = new() { Interaction=InteractionMode.Shatter };
        scene.TrackMovement(new(0,0,-1));
        scene.BeginFrame(false,73.1);
        scene.TrackMovement(new(0,0,1));
        Assert(scene.Animate(p,glyph,new(0,0,1),20) && p.Recipe!=null, "shatter on same collision path");
        var burst = new ShatterEffect();
        WorldScene.StartBurst(p,burst,null!,new Ink(config));
        var initial = burst.Body(0,out float expand,out float alpha,out _);
        Assert(Near(initial.Center,p.Pose.Center) && expand==1 && Near(burst.HalfWidth,width) && alpha==p.Alpha, "shatter inherits exact size and pose");
        scene.BeginFrame(false,73.3);
        float age = (float)(scene.Time-burst.Born);
        var dust = burst.DustPosition(12,age);
        var body = burst.Body(age,out expand,out alpha,out _);
        Assert(expand>1 && alpha<p.Alpha && burst.DustPosition(12,0)!=dust && body!=initial, "shatter evolves");
        scene.BeginFrame(true,74);
        scene.BeginFrame(true,184);
        Assert(burst.DustPosition(12,(float)(scene.Time-burst.Born))==dust && burst.Body((float)(scene.Time-burst.Born),out _,out _,out _)==body, "shatter freeze");
        scene.BeginFrame(false,200);
        Assert(burst.DustPosition(12,(float)(scene.Time-burst.Born))==dust, "shatter thaw continuity");
        Assert(PerspectivePlane.Near==1.30f && PerspectivePlane.LensFade(1.3f)==0 &&
               PerspectivePlane.LensFade(2)>0 && PerspectivePlane.LensFade(3)==1, "lens fade boundary");
        Span<PerspectivePlane.Vertex> clipped = stackalloc PerspectivePlane.Vertex[5];
        int count = PerspectivePlane.ClipNear([new(new(0,0,1),new(0,0)),new(new(1,0,2),new(1,0)),new(new(1,1,2),new(1,1))],clipped);
        Assert(count==4 && clipped[..count].ToArray().All(v=>v.Clip.Z>=1.3f), "deformed triangle near clipping");
        Console.WriteLine("PASS  Swept contact, radial displacement, resting mesh, shatter body/dust, freeze/thaw and lens clipping");
    }

    private static void Png()
    {
        var temp = Directory.CreateTempSubdirectory("WorldLyrics-particles-");
        try
        {
            int uploads=0, disposals=0;
            bool correctPixels=false;
            using var catalog = new ParticleCatalog(temp.FullName,(w,h,data) =>
            {
                uploads++;
                correctPixels=w==128 && h==1 && data.AsSpan(0,4).SequenceEqual(new byte[]{79,123,201,128});
                var wrap=System.Reflection.DispatchProxy.Create<Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap, TestTexture>();
                ((TestTexture)(object)wrap).OnDispose=()=>disposals++;
                return wrap;
            });
            catalog.Refresh();
            string dir = catalog.DirectoryPath;
            string good = Path.Combine(dir,"spark.PNG");
            using (var bmp = new Bitmap(128,1))
            {
                bmp.SetPixel(0,0,Color.FromArgb(128,79,123,201));
                bmp.Save(good,ImageFormat.Png);
            }
            using (var bmp = new Bitmap(129,1)) bmp.Save(Path.Combine(dir,"wide.png"),ImageFormat.Png);
            using (var bmp = new Bitmap(1,129)) bmp.Save(Path.Combine(dir,"tall.png"),ImageFormat.Png);
            using (var file=File.Create(Path.Combine(dir,"huge.png"))) file.SetLength(ParticleCatalog.MaxBytes+1);
            byte[] broken=File.ReadAllBytes(good);
            broken[^1] ^= 1;
            File.WriteAllBytes(Path.Combine(dir,"crc.png"),broken);
            File.WriteAllBytes(Path.Combine(dir,"bad.png"),[0,1,2,3]);
            File.Copy(good,Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"nested")).FullName,"hidden.png"));
            catalog.Refresh();
            Assert(catalog.Names.SequenceEqual(["spark.PNG"]) && catalog.Get("bad.png")==null &&
                   catalog.Get("../spark.PNG")==null && uploads==0, "reject nested, oversize, damaged files");
            catalog.Get("spark.PNG");
            catalog.Get("spark.PNG");
            Assert(uploads==1 && correctPixels && catalog.Get("spark.PNG")!=null, "RGBA and one upload per refresh");
            var ink = new Ink(new Configuration());
            var dust = new DynamicStyle { Shape = ParticleShape.CustomPng, ParticleTexture = "spark.PNG",
                FollowGlow = false, ParticleColor = Vector3.UnitY, ParticleSize = 2.5f };
            var brush = ParticleBrush.Resolve(dust, ink, catalog);
            Assert(brush.Texture == catalog.Get("spark.PNG") && brush.Shape == ParticleShape.CustomPng &&
                brush.Color == Vector3.UnitY && brush.Halo == brush.Color && brush.Scale == 2.5f, "custom PNG and tint");
            Assert(ParticleBrush.Resolve(dust with { ParticleTexture="crc.png" }, ink, catalog) is
                { Texture:null, Shape:ParticleShape.SoftDot }, "geometric fallback for damaged PNG");
            foreach (var shape in Enum.GetValues<ParticleShape>().Where(s => s != ParticleShape.CustomPng))
            {
                brush = ParticleBrush.Resolve(dust with { Shape=shape, FollowGlow=true }, ink, catalog);
                Assert(brush.Shape == shape && brush.Color == ink.Face && brush.Halo == ink.Halo &&
                    brush.Texture == null, "shared star/dust brush " + shape);
            }
            Assert(ParticleBrush.BaseRadius(14,540) == 3 && ParticleBrush.BaseRadius(75,540) >= 1.6f, "distance visibility");
            for (int i=0; i<ParticleCatalog.Limit+3; i++) File.Copy(good,Path.Combine(dir,$"{i}.png"));
            catalog.Refresh();
            Assert(catalog.Names.Count()==ParticleCatalog.Limit && disposals==1, "bounded PNG cache, old texture disposed on refresh");
            Assert(catalog.Get(catalog.Names.First())!=null, "upload after refresh");
            catalog.Dispose();
            Assert(disposals==2 && !catalog.Names.Any(),"release remaining wraps at unload");
            // Exercise the directory-handle reparse check with an unprivileged Windows junction.
            string linked = Directory.CreateDirectory(Path.Combine(temp.FullName,"linked")).FullName;
            var linkPath = Path.Combine(linked,"particles");
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
                { UseShellExecute=false, CreateNoWindow=true };
            psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive"); psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:WL_TEST_LINK -Target $env:WL_TEST_TARGET | Out-Null");
            psi.Environment["WL_TEST_LINK"]=linkPath; psi.Environment["WL_TEST_TARGET"]=dir;
            using var process=System.Diagnostics.Process.Start(psi)!;
            process.WaitForExit();
            Assert(process.ExitCode==0,"create junction fixture");
            try
            {
                using var throughLink = new ParticleCatalog(linked);
                throughLink.Refresh();
                Assert(!throughLink.Names.Any() && throughLink.Status.Contains("不可用"), "skip linked particles directory");
            }
            finally { Directory.Delete(linkPath); }
            Console.WriteLine("PASS  Transparent PNG pixels, size and CRC limits, bad-file fallback, top-level cache cap, linked directory");
        }
        finally { temp.Delete(true); }
    }

    public class TestTexture : System.Reflection.DispatchProxy
    {
        internal Action? OnDispose;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Dispose") OnDispose?.Invoke();
            return null;
        }
    }

    private static void Formations()
    {
        var frame = PoseAnchor.Resolve(PoseAnchorKind.Player,Camera,Actor,14,1.4f);
        var camera = PoseAnchor.Resolve(PoseAnchorKind.Camera,Camera,Actor,14,1.4f);
        Assert(Near(camera.Origin,Camera.Eye+14*Camera.Forward), "camera front anchor");
        var config=new Configuration();
        var scene=new WorldScene(null!,config);
        scene.BeginFrame(true,50);
        foreach(var mode in Enum.GetValues<PoseFormation>())
        foreach(int n in new[]{1,5,16,17})
        {
            scene.Clear();
            config.Formation=mode;
            scene.SpawnPortrait(string.Join("\n\n",Enumerable.Range(0,n)),Camera,frame);
            var lines=scene.Planes;
            int count=mode==PoseFormation.Multiline ? 1 : Math.Min(n,16);
            Assert(lines.Count==count && lines.All(p=>Near(p.Normal.Length(),1) && Near(Vector3.Dot(p.Right,p.Normal),0) &&
                   p.WidthLimit>0 && p.HeightLimit>0), "formation capacity, extents and orthogonal axes "+mode);
            if(mode==PoseFormation.Multiline)
            {
                Assert(Near(lines[0].Center, frame.Origin + 2.25f*frame.Forward + 0.45f*frame.Up), "multiline player clearance");
                continue;
            }
            Assert(string.Join("\n",lines.Select(p=>p.Text)) == string.Join("\n",Enumerable.Range(0,n)), "formation line order");
            var pts=lines.Select(p=>frame.ToLocal(p.Center-frame.Origin)).ToArray();
            if(mode==PoseFormation.Ring360)
            {
                for(int i=0;i<count;i++)
                {
                    Assert(Near(pts[i].Length(),pts[0].Length()) && Near(pts[i].Y,0) &&
                           Near(Vector3.Dot(Vector3.Normalize(pts[i]),Vector3.Normalize(pts[(i+1)%count])), MathF.Cos(MathF.Tau/count)), "uniform full circle");
                    Assert(Near(lines[i].Normal,Vector3.Normalize(frame.Origin-lines[i].Center)), "ring faces anchor");
                }
            }
            if(mode==PoseFormation.TwinWings || mode==PoseFormation.VerticalFlanks)
            {
                for(int i=0;i+1<count;i+=2)
                {
                    Assert(pts[i].X<0 && Near(pts[i].X,-pts[i+1].X), "paired wings");
                    if(mode==PoseFormation.TwinWings) Assert(Near(pts[i].Y,pts[i+1].Y) && Near(pts[i].Z,pts[i+1].Z),"symmetric heights and depths");
                    else Assert(pts[i].Y<pts[i+1].Y && (i==0 || pts[i].Y<pts[i-2].Y), "staggered vertical columns");
                }
                if(count%2==1) Assert(mode==PoseFormation.VerticalFlanks ? Math.Abs(pts[^1].X)>0.1f : Near(pts[^1],Vector3.Zero),
                    "odd flank leaves the subject clear");
            }
        }
        config.Formation = PoseFormation.Multiline;
        foreach (var basis in new[] { frame, camera })
        {
            scene.Clear();
            scene.SpawnSelected([new("first"), new("second")], Camera, basis);
            var expected = basis == frame ? frame.MultilineOrigin : camera.Origin;
            Assert(Near(scene.Planes.Single().Center, expected) && scene.Rearrange(Camera, basis)==1 &&
                Near(scene.Planes.Single().Center, expected), "selected multiline and reflow use resolved anchor");
        }
        Console.WriteLine("PASS  Camera/player anchors, multiline clearance, seven formations at 1/5/16/17 lines");
    }

    private static byte[] Pack(byte[] json)
    {
        using var output=new MemoryStream();
        using(var zip=new BrotliStream(output,CompressionLevel.Optimal,true)) zip.Write(json);
        return Encoding.ASCII.GetBytes(SceneShare.Prefix+Convert.ToBase64String(output.ToArray()));
    }

    private static void Snapshots()
    {
        var config=new Configuration { Formation=PoseFormation.TwinWings, EntryEffect=EntryEffect.Custom,
            Raster=new() { Rainbow=true }, Dynamics=new() { Interaction=InteractionMode.WaterRipple, ParticleTexture="spark.png" } };
        var scene=new WorldScene(null!,config);
        scene.BeginFrame(true,12);
        var frame=PoseAnchor.Resolve(PoseAnchorKind.Camera,Camera,Actor,8,1.4f);
        var other=PoseAnchor.Resolve(PoseAnchorKind.Player,Camera,Actor,14,1.4f);
        scene.SpawnPortrait("星光\n🐺 Moon\nLast",Camera,frame);
        var line=scene.Planes[0];
        line.Adjustment=new(){ Side=2, Height=-0.4f, Forward=1, Yaw=15, Pitch=8, Scale=1.7f, Opacity=0.43f };
        line.RippleBorn=scene.Time-0.6;
        line.RippleContact=new(0.3f,0.7f);
        line.SweepDuration=13;
        line.PlaybackElapsed=5.4;
        var next=scene.Planes[1];
        next.BurstBorn=scene.Time-0.24;
        next.Recipe=new(new(0.1f,0.2f,0),-Vector3.UnitZ,Vector3.UnitX,new(2,0,1),Vector3.Zero,2,0.5f,0.7f,1.2f,118, VisualStyle.Capture(config));
        var snapshot=scene.CaptureScene(frame);
        var code=Encoding.ASCII.GetBytes(SceneShare.Encode(snapshot));
        Assert(code.Length<SceneShare.MaxCode && SceneShare.TryDecode(code,out _),"bounded roundtrip");
        var destConfig=new Configuration { OffsetMs=123, MaxPlanes=1 };
        var dest=new WorldScene(null!,destConfig);
        dest.BeginFrame(false,200);
        Assert(dest.ImportScene(code,other) && dest.Frozen && dest.Planes.Count==3 && destConfig.OffsetMs==123 &&
               destConfig.MaxPlanes==1 && VisualStyle.Capture(destConfig)==snapshot.Style,"atomic import and freeze");
        var saved=dest.CaptureScene(other);
        for(int i=0;i<snapshot.Lines.Length;i++)
        {
            var a=snapshot.Lines[i]; var b=saved.Lines[i];
            Assert(a.Text==b.Text && Near(a.Center,b.Center) && Near(a.Right,b.Right) && Near(a.Normal,b.Normal) && Near(a.Vertical,b.Vertical) &&
                   Near(a.Width,b.Width) && a.Height==b.Height && a.Seed==b.Seed && Near(a.Age,b.Age) && Near(a.SweepTime,b.SweepTime) &&
                   JsonSerializer.Serialize(a.Adjustment)==JsonSerializer.Serialize(b.Adjustment) && a.Contact==b.Contact && a.RippleAge==b.RippleAge &&
                   a.BurstAge==b.BurstAge && a.Burst==b.Burst,"frozen round trip all plane fields");
        }
        var burst1=new ShatterEffect(); var burst2=new ShatterEffect();
        WorldScene.StartBurst(next,burst1,null!,new Ink(config));
        WorldScene.StartBurst(dest.Planes[1],burst2,null!,new Ink(destConfig));
        for(int i=0;i<52;i++)
            Assert(Near(frame.ToLocal(burst1.DustPosition(i,0.24f)-frame.Origin),
                        other.ToLocal(burst2.DustPosition(i,0.24f)-other.Origin)), "deterministic shatter restored");
        // These headless effects own no cache pins.
        next.Burst=null; dest.Planes[1].Burst=null;
        var before=SceneShare.Encode(saved);
        var json=JsonSerializer.SerializeToNode(snapshot,StyleShare.Options)!;
        var legacy = json.DeepClone();
        JsonNode[] styles = [legacy["Style"]!, legacy["Lines"]![1]!["Burst"]!["Style"]!];
        foreach (var style in styles)
        {
            style["Raster"]!.AsObject().Remove("Rainbow");
            style["Dynamics"]!["IdleRipple"] = true;
        }
        bool ReadsLegacy() => SceneShare.TryDecode(Pack(Encoding.UTF8.GetBytes(legacy.ToJsonString())), out var old) &&
            old!.Style is { Raster.Rainbow:false, Dynamics.IdleRipple:false } &&
            old.Lines[1].Burst!.Style is { Raster.Rainbow:false, Dynamics.IdleRipple:false };
        Assert(ReadsLegacy(), "legacy WLS1 with active idle flags in both styles");
        foreach (var style in styles)
        foreach (string key in new[] { "EntryFlash", "PlaneCurvature", "RippleSpeed", "OwnSweepColor" })
            style["Dynamics"]!.AsObject().Remove(key);
        Assert(ReadsLegacy(), "previous WLS1 schema");
        void Reject(byte[] input)
        {
            Assert(!dest.ImportScene(input,other) && dest.Frozen && SceneShare.Encode(dest.CaptureScene(other))==before &&
                   VisualStyle.Capture(destConfig)==snapshot.Style, "invalid input changed scene/style");
        }
        void Bad(Action<JsonNode> edit)
        {
            var copy=json.DeepClone();
            edit(copy);
            Reject(Pack(Encoding.UTF8.GetBytes(copy.ToJsonString())));
        }
        Reject(new byte[SceneShare.MaxCode+1]);
        Reject("WLS9:abc"u8.ToArray()); Reject(code[..^8]);
        Reject(Pack(new byte[SceneShare.MaxJson+1]));
        Bad(j=>j["Style"]!["EntryEffect"]=5);
        Bad(j=>j["Lines"]![1]!["Burst"]!["Style"]!["EntryEffect"]=-1);
        Bad(j=>j["Lines"]![0]!["Center"]!["X"]=257);
        Bad(j=>j["Lines"]![0]!["Normal"]!["X"]="NaN");
        Bad(j=>j["Lines"]![0]!["Right"]=j["Lines"]![0]!["Normal"]!.DeepClone());
        Bad(j=>j["Lines"]![0]!["Text"]=new string('x',2049));
        Bad(j=>j["Lines"]![0]!["Adjustment"]!["Scale"]=null);
        Bad(j=>{var a=j["Lines"]!.AsArray(); while(a.Count<17) a.Add(a[0]!.DeepClone());});
        var raw=json.ToJsonString().Replace("\"Scale\":1.7","\"Scale\":NaN",StringComparison.Ordinal);
        Assert(raw!=json.ToJsonString(),"nonfinite fixture");
        Reject(Pack(Encoding.UTF8.GetBytes(raw)));
        Reject(Pack(Encoding.UTF8.GetBytes(raw.Replace("NaN","1e9999"))));
        json["Lines"]![0]!["Adjustment"]!["Pitch"]=150;
        json["Lines"]![0]!["Adjustment"]!["Scale"]=-12;
        Assert(dest.ImportScene(Pack(Encoding.UTF8.GetBytes(json.ToJsonString())),other) &&
               dest.Planes[0].Adjustment.Pitch==45 && dest.Planes[0].Adjustment.Scale==0.4f,"clamped adjustment bounds");

        var bilingual = new WorldScene(null!,config);
        bilingual.BeginFrame(false,9);
        bilingual.Spawn("original",Actor.Position,Actor.Yaw,Camera,false,12,true,"译文");
        bilingual.UpdateLyric(3,false);
        bilingual.BeginFrame(true,10);
        var active = bilingual.CaptureScene(frame);
        Assert(active.Lines[0].ExitIn==null && active.Lines[0].Translation=="译文","live lyric snapshot");
        Assert(dest.ImportScene(Encoding.ASCII.GetBytes(SceneShare.Encode(active)),other) &&
               dest.CaptureScene(other).Lines[0] is { ExitIn:null, Translation:"译文", SweepTime:3 }, "open ended frozen sweep remains exact");
        Console.WriteLine("PASS  Frozen snapshot replay at different anchors, deterministic dust; code, count, text, inflation, NaN and coordinate limits");
    }
}
