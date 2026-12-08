using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Bindings.ImGui;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class PortraitTests
{
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    internal static void Run()
    {
        Split();
        Mesh();
        SweepDrawList();
        SnapshotAndReflow();
    }

    private static void Split()
    {
        const string cluster = "👨‍👩‍👧‍👦";
        foreach (string input in new[] { "星光落在前路", "あいうえお", "one two  three", "e\u0301" + cluster + "🐺" })
        {
            var blocks = PortraitLayout.Split(input, PoseFormation.Ring360, PoseSplit.Auto, 16);
            int n = input.Contains(' ') ? 3 : StringInfo.ParseCombiningCharacters(input).Length;
            Check(blocks.Length == n && string.Concat(blocks.Select(b => b.Text)) == input, "auto split " + input);
        }
        string longLine = string.Concat(Enumerable.Repeat("星" + cluster, 26));
        var grouped = PortraitLayout.Split(longLine, PoseFormation.Arc, PoseSplit.Graphemes, 16);
        Check(grouped.Length == 16 && string.Concat(grouped.Select(b=>b.Text)) == longLine &&
            grouped.All(b => StringInfo.ParseCombiningCharacters(b.Text).Length is 3 or 4), "balanced graphemes");
        string words = string.Join("  ", Enumerable.Range(1, 47).Select(i => $"word{i}"));
        var phrases = PortraitLayout.Split(words, PoseFormation.TwinWings, PoseSplit.Auto, 16);
        Check(phrases.Length==16 && string.Concat(phrases.Select(b=>b.Text))==words &&
            phrases.All(b=>b.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length is 2 or 3), "balanced words");
        Check(PortraitLayout.Split(words, PoseFormation.Arc, PoseSplit.Lines, 16).Single().Text == words, "lines only");
        Check(PortraitLayout.Split("一行\n\n二行",PoseFormation.Multiline,PoseSplit.Auto,2).Single().Text == "一行\n\n二行", "multiline");
        Check(PortraitLayout.Split("  \n",PoseFormation.Arc,PoseSplit.Auto,2).Length == 0, "blank input");
        var bilingual=PortraitLayout.SplitSelected([new("月亮升起来","the moon rises")],PoseFormation.Arc,PoseSplit.Auto,4);
        Check(bilingual.Length==4 && string.Concat(bilingual.Select(p=>p.Text))=="月亮升起来" &&
            string.Concat(bilingual.Select(p=>p.Translation))=="the moon rises", "split bilingual selection");
        Console.WriteLine("PASS  Lossless English, Chinese, Japanese and Unicode grapheme formations, balanced overflow");
    }

    private static void Mesh()
    {
        foreach (float bend in new[] {-1f, 0, 1})
        foreach (bool flip in new[] {false,true})
        foreach (float age in new[] {0f,0.25f,1.2f,2})
        {
            var wave = new RippleField(new(0.3f,0.4f),new(12,2),age,1.5f,2,true,4,bend);
            Check(wave.Bend(0)==wave.Bend(1) && wave.Bend(0.5f)==0 && Math.Sign(wave.Bend(0))==Math.Sign(bend), "signed curve");
            for (int x=0; x<=24; x++)
            for (int y=0; y<=8; y++)
            {
                float u=x/24f, v=y/8f;
                var normal = Vector3.UnitZ;
                var dx = Vector3.UnitX * (flip ? -12 : 12);
                var dy = -2*Vector3.UnitY;
                var origin = new Vector3(0,0,1.31f);
                var a=PerspectivePlane.GridVertex(origin,dx,dy,normal,Vector3.UnitX,-Vector3.UnitY,
                    Vector2.Zero,Vector2.One,wave,flip,u,v);
                var sample = wave.Sample(flip ? 1-u : u, v);
                var expected = origin + dx*u + dy*v + normal*sample.Depth + Vector3.UnitX*sample.Shift.X - Vector3.UnitY*sample.Shift.Y;
                Check(float.IsFinite(a.Clip.LengthSquared()) && a.Ring is >= 0 and <= 1 &&
                      Vector3.Distance(a.Clip, expected)<0.00001f && a.Ring == sample.Ring, "mirrored mesh sample");
            }
        }
        var pose = new PlanePose(Vector3.UnitY, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        Check(pose.SurfaceHit(new(5.8f,0,2.4f),new(5.8f,0,1.6f),6,1,1,out _) &&
            !pose.SurfaceHit(new(5.8f,0,2.4f),new(5.8f,0,1.6f),6,1,0,out _), "curved contact at visible edge");
        Console.WriteLine("PASS  Signed curvature, curved collisions, finite deformed mesh and mirrored sweep continuity");
    }

    private static unsafe void SweepDrawList()
    {
        ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1280,720);
            io.Fonts.AddFontDefault();
            Check(io.Fonts.Build(), "headless ImGui atlas");
            ImGui.NewFrame();
            var list = ImGui.GetBackgroundDrawList();
            var vp = Matrix4x4.CreatePerspectiveFieldOfView(1, 16f/9, 0.1f, 100);
            var camera = new CameraFrame(Vector3.Zero, -Vector3.UnitZ, vp, io.DisplaySize/2, io.DisplaySize/2);
            foreach (float bend in new[] { -1f, 0, 1 })
            foreach (bool flip in new[] { false, true })
            foreach (var direction in Enum.GetValues<SweepDirection>())
            foreach (float progress in new[] { 0.18f, 0.5f, 0.82f })
            {
                var style = new DynamicStyle { SweepDirection = direction, SweepWidth = 0.03f };
                var wave = new RippleField { Size = new(8,1), Curvature = bend };
                int faceStart = list.VtxBuffer.Size;
                var right = new Vector3(3.2f, 0, flip ? -2.4f : 2.4f);
                var normal = Vector3.Normalize(Vector3.Cross(right, Vector3.UnitY)) * (flip ? -1 : 1);
                var texture = new ImTextureID(1UL);
                PerspectivePlane.DrawPlane(list, camera, texture, new(0,0,-14), right, Vector3.UnitY/2,
                    Vector2.Zero, TextRaster.FaceUvMax, 0xFFFFFFFF, wave, normal, flip: flip);
                int first = list.VtxBuffer.Size;
                PerspectivePlane.DrawSweep(list, texture, faceStart, first, progress, 0xB0FFFFFF, style);
                uint peakAlpha = 0, edgeAlpha = 255;
                for (int i = first; i < list.VtxBuffer.Size; i++)
                {
                    var v = list.VtxBuffer[i];
                    Check(PerspectivePlane.SafeScreen(camera, v.Pos) && v.Uv.Y is >= 0.5f and <= 1,
                        "sweep samples the light mask on screen");
                    bool aligned = false;
                    for (int f = faceStart; f < first && !aligned; f += 4)
                    {
                        var a = list.VtxBuffer[f]; var c = list.VtxBuffer[f+2];
                        aligned = MatchesFace(v,a,list.VtxBuffer[f+1],c) || MatchesFace(v,a,c,list.VtxBuffer[f+3]);
                    }
                    Check(aligned, "sweep and glyph UV agree at the same screen pixel");
                    peakAlpha = Math.Max(peakAlpha, v.Col >> 24);
                    edgeAlpha = Math.Min(edgeAlpha, v.Col >> 24);
                }
                Check(peakAlpha >= 174 && edgeAlpha <= 1, $"feathered sweep: {bend} {flip} {direction} {progress}");
            }
            ImGui.EndFrame();
        }
        finally { ImGui.DestroyContext(); }
        Console.WriteLine("PASS  Actual ImGui sweep vertices for flat/curved and front/flipped faces in all three directions");
    }

    internal static bool MatchesFace(ImDrawVert v, ImDrawVert a, ImDrawVert b, ImDrawVert c, float maskOffset = 0.5f)
    {
        static float Cross(Vector2 p, Vector2 q) => p.X*q.Y - p.Y*q.X;
        var ab = b.Uv-a.Uv; var ac = c.Uv-a.Uv;
        float det = Cross(ab, ac);
        if (Math.Abs(det) < 1e-9f) return false;
        var p = v.Uv - new Vector2(0,maskOffset) - a.Uv;
        float u = Cross(p,ac)/det, w = Cross(ab,p)/det;
        return u >= -0.0001f && w >= -0.0001f && u+w <= 1.0001f &&
            Vector2.Distance(v.Pos, a.Pos + u*(b.Pos-a.Pos) + w*(c.Pos-a.Pos)) < 0.02f;
    }

    private static void SnapshotAndReflow()
    {
        var camera = new CameraFrame(new(10,2,6), -Vector3.UnitZ, Matrix4x4.Identity, new(800),new(800));
        var player = new ActorAnchor(Vector3.Zero, 0);
        var config = new Configuration { Distance=22, Formation=PoseFormation.TwinWings };
        var frame = PoseAnchor.Resolve(config.Anchor,camera,player,config.Distance,config.Elevation);
        var scene = new WorldScene(null!,config);
        scene.BeginFrame(false,100);
        scene.SpawnSelected([new("星光","Stars"),new("月亮","Moon"),new("破碎")],camera,frame);
        var burst = scene.Planes[2];
        burst.Recipe = new(default,Vector3.UnitZ,Vector3.UnitX,default,default,1,1,1,1,1,VisualStyle.Capture(config));
        var p=scene.Planes[0];
        p.Adjustment=new() { Forward=2,Side=3,Height=-1,Yaw=25,Pitch=-15,Scale=1.4f,Opacity=0.48f };
        string code=PortraitShare.Export(scene.CapturePortrait(frame));
        Check(code.StartsWith("WLP1:") && PortraitShare.Decode(Encoding.UTF8.GetBytes(code))!.Cards.Length==2, "only intact planes");
        config.Formation=PoseFormation.Ring360;
        Check(scene.Rearrange(camera,frame)==2 && ReferenceEquals(burst,scene.Planes[2]), "skip burst on rearrange");
        var moved=scene.Planes[0];
        Check(moved.Text==p.Text && moved.Translation==p.Translation && moved.Center!=p.Center &&
            moved.Adjustment.Opacity==0.48f && moved.Adjustment is { Forward:0, Side:0, Height:0, Scale:1, Yaw:0, Pitch:0 },
            "rearrange preserves line and opacity, resets pose");
        var receiver=new Configuration { Distance=4, Formation=PoseFormation.Arc };
        var dest=new WorldScene(null!,receiver);
        dest.BeginFrame(false,20);
        Check(dest.ImportPortrait(Encoding.UTF8.GetBytes("\t"+code+"\r\n "),camera,player) && dest.Frozen && dest.Planes.Count==2,
            "WLP1 trimmed import");
        var clone=dest.Planes[0];
        Check(Vector3.Distance(p.Center,clone.Center)<0.0001f && Vector3.Distance(p.Normal,clone.Normal)<0.0001f &&
            p.Right==clone.Right && p.Translation==clone.Translation && p.WidthLimit==clone.WidthLimit && p.HeightLimit==clone.HeightLimit &&
            clone.Adjustment is { Forward:2, Side:3, Height:-1, Yaw:25, Pitch:-15, Scale:1.4f, Opacity:0.48f } &&
            receiver.Distance==4, "snapshot restores distance-based placement and individual properties");
        receiver.Anchor=PoseAnchorKind.Player;
        Check(dest.ImportPortrait(Encoding.UTF8.GetBytes(code),camera,player), "player restore");
        var playerFrame=PoseAnchor.Resolve(receiver.Anchor,camera,player,22,receiver.Elevation);
        var before=PortraitShare.Export(dest.CapturePortrait(playerFrame));
        Check(Vector3.Distance(frame.ToLocal(p.Center-frame.Origin),playerFrame.ToLocal(dest.Planes[0].Center-playerFrame.Origin))<0.0001f,
            "relative arrangement at new anchor");
        void Reject(string invalid)
        {
            var original=dest.Selected;
            Check(!dest.ImportPortrait(Encoding.UTF8.GetBytes(invalid),camera,player) && ReferenceEquals(original,dest.Selected) &&
                before==PortraitShare.Export(dest.CapturePortrait(playerFrame)), "invalid snapshot changed scene");
        }
        void Edit(Action<JsonNode> change)
        {
            var root=JsonNode.Parse(code[5..])!;
            change(root);
            Reject("WLP1:"+root.ToJsonString());
        }
        Reject(code[..^2]); Reject("WLP2:"+code[5..]); Reject(code.Insert(7,new string('x',32768)));
        Reject(code.Replace("\"AnchorDistance\":22","\"AnchorDistance\":22,\"AnchorDistance\":12"));
        Reject(code.Replace("\"AnchorDistance\":22","\"AnchorDistance\":1e9999"));
        Reject(code.Replace("\"Scale\":1.4","\"Scale\":NaN"));
        Edit(j=>j["Extra"]=1); Edit(j=>j["Cards"]![0]!["X"]=1);
        Edit(j=>j["Cards"]![0]!["Translation"]=new string('a',2049));
        Edit(j=>j["Cards"]![0]!["Text"]=new string('a',2049));
        Edit(j=>j["Cards"]!.AsArray().Clear());
        Edit(j=>{var cards=j["Cards"]!.AsArray(); while(cards.Count<17) cards.Add(cards[0]!.DeepClone());});
        Edit(j=>j["Cards"]![0]!["Normal"]=j["Cards"]![0]!["Right"]!.DeepClone());
        var sixteen = scene.CapturePortrait(frame);
        sixteen = sixteen with { Cards = Enumerable.Repeat(sixteen.Cards[0],16).ToArray() };
        Check(PortraitShare.Decode(Encoding.UTF8.GetBytes(PortraitShare.Export(sixteen)))!.Cards.Length==16, "16 cards");
        var bounded=PortraitShare.Decode(Encoding.UTF8.GetBytes(code.Replace("\"Scale\":1.4","\"Scale\":125")))!.Cards[0];
        Check(bounded.Adjustment.Scale==2.5f,"finite adjustment clamp");
        Console.WriteLine("PASS  Bilingual reflow and WLP1 snapshot, anchor distance, pose opacity, count/size/schema limits and atomic rejection");
    }
}
