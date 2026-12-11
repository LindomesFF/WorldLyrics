using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

internal static class CompanionBoardTests
{
    private static BoardOptions LegacyBoard() => JsonConvert.DeserializeObject<BoardOptions>("""
        {"Enabled":true,"HidePaused":true,"HideWhenPaused":true,"SpringRate":2,"OrbitDelay":60,"Opacity":0,"CoreIntensity":0}
        """)!;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Companion board: " + message);
    }

    private static CameraFrame Camera(Vector3 eye, Vector3 forward)
    {
        var view = Matrix4x4.CreateLookAt(eye, eye + forward, Vector3.UnitY);
        return new(eye, forward, view * Matrix4x4.CreatePerspectiveFieldOfView(1, 16f / 9, 0.1f, 150),
            new(640, 360), new(640, 360));
    }

    internal static void Run()
    {
        ConfigurationAndCommands();
        MotionAndLyrics();
        Feedback();
        Atlas();
        Draw();
    }

    private static void ConfigurationAndCommands()
    {
        var c = JsonConvert.DeserializeObject<Configuration>("""{"Version":11,"Enabled":false,"Board":null,"MaxPlanes":3}""")!;
        Check(c.Migrate() && !c.Migrate() && !c.AnyLayerEnabled && !c.Board.LeftShoulder && c.MaxPlanes == 3,
            "old disabled config and idempotent migration");
        var b = c.Board;
        b.Side = b.Forward = float.NaN;
        b.Height = b.Scale = float.PositiveInfinity;
        b.RingColor = new(-1, float.NaN, 3);
        b.CoreColor = new(3, -1, float.NaN);
        b.RingOpacity = -1; b.TextScale = 0;
        Check(c.Migrate() && !c.Migrate() && b.Side == 0.95f && b.Forward == -0.35f && b.Height == 1.65f &&
            b.Scale == 1 && b.TextScale == 0.5f &&
            b.RingColor == new Vector3(0, BoardOptions.Champagne.Y, 1) && b.CoreColor == new Vector3(1, 0, 1) &&
            b.RingOpacity == 0, "bounds and non-finite repair");
        Check(!LegacyBoard().Migrate() && JsonConvert.SerializeObject(LegacyBoard()) ==
            JsonConvert.SerializeObject(new BoardOptions { Enabled = true }), "obsolete board settings ignored on load and save");
        var scene = new WorldScene(null!, c);
        string original = StyleShare.Export(c);
        Check(scene.BoardCommand("") && b.Enabled && !c.Enabled && c.AnyLayerEnabled, "board only");
        Check(scene.BoardCommand("bar") && b.ShowBar && scene.BoardCommand("side") && b.LeftShoulder &&
            scene.BoardCommand("right") && !b.LeftShoulder && scene.BoardCommand("left") && b.LeftShoulder, "bar and shoulder commands");
        Check(scene.BoardCommand("stay") && scene.Board.Mode == BoardMode.Stay &&
            scene.BoardCommand("heel") && scene.Board.Mode == BoardMode.Follow &&
            scene.BoardCommand("show") && scene.Board.Mode == BoardMode.Showcase &&
            scene.BoardCommand("show") && scene.Board.Mode == BoardMode.Follow &&
            scene.BoardCommand("orbit") && scene.Board.Mode == BoardMode.Orbit &&
            scene.BoardCommand("orbit") && scene.Board.Mode == BoardMode.Follow &&
            scene.BoardCommand("follow") && !scene.BoardCommand("bad"), "transient commands and aliases");
        Check(original == StyleShare.Export(c) && c.ApplyPreset(Configuration.BuiltIns[^1].Name) &&
            c.Board == b && b.LeftShoulder && b.RingOpacity == 0, "local board options outside shared presets");
        var restored = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(c))!;
        Check(!restored.Migrate() && JsonConvert.SerializeObject(b) == JsonConvert.SerializeObject(restored.Board), "settings round trip");
        Check(scene.BoardCommand("toggle") && !c.AnyLayerEnabled && !scene.Board.Ready, "independent teardown");
        Console.WriteLine("PASS  Board configuration migration, bounds, style-share isolation and macro commands");
    }

    private static void MotionAndLyrics()
    {
        var pos = Vector3.Zero;
        var velocity = Vector3.Zero;
        var target = new Vector3(1, 2, 3);
        WorldScene.Spring(ref pos, ref velocity, target, 5, 1);
        var fine = Vector3.Zero;
        var fineVelocity = Vector3.Zero;
        for (int i = 0; i < 120; i++) WorldScene.Spring(ref fine, ref fineVelocity, target, 5, 1f / 120);
        Check(Vector3.Distance(pos, fine) < 0.00002f && Vector3.Distance(pos, target) < 0.16f,
            "analytic spring convergence independent of frame rate");

        var c = new Configuration { Board = LegacyBoard() };
        var scene = new WorldScene(null!, c);
        scene.UpdateStageContext(10, Vector3.Zero);
        var board = scene.Board;
        var camera = Camera(new(0, 1.65f, -8), Vector3.UnitZ);
        var actor = Vector3.Zero;
        var track = new Track("test", "Quiet road", "", "");
        var sheet = new Sheet("fixture", [new(1000, "One", "一"), new(3000, "Two", "二")]);
        var caption = BoardCaption.Read(track, sheet, 2, true, 8);
        Check(caption.Text == "One" && caption.Translation == "一" && caption.Progress == 0.5f &&
            BoardCaption.Read(track, sheet, 2, false, 8).Translation == null &&
            BoardCaption.Read(track, sheet, 0, true, 8) == new BoardCaption(track.Title, null, 0, true) &&
            BoardCaption.Read(track, null, 8, true, 8).Dormant, "timed bilingual text and title fallback");
        double time = 1;
        bool playing = true;
        void Step(int frames)
        {
            for (int i = 0; i < frames; i++)
                board.Update(c.Board, actor, 0, camera, time += 1d / 60, caption, playing);
        }
        Step(1);
        Check(Math.Abs(board.Center.X + 0.95f) < 0.001f && Math.Abs(board.Center.Z + 0.35f) < 0.001f, "right rear shoulder");
        c.Board.LeftShoulder = true;
        var expected = board.Center;
        var expectedVelocity = board.Velocity;
        WorldScene.Spring(ref expected, ref expectedVelocity, new(c.Board.Side, c.Board.Height, c.Board.Forward), 5.0f, 1f / 60);
        Step(1);
        Check(Math.Abs(board.Center.X - expected.X) < 0.00001f, "shoulder change uses the fixed spring response");
        Step(120);
        Check(board.Center.X > 0.94f && board.Mode == BoardMode.Follow, "left shoulder converged with auto-orbit off");
        board.SetMode(BoardMode.Stay);
        var anchor = board.Center;
        actor += new Vector3(4, 0, 2);
        caption = BoardCaption.Read(track, sheet, 3, true, 8);
        Step(100);
        Check(board.Center == anchor && board.Closure > 0.99f && board.Caption.Text == "Two", "stay anchor, closed dial and live lyrics");
        scene.UpdateStageContext(11, actor);
        Check(!board.Ready && board.Mode == BoardMode.Follow, "territory recall");
        Step(1);
        board.SetMode(BoardMode.Showcase);
        Step(150);
        var screen = camera.Screen(camera.Clip(board.Center));
        Check(Vector2.Distance(screen, camera.ScreenCenter) < 1 && board.DisplayScale > 1.14f, "centered showcase");
        actor.X += 2;
        Step(1);
        Check(board.Mode == BoardMode.Follow && board.DisplayScale > 1.10f, "movement recalls showcase smoothly");
        c.Board.AutoOrbit = true;
        double stoppedAt = time;
        board.Update(c.Board, actor, 0, camera, stoppedAt + 1.499, caption, playing);
        Check(board.Mode == BoardMode.Follow, "still following before 1.5 seconds of rest");
        time = stoppedAt + 1.5;
        board.Update(c.Board, actor, 0, camera, time, caption, playing);
        Check(board.Mode == BoardMode.Orbit, "auto-orbit at 1.5 seconds of rest");
        Step(60);
        Check(board.DialAngle > 0.1f, "orbit dial turns");
        actor.Z += 0.1f;
        Step(1);
        Check(board.Mode == BoardMode.Follow, "orbit exits on movement");
        playing = false;
        Step(600);
        Check(Math.Abs(board.Brightness - 0.68f) < 0.001f && board.Caption == caption,
            "paused board keeps its caption visible with legacy hide flags enabled");
        playing = true;
        caption = BoardCaption.Read(track, null, 8, true, 8);
        Step(600);
        Check(Math.Abs(board.Brightness - 0.88f) < 0.001f, "dormant title fallback keeps clearer board opacity");
        caption = BoardCaption.Read(track, sheet, 3, true, 8);
        camera = Camera(actor + Vector3.UnitY * c.Board.Height, Vector3.UnitZ);
        Step(1);
        Check(camera.Clip(board.Center).Z >= PerspectivePlane.Near + PerspectivePlane.FadeRange, "close lens clearance");
        c.Board.AutoOrbit = false;
        c.Board.FacePlayerHeading = true;
        board.SetMode(BoardMode.Follow);
        camera = Camera(new(0, 1.65f, -8), Vector3.UnitZ);
        Step(180);
        for (int i = 0; i < 25; i++) { actor.X += 0.012f * i; Step(1); }
        Check(Math.Abs(board.Right.Y) is > 0.05f and < 0.123f, "bounded acceleration bank");
        Step(180);
        Check(Math.Abs(board.Right.Y) < 0.001f, "bank settles at rest");
        scene.UpdateStageContext(12, actor);
        scene.BeginFrame(true, time + 1);
        scene.UpdateBoard(actor, 0, camera, track, sheet, 1.5, true);
        var held = board.Center;
        var heldCaption = board.Caption;
        scene.BeginFrame(true, time + 2);
        scene.UpdateBoard(actor + Vector3.UnitX, 1, camera, track, sheet, 3.5, true);
        Check(board.Ready && board.Center == held && board.Caption == heldCaption && board.Caption.Text == "One",
            "first frozen GPose frame initializes, then holds both text and pose");
        scene.BeginFrame(false, time + 3);
        scene.UpdateBoard(actor + Vector3.UnitX, 1, camera, track, sheet, 3.5, true);
        Check(board.Caption.Text == "Two", "thaw resumes current playback");
        Console.WriteLine("PASS  Board spring, shoulders, Stay/territory, Showcase, Orbit, bilingual playback, standby and near clipping");
    }

    private static void Feedback()
    {
        var c = new Configuration { Enabled = false, LifestyleEffects = true, Board = new() { Enabled = true } };
        var scene = new WorldScene(null!, c);
        double now = 2;
        SideOrnament.OrnamentState Cue(Lifestyle source, LifestyleCue cue)
        {
            scene.SetLifestyleContext(Lifestyle.None, default);
            scene.BeginFrame(false, now += 2);
            scene.SetLifestyleContext(source, default);
            scene.ApplyLifestyleCue(cue);
            return SideOrnament.EvaluateState(scene.Board.Feedback, scene.Time + 0.27,
                c.Board.RingColor, c.Board.CoreColor, 1, true);
        }
        var red = Cue(Lifestyle.Craft, LifestyleCue.Good);
        var blue = Cue(Lifestyle.Craft, LifestyleCue.Expert);
        Check(red.BodyColor.X > red.BodyColor.Z && blue.BodyColor.Z > blue.BodyColor.X, "red and blue craft pulses");
        Check(Cue(Lifestyle.Craft, LifestyleCue.Excellent).Mode == SideOrnament.VisualMode.RainbowFlow &&
            Cue(Lifestyle.Craft, LifestyleCue.Poor).Mode == SideOrnament.VisualMode.PoorDim, "rainbow and black craft pulses");
        var gold = Cue(Lifestyle.Craft, LifestyleCue.HighQuality);
        Check(gold.BodyColor.X > gold.BodyColor.Z && scene.Board.Feedback.Golden, "HQ champagne");
        var pearl = Cue(Lifestyle.Fish, LifestyleCue.Bite);
        Check(pearl.CoreColor.X > 0.95f && scene.Board.Feedback.HoldingBite, "pearl bite");
        scene.SetFishingBiteHold(false);
        Check(!scene.Board.Feedback.HoldingBite && scene.Board.Feedback.Bite.Duration == 0, "hook releases pearl hold");
        var aqua = Cue(Lifestyle.Fish, LifestyleCue.Catch);
        var jade = Cue(Lifestyle.Gather, LifestyleCue.IntegrityRestored);
        var amber = Cue(Lifestyle.Gather, LifestyleCue.MultipleItems);
        Check(aqua.BodyColor.Z > aqua.BodyColor.X && jade.BodyColor.Y > jade.BodyColor.X &&
            amber.BodyColor.X > amber.BodyColor.Z, "aqua, emerald and amber pulses");
        c.FishingEffects = false;
        Check(Cue(Lifestyle.Fish, LifestyleCue.Bite).Mode == SideOrnament.VisualMode.Idle, "fishing switch");
        c.LifestyleEffects = false;
        scene.SetLifestyleContext(Lifestyle.Gather, default);
        scene.ApplyLifestyleCue(LifestyleCue.MultipleItems);
        Check(scene.Board.Feedback.Source == Lifestyle.None && scene.Planes.Count == 0, "board-only feedback honors global gate");
        Console.WriteLine("PASS  Board-only craft, fishing and gathering feedback with shared optical states");
    }

    private static void Atlas()
    {
        var art = OrbitalReticle.Make();
        int Alpha(OrbitalReticle.Tile tile, OrbitalReticle.Layer layer, int x, int y) =>
            art.Rgba[4 * (((int)layer * OrbitalReticle.Dial + y) * art.Width + (int)tile * OrbitalReticle.Dial + x) + 3];
        foreach (var layer in Enum.GetValues<OrbitalReticle.Layer>())
        {
            Check(Alpha(OrbitalReticle.Tile.Open, layer, 192, 192) == 0 && Alpha(OrbitalReticle.Tile.Open, layer, 0, 0) == 0,
                "transparent dial interior and corners");
            Check(Alpha(OrbitalReticle.Tile.Jewel, layer, 48, 48) > 100 && Alpha(OrbitalReticle.Tile.Jewel, layer, 0, 0) == 0,
                "three registered cutout jewel layers");
        }
        Check(Alpha(OrbitalReticle.Tile.Open, OrbitalReticle.Layer.Body, 31, 192) == 0 &&
            Alpha(OrbitalReticle.Tile.Closure, OrbitalReticle.Layer.Body, 31, 192) > 90 &&
            Alpha(OrbitalReticle.Tile.Open, OrbitalReticle.Layer.Body, 352, 192) > 90, "open track and complementary anchor arc");
        Console.WriteLine("PASS  Transparent orbital atlas, complementary tracks and three optical layers");
    }

    private static unsafe void Draw()
    {
        var dir = Directory.CreateTempSubdirectory("WorldLyrics-board-");
        ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.DisplaySize = new(1280, 720);
            io.Fonts.AddFontDefault();
            Check(io.Fonts.Build(), "ImGui font atlas");
            using var fonts = new FontCatalog(dir.FullName);
            int uploads = 0;
            using var cache = new TextureCache(p =>
            {
                uploads++;
                var texture = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
                ((Release023.Wrap)(object)texture).Released = () => { };
                return texture;
            }, ex => throw new InvalidOperationException("board texture upload", ex), fonts);
            var c = new Configuration { Enabled = false, MaxPlanes = 1, OccludeByGameWindows = false, Board = LegacyBoard() };
            var scene = new WorldScene(cache, c);
            var camera = Camera(new(0, 1.65f, -8), Vector3.UnitZ);
            var caption = new BoardCaption("Starlight", "星光", 0.5f, false);
            scene.BeginFrame(false, 1);
            scene.Board.Update(c.Board, default, 0, camera, 1, caption, true);
            int peakAlpha = 0;
            int Render(bool clipped = false)
            {
                ImGui.NewFrame();
                try
                {
                    var list = ImGui.GetBackgroundDrawList();
                    if (clipped) list.PushClipRect(Vector2.Zero, new(1, 1), true);
                    try { scene.Draw(camera, Vector3.Zero); }
                    finally { if (clipped) list.PopClipRect(); }
                    peakAlpha = 0;
                    for (int i = 0; i < list.VtxBuffer.Size; i++)
                    {
                        var vertex = list.VtxBuffer[i];
                        Check(PerspectivePlane.SafeScreen(camera, vertex.Pos), "finite projected vertices");
                        peakAlpha = Math.Max(peakAlpha, (int)(vertex.Col >> 24));
                    }
                    return list.VtxBuffer.Size;
                }
                finally { ImGui.EndFrame(); }
            }
            var timeout = Stopwatch.StartNew();
            while (uploads < 2 && timeout.Elapsed.TotalSeconds < 10) { Render(); Thread.Sleep(5); }
            Check(uploads == 2 && Render() > 0 && Render(true) == 0, "async atlas and bilingual face behind common scissor");
            int swept = Render();
            c.LyricSweep = false;
            Check(Render() < swept && peakAlpha == 255, "global current-line sweep and full board opacity");
            scene.Board.SetMode(BoardMode.Stay);
            var at = scene.Board.Center;
            double now = 1;
            foreach (var effect in new[] { InteractionMode.Shatter, InteractionMode.Crystal, InteractionMode.WaterRipple, InteractionMode.Meteor })
            {
                c.Dynamics = c.Dynamics with { Interaction = effect };
                var feet = new Vector3(at.X, 0, at.Z - 0.6f);
                scene.BeginFrame(false, now += 0.1);
                scene.TrackMovement(feet, camera);
                int before = Render();
                scene.BeginFrame(false, now += 0.1);
                scene.TrackMovement(feet + 1.2f * Vector3.UnitZ, camera);
                Check(before > 0 && Render() == before && scene.Planes.Count == 0 && scene.Board.Center == at,
                    "crossing the anchored board adds no collision geometry for " + effect);
            }
            c.Enabled = true;
            scene.Spawn("World", default, 0, camera, false, 8);
            scene.BeginFrame(true, 2);
            var anchor = PoseAnchor.Resolve(c.Anchor, camera, default, 8, 1.65f);
            Check(scene.Planes.Count == 1 && scene.Board.Ready && scene.CapturePortrait(anchor).Cards.Length == 1 &&
                scene.CaptureScene(anchor).Lines.Single().Text == "World", "independent capacity and snapshot contents");
            scene.Clear();
            scene.Board.Reset();
            c.Board.RingOpacity = 0;
            scene.Board.Update(c.Board, default, 0, camera, 3, default, false);
            Check(Render() > 0 && Math.Abs(peakAlpha - 255 * 0.68f * 0.94f) <= 1,
                "paused board draws its jewel at fixed intensity even with no caption or ring");
        }
        finally { ImGui.DestroyContext(); dir.Delete(true); }
        Console.WriteLine("PASS  Projected board-only ImGui draw, sweep, scissor, collision isolation, coexistence and snapshot exclusion");
    }
}
