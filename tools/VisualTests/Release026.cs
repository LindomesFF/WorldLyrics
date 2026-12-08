using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

internal static class Release026
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(ImDrawListPtr list)
    {
        Placements();
        TextSizes();
        PerspectiveGrid(list);
        InstrumentalCredits();
        RevealClock();
        CrystalRows(list);
        Recovery();
        Matching();
    }

    private static void Placements()
    {
        var camera = Release022.Camera(new(0, 2, 16));
        var config = new Configuration { Placement = SpawnMode.OverheadRing, MaxPlanes = 16 };
        var scene = new WorldScene(null!, config);
        scene.BeginFrame(false, 1);
        var heights = new HashSet<float>();
        for (int i = 0; i < 24; i++)
        {
            scene.Spawn("ring", default, 0, camera, false);
            var card = scene.Planes[^1];
            float pitch = MathF.Asin(card.Normal.Y);
            float roll = MathF.Asin(card.Right.Y / MathF.Cos(pitch));
            Check(Math.Abs(pitch * 180 / MathF.PI) is >= 5.99f and <= 10.01f &&
                  Math.Abs(roll * 180 / MathF.PI) is >= 9.99f and <= 18.01f &&
                  Math.Sign(roll) == ((i & 1) == 0 ? 1 : -1), "alternating ring tilt");
            Check(Math.Abs(Vector3.Dot(card.Normal, card.Right)) < 1e-6f &&
                  Math.Abs(card.Right.Length() - 1) < 1e-6f && Math.Abs(card.Normal.Length() - 1) < 1e-6f,
                  "orthonormal ring basis");
            heights.Add(card.Center.Y);
        }
        Check(heights.Count == 3 && heights.Min() == 0.85f && heights.Max() == config.Elevation * 0.75f + 2.35f,
              "three body heights");
        var frame = PoseAnchor.Resolve(config.Anchor, camera, default, config.Distance, config.Elevation);
        scene.BeginFrame(true, 1);
        var code = Encoding.UTF8.GetBytes(SceneShare.Encode(scene.CaptureScene(frame)));
        var replay = new WorldScene(null!, new Configuration());
        Check(replay.ImportScene(code, frame) && replay.Planes.Zip(scene.Planes).All(pair =>
            Vector3.Distance(pair.First.Right, pair.Second.Right) < 1e-5f &&
            Vector3.Distance(pair.First.Normal, pair.Second.Normal) < 1e-5f && pair.First.ModeScale == 0.65f), "tilted frame snapshot replay");
        var portrait = Encoding.UTF8.GetBytes(PortraitShare.Export(scene.CapturePortrait(frame)));
        Check(replay.ImportPortrait(portrait, camera, default) && replay.Planes.All(p => p.ModeScale == 0.65f),
              "portrait replay preserves ring scale");

        Console.WriteLine("PASS  Body ring layers, pitch/roll and snapshot replay");
        RoadsideBoards();
    }

    private static void RoadsideBoards()
    {
        var camera = Release022.Camera(new(0, 2, 16));
        var config = new Configuration { Placement = SpawnMode.TrailPath, WorldAnchor = WorldAnchorMode.Elastic,
            Hover = false, TextHeight = 2f, MaxPlanes = 16, Dynamics = new() { PlaneCurvature = 1, Interaction = InteractionMode.Crystal } };
        var scene = new WorldScene(null!, config);
        var feet = Vector3.Zero;
        scene.BeginFrame(false, 1);

        float SpawnBoard(Vector3 heading, int sign)
        {
            int count = scene.Planes.Count;
            scene.Spawn("roadside", feet, 0, camera, false);
            Check(scene.Planes.Count == count + 1, "a visible roadside slot was populated");
            var p = scene.Planes[^1];
            var side = sign * Vector3.Cross(heading, Vector3.UnitY);
            float lateral = Vector3.Dot(p.Center - feet, side);
            float minimum = 3f + 0.9f * Math.Max(0, config.TextHeight - 0.85f);
            Check(lateral >= minimum - 0.0001f && lateral <= minimum + 1.2001f && !p.LivePlacement &&
                  Math.Abs(p.Center.Y - feet.Y - config.Elevation) < 0.0001f, "alternating fixed boards and size-dependent lane width");
            float tilt = MathF.Acos(Math.Abs(Vector3.Dot(p.Right, heading))) * 180 / MathF.PI;
            Check(tilt is >= 23.99f and <= 32.01f && Vector3.Dot(p.Normal, side) < 0 &&
                  Vector3.Dot(p.Normal, heading) < 0 && sign * Vector3.Dot(p.Right, heading) < 0 &&
                  Vector3.Dot(Vector3.Cross(p.Normal, p.Right), Vector3.UnitY) > 0.9999f, "upright inward-facing roadside board");
            var clip = camera.Clip(p.Center);
            Check(clip.Z >= PerspectivePlane.Near + PerspectivePlane.FadeRange + 1.5f &&
                  Math.Abs(clip.X) <= clip.Z * 0.88f && Math.Abs(clip.Y) <= clip.Z * 0.88f &&
                  Vector3.Distance(p.Center, camera.Eye) >= 4.6f, "board centre inside view with lens clearance");
            Check(scene.Planes.Take(count).All(other => Vector3.Distance(other.Center, p.Center) >= 4.9999f),
                  "occupied slots stagger along the same roadside");
            return Vector3.Dot(p.Center - feet, heading);
        }

        float ahead = Math.Clamp(config.Distance * 0.55f, 3.5f, 9.5f);
        Check(Math.Abs(SpawnBoard(camera.Forward, 1) - ahead) < 0.0001f, "first roadside zone ahead");
        Check(SpawnBoard(camera.Forward, -1) is >= -0.5f and <= 2.5f, "second zone beside player");
        Check(SpawnBoard(camera.Forward, 1) is >= -4.5f and <= -1.5f, "third zone diagonally behind in view");
        for (int i = 3; i < 12; i++) SpawnBoard(camera.Forward, i % 2 == 0 ? 1 : -1);

        scene.Clear();
        config.TextHeight = 0.85f;
        camera = Release022.Camera(new(0, 2, 5));
        SpawnBoard(camera.Forward, 1);
        SpawnBoard(camera.Forward, -1);
        Check(SpawnBoard(camera.Forward, 1) is >= -0.5f and <= 2.5f, "rear falls back to side when rear depth is unsafe");

        scene.Clear();
        camera = Release022.Camera(new(0, 2, 1));
        Check(Math.Abs(SpawnBoard(camera.Forward, 1) - ahead) < 0.0001f, "clear resets slot and side");
        Check(SpawnBoard(camera.Forward, -1) >= ahead && SpawnBoard(camera.Forward, 1) >= ahead + 4.99f,
              "close chase camera falls back to spaced forward slots");
        var board = scene.Planes[0];
        var original = board.Center;
        var ground = board.Center with { Y = 0 };
        scene.TrackMovement(ground + board.Normal, camera);
        scene.BeginFrame(false, 1.1);
        scene.TrackMovement(ground - board.Normal, camera);
        Check(scene.Animate(board, new(160, 60), ground - board.Normal, double.PositiveInfinity) && board.Recipe != null,
              "walking through a roadside board still triggers Crystal");
        Check(board.Center == original, "roadside stays in world space as player passes");

        scene.Clear();
        camera = Release022.Camera(new(0, 2, 24));
        scene.TrackMovement(feet, camera);
        scene.BeginFrame(false, 1.15);
        feet.X += 0.3f;
        scene.TrackMovement(feet, camera);
        Check(SpawnBoard(Vector3.UnitX, 1) > ahead, "forward zone extends with travel speed");
        for (int i = 1; i <= 70; i++)
        {
            scene.BeginFrame(false, 1.15 + i / 60d);
            scene.TrackMovement(feet, camera);
        }
        SpawnBoard(Vector3.UnitX, -1);

        scene.Clear();
        scene.BeginFrame(false, 3);
        scene.TrackMovement(feet);
        scene.BeginFrame(false, 3.05);
        feet.Z -= 0.3f;
        scene.TrackMovement(feet);
        var orbitEye = feet + new Vector3(0, 2, -6);
        var orbitView = Matrix4x4.CreateLookAt(orbitEye, orbitEye + Vector3.UnitZ, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(1, 16f / 9, 0.1f, 150);
        camera = camera with { Eye = orbitEye, Forward = Vector3.UnitZ, ViewProjection = orbitView * projection };
        Check(SpawnBoard(-Vector3.UnitZ, 1) is >= -0.5f and <= 2.5f,
              "front-facing camera uses a visible side slot while retaining the travel heading");

        foreach (var eye in new Vector3[] { new(0, 2, -100), new(150, 2, 0), new(0, 150, 0) })
        {
            scene.Clear();
            camera = Release022.Camera(eye);
            for (int i = 0; i < 3; i++) scene.Spawn("outside view", feet, 0, camera, false);
            Check(scene.Planes.Count == 0, "no board emitted behind, above or outside the horizontal frustum");
        }
        Console.WriteLine("PASS  Three roadside zones, alternation, lens-safe fallbacks, lane width, spacing, travel heading and contact");
    }

    private static void TextSizes()
    {
        var camera = Release022.Camera(new(0, 2, 16));
        var config = new Configuration { Hover = false };
        var scene = new WorldScene(null!, config);
        scene.BeginFrame(false, 1);
        foreach (var glyph in new Vector2[] { new(1000, 60), new(900, 130), new(820, 60) })
        foreach (var mode in new[] { SpawnMode.CameraFront, SpawnMode.PlayerFront, SpawnMode.ForwardFan,
                                     SpawnMode.Around360, SpawnMode.TrailPath, SpawnMode.OverheadRing })
        {
            scene.Clear();
            config.Placement = mode;
            scene.Spawn("long line", default, 0, camera, false, translation: glyph.Y == 130 ? "translation" : null);
            var p = scene.Planes.Single();
            float factor = mode == SpawnMode.OverheadRing ? 0.65f : 1f;
            Check(p.ModeScale == factor && p.WidthLimit == 30f && float.IsPositiveInfinity(p.HeightLimit),
                  "mode scale and oversized-board limit");
            var previous = Vector2.Zero;
            foreach (float height in new[] { 0.2f, 0.4f, 0.85f, 1.4f, 2.0f })
            {
                config.TextHeight = height;
                scene.Animate(p, glyph, default, double.PositiveInfinity);
                var size = new Vector2(p.HalfWidth, p.HalfHeight);
                float fullWidth = Math.Min(30f, glyph.X * height / TextRaster.Em * factor);
                var expected = new Vector2(fullWidth, fullWidth * glyph.Y / glyph.X) / 2;
                Check(Vector2.Distance(size, expected) < 0.00001f && size.X > previous.X && size.Y > previous.Y,
                      $"slider scales both dimensions for {mode} at {height} m with {glyph}");
                previous = size;
            }
        }
        Console.WriteLine("PASS  Live text sizing in all six modes, long single/bilingual lines, ring scale and width guard");
    }

    private static void PerspectiveGrid(ImDrawListPtr list)
    {
        var camera = Release022.Camera(Vector3.Zero);
        var center = new Vector3(0, 0, -12);
        var texture = new ImTextureID(1UL);
        void CheckGrid(Vector3 right, Vector3 up, int columns, int rows)
        {
            int start = list.VtxBuffer.Size;
            PerspectivePlane.DrawPlane(list, camera, texture, center, right, up, Vector2.Zero, Vector2.One, uint.MaxValue);
            Check(list.VtxBuffer.Size - start == 4 * columns * rows, "bounded oblique grid vertex count");
            Vector2 Project(Vector2 uv) => camera.Screen(camera.Clip(center + (2 * uv.X - 1) * right + (1 - 2 * uv.Y) * up));
            float maxError = 0;
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                int first = start + 4 * (y * columns + x);
                var a = list.VtxBuffer[first];
                var c = list.VtxBuffer[first + 2];
                Check(a.Uv == new Vector2((float)x / columns, (float)y / rows) &&
                      c.Uv == new Vector2((float)(x + 1) / columns, (float)(y + 1) / rows), "cell UV bounds");
                float error = Vector2.Distance((a.Pos + c.Pos) / 2, Project((a.Uv + c.Uv) / 2));
                maxError = Math.Max(maxError, error);
            }
            if (columns == 16)
            {
                float unsplitError = Vector2.Distance((Project(Vector2.Zero) + Project(Vector2.One)) / 2, Project(new(0.5f)));
                Check(maxError < unsplitError / 2, "subdivision reduces worst diagonal midpoint error");
            }
        }
        CheckGrid(new(2, 0, 0), Vector3.UnitY, 1, 1);
        CheckGrid(new(2, 0, 0.15f), Vector3.UnitY, 1, 1);
        CheckGrid(new(2, 0, 0.25f), Vector3.UnitY, 6, 1);
        CheckGrid(new(2, 0, 2), Vector3.UnitY, 8, 1);
        CheckGrid(new(2.5f, 0, 4), Vector3.UnitY, 16, 1);
        CheckGrid(new(2.5f, 0, 4), new(-1.6f, 1, 1), 16, 2);
        Console.WriteLine("PASS  Perspective grid thresholds, bounded rows and columns, and reduced diagonal UV error");
    }

    private static void InstrumentalCredits()
    {
        foreach (string lrc in new[]
        {
            "[00:00.00] 作曲 : Gabriel Fauré\n[00:05.00]纯音乐，请欣赏\n[02:15.17] 钢琴 : Alexandre Tharaud",
            "[00:00]作词 : 无\n[00:00]作曲：甲\n[00:01]编曲：乙\n[00:05]纯音乐，请欣赏",
            "[00:00]作曲：甲\n[00:00]编曲 : 乙\n[00:05]",
            "[00:00]无歌词\n[00:01]小提琴：甲\n[00:01]Piano : Alexandre Tharaud",
            "[00:00]cOmPoSeD bY: Gabriel Fauré\n[00:01]Music by: A\n[00:02]ARRANGED BY：B",
            "[00:00]Instrumental",
        })
            Check(Lrc.Parse("网易云", lrc) is { Instrumental: true, Lines.Length: 0 }, "instrumental marker and credits: " + lrc);

        var lyrics = Lrc.Parse("网易云", "[00:00]作曲：甲\n[00:05]Stay here", "[00:05]留在这里");
        Check(!lyrics.Instrumental && lyrics.Lines is [{ Original: "作曲：甲" }, { Ms: 5000, Original: "Stay here", Translation: "留在这里" }],
              "retain opening credit, lyrics, timing and translation");
        foreach (var marker in new[] { "", "[00:01]Instrumental\n" })
        {
            var mixed = Lrc.Parse("网易云", marker + "[00:00]作曲 : 甲\n[00:00]Stay here");
            Check(!mixed.Instrumental && mixed.Lines is [{ Original: "作曲 : 甲\nStay here" }], "mixed lines at one timestamp");
        }
        Check(Lrc.Parse("网易云", "[00:00]Piano: Solo") is { Instrumental: false, Lines.Length: 1 } &&
              Lrc.Parse("网易云", "[00:00]") is { Instrumental: false, Lines.Length: 0 }, "strict credits require a known field and text");
        Console.WriteLine("PASS  NetEase instrumental markers, instrument/staff credits, merged timestamps and ordinary bilingual lyrics");
    }

    private static void RevealClock()
    {
        var config = new Configuration { FadeIn = 0.5f, EntryEffect = EntryEffect.SweepReveal, Hover = false };
        var scene = new WorldScene(null!, config);
        var camera = Release022.Camera(Vector3.Zero);
        scene.BeginFrame(false, 20);
        foreach (var (duration, revealDuration) in new[] { (0.2, 0.5), (2, 1.44), (60, 3.2) })
        {
            scene.Spawn("synchronized", default, 0, camera, false, duration, synced: true);
            var p = scene.Planes[^1];
            foreach (double fraction in new[] { 0, 0.5, 1, 1.5 })
            {
                scene.UpdateLyric(fraction * revealDuration, false);
                scene.Animate(p, new(80, 48), default, double.PositiveInfinity);
                Check(Math.Abs(p.Reveal - Math.Min(fraction, 1)) < 1e-5, "lyric clock and duration clamps");
            }
            scene.EndLyric();
            scene.Animate(p, new(80, 48), default, double.PositiveInfinity);
            Check(p.Reveal == 1, "ended lyric stays visible");
        }
        scene.Spawn("preview", default, 0, camera, false, 8);
        scene.BeginFrame(false, 20.25);
        scene.Animate(scene.Planes[^1], new(80, 48), default, double.PositiveInfinity);
        Check(scene.Planes[^1].Reveal == 0.5f, "preview uses entry age with or without a progress glint");
        Console.WriteLine("PASS  Synchronized reveal uses playback position, short and long duration clamps, preview uses FadeIn");
    }

    private static void CrystalRows(ImDrawListPtr list)
    {
        var mesh = new CrystalMesh();
        var camera = Release022.Camera(Vector3.Zero);
        var pose = new PlanePose(new(0, 0, -9), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        Span<PerspectivePlane.Vertex> a = stackalloc PerspectivePlane.Vertex[4];
        Span<PerspectivePlane.Vertex> b = stackalloc PerspectivePlane.Vertex[4];
        foreach (var (width, strips) in new[] { (2f, 10), (4f, 12), (8f, 14) })
        foreach (float bend in new[] { -0.8f, 0, 0.8f })
        foreach (bool mirrored in new[] { true, false })
        {
            const float split = 0.63f;
            mesh.Start(pose, width, 0.5f, pose.Center, Vector3.UnitZ, 1, new Random(17), pose.Up, bend, mirrored, split);
            Check(mesh.Count == 2 * strips, "independent bilingual blocks");
            float area = 0;
            for (int i = 0; i < strips; i++)
            {
                int cells = mesh.FirstColumn(i + 1) - mesh.FirstColumn(i);
                Check(cells >= 1, "every curved block has a column");
                for (int cell = 0; cell < cells; cell++)
                {
                    mesh.Sample(i, 0, camera, a, cell);
                    mesh.Sample(i + strips, 0, camera, b, cell);
                    Check(a[3] == b[0] && a[2] == b[1] && a[0].Uv.Y == 0 &&
                          a[3].Uv.Y == split * 0.5f && b[2].Uv.Y == 0.5f, "shared bilingual UV seam");
                    area += (a[1].Uv.X - a[0].Uv.X) * (b[2].Uv.Y - a[0].Uv.Y);
                    mesh.Sample(i, 0.4f, camera, a, cell);
                    mesh.Sample(i + strips, 0.4f, camera, b, cell);
                    Check(Vector3.Distance(a[3].Clip, b[0].Clip) > 0.001f, "rows move independently");
                }
            }
            Check(Math.Abs(area - 0.5f) < 1e-5f, "complete bilingual face atlas");
        }
        var texture = new ImTextureID(11UL);
        var brush = new ParticleBrush(ParticleShape.SoftDot, Vector3.One, Vector3.One, 1, null);
        mesh.Draw(list, camera, texture, 0.21f, 1, brush);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++) mesh.Draw(list, camera, texture, 0.21f, 1, brush);
        Check(GC.GetAllocatedBytesForCurrentThread() == before, "no per-frame managed allocation in crystal draw");
        Console.WriteLine("PASS  Bilingual seams and independent motion, full curved atlas coverage, zero managed allocations in crystal draw");
    }

    private static void Recovery()
    {
        var retry = new LookupRecovery();
        var empty = new Sheet("empty", []);
        void Start(double duration) => retry.Started(duration);
        retry.Reset();
        Start(180);
        Check(!retry.ShouldRestart(null, 182, true, 0) && retry.ShouldRestart(null, 182.01, true, 0), "duration correction threshold");
        Start(182.01);
        Check(retry.ShouldRestart(empty, 187, false, 1), "late duration after failure");
        Start(187);
        Check(!retry.ShouldRestart(null, 195, true, 2), "bounded duration corrections");
        retry.Finished(empty, 0);
        Check(!retry.ShouldRestart(empty, 187, false, 2999) && retry.ShouldRestart(empty, 187, false, 3000), "first backoff");
        Start(187);
        Check(!retry.ShouldRestart(empty, 187, true, 10000), "no overlapping retries");
        retry.Finished(empty, 3000);
        Check(!retry.ShouldRestart(empty, 187, false, 9999) && retry.ShouldRestart(empty, 187, false, 10000), "second backoff");
        Start(187);
        retry.Finished(empty, 10000);
        Check(!retry.ShouldRestart(empty, 187, false, 100000), "no third empty retry");
        foreach (var good in new[] { new Sheet("instrumental", [], true), new Sheet("synced", [new(0,"lyric","")]) })
        {
            retry.Reset();
            Start(0);
            retry.Finished(good, 1);
            Check(!retry.ShouldRestart(good, 220, false, 100000), "resolved sheet survives duration changes");
        }
        retry.Reset();
        Start(0);
        Check(retry.ShouldRestart(null, 220, true, 0), "fresh budget after track change or reload");
        Console.WriteLine("PASS  Late duration, jitter cap, bounded empty retries, manual reset and instrumental/success protection");
    }

    private static void Matching()
    {
        var track = new Track("app","Song","Artist","Album");
        var input = new[] { (116.0, "Song", "Artist"), (107.0, "Song", "Other"), (115.0, "Song", "Artist"),
                            (108.0, "Other", "Artist"), (109.0, "Song", "Artist"), (96.0, "Song", "Artist") };
        var lr = JsonSerializer.SerializeToElement(input.Select(c => new { duration = c.Item1, trackName = c.Item2,
            artistName = c.Item3, albumName = "Album", syncedLyrics = c.Item1.ToString("0") }));
        var ne = JsonSerializer.SerializeToElement(input.Select(c => new { duration = c.Item1 * 1000, name = c.Item2,
            artists = new[] { new { name = c.Item3 } }, id = (long)c.Item1 }));
        foreach (var (seconds, expected) in new[] { (100, 96), (88, 96), (131, 116), (132, 0) })
        {
            Check(LyricLibrary.SelectLrclib(lr, track, seconds)?.Original == (expected == 0 ? null : expected.ToString()) &&
                  LyricLibrary.NetEaseCandidates(ne, track, seconds).FirstOrDefault() == expected, "strict or closest within 15 seconds");
        }
        Check(LyricLibrary.SelectLrclib(lr, track with { Artist = "" }, 88) == null &&
              !LyricLibrary.NetEaseCandidates(ne, track with { Artist = "" }, 88).Any(), "artist required for relaxed match");
        Check(LyricLibrary.NetEaseCandidates(ne, track, 100).SequenceEqual(new long[] {96,109}),
              "strict result before the single closest fallback");
        var boundary = new[] { new { name = "Song", trackName = "Song", artistName = "Artist", albumName = "Album",
            syncedLyrics = "album", artists = new[] { new { name = "Artist" } }, duration = 105, id = 1 },
            new { name = "Song", trackName = "Song", artistName = "Artist", albumName = "", syncedLyrics = "strict",
            artists = new[] { new { name = "Artist" } }, duration = 104, id = 2 } };
        Check(LyricLibrary.SelectLrclib(JsonSerializer.SerializeToElement(boundary), track, 100)?.Original == "strict",
              "LRCLIB four-second strict window takes precedence over matching album");
        var ms = JsonSerializer.SerializeToElement(boundary.Select(x => new { x.id, x.name, x.artists, duration = 1000 * x.duration }));
        Check(LyricLibrary.NetEaseCandidates(ms, track, 100).SequenceEqual(new long[] {1,2}),
              "NetEase five-second strict window retains provider order");
        Console.WriteLine("PASS  LRCLIB and NetEase strict preference, closest matching title/artist and inclusive 15-second limit");
    }
}
