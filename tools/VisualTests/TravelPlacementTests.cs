using System.Numerics;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Rendering;

internal static class TravelPlacementTests
{
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    private sealed class Walk
    {
        internal readonly Configuration Config = new() { Placement = SpawnMode.CameraFront, Hover = false };
        internal readonly WorldScene Scene;
        internal Vector3 Feet;
        internal double Time = 10;
        internal CameraFrame Camera => Release022.Camera(Feet + new Vector3(0, 2, 8));

        internal Walk()
        {
            Scene = new(null!, Config);
            Step(default, 0);
        }

        internal void Step(Vector3 delta, double dt, bool flight = false, bool gpose = false, bool frozen = false)
        {
            Time += dt;
            Feet += delta;
            Scene.BeginFrame(frozen, Time);
            Scene.TrackMovement(Feet, Camera, flight, gpose);
        }

        internal void Move(Vector3 velocity, int fps = 60, bool flight = false, int repeats = 1)
        {
            for (int i = 1; i <= fps; ++i)
                Step(i % repeats == 0 ? velocity * repeats / fps : default, 1d / fps, flight);
        }

        internal Vector3 Spawn(double? seconds = 3, float yaw = MathF.PI)
        {
            Scene.Spawn("Across the sky", Feet, yaw, Camera, false, 4, synced: true, remainingSeconds: seconds);
            return Scene.Planes[^1].Center - Feet - Vector3.UnitY * Config.Elevation;
        }
    }

    internal static void Run()
    {
        Timing();
        Flight();
        Interruptions();
        Modes();
        FanContact();
    }

    private static void Timing()
    {
        var sheet = Lrc.Parse("test", "[00:01]First\n[00:05]Next");
        Check(sheet.Timing(0, 2, 2, 8) == (4, 1.5) && sheet.Timing(0, 2, 1, 8) == (4, 3) &&
              sheet.Timing(1, 6, 1, 8) == (8, (double?)null) && sheet.Timing(0, 2, 0, 8).RemainingSeconds == null,
              "remaining real seconds after seek, playback speed and last-line fallback");
        foreach (int fps in new[] { 20, 30, 60, 144, 240 })
        {
            float Distance(float speed, double? time = 3)
            {
                var walk = new Walk();
                walk.Move(-Vector3.UnitZ * speed, fps);
                return -walk.Spawn(time).Z;
            }
            Check(Distance(0) == 14 && Math.Abs(Distance(2) - 7) < 0.01f &&
                  Math.Abs(Distance(6) - 18) < 0.01f && Math.Abs(Distance(8) - 24) < 0.01f &&
                  Math.Abs(Distance(11) - 33) < 0.01f, $"walk/run/sprint/ride at {fps} fps");
            Check(Math.Abs(Distance(8, 1.5) - 12) < 0.01f && Math.Abs(Distance(8, 0.05) - 7.2f) < 0.01f &&
                  Distance(20, 100) == 35 && Math.Abs(Distance(6, null) - 14) < 0.01f,
                  "time alignment and bounded short, long, unsynced lines");
        }
        var repeated = new Walk();
        repeated.Move(new(0, 0, -12), 240, repeats: 4);
        Check(Math.Abs(repeated.Spawn(2).Z + 24) < 0.02f, "60 position updates at 240 fps");
        var card = repeated.Scene.Planes[^1];
        repeated.Config.Dynamics = new() { Interaction = InteractionMode.WaterRipple };
        for (int i = 1; i <= 490; ++i)
        {
            repeated.Step(i % 4 == 0 ? new(0, 0, -0.2f) : default, 1d / 240);
            repeated.Scene.Animate(card, new(180, 100), repeated.Feet, double.PositiveInfinity);
        }
        Check(card.RippleBorn - card.Born is > 1.95 and <= 2.01, "repeated render frames keep real path collisions");
        Console.WriteLine("PASS  Adaptive distance at 20-240 fps, repeated frames, seek/rate and short/long/untimed phrases");
    }

    private static void Flight()
    {
        foreach (float vertical in new[] { -5f, 5f })
        {
            var walk = new Walk();
            var velocity = new Vector3(0, vertical, -10);
            walk.Move(velocity, flight: true);
            Check(Vector3.Distance(walk.Spawn(2), velocity * 2) < 0.01f, "climbing and descending follow the trajectory");
            walk.Step(new(0, 0, -0.1f), 0.01);
            Check(Math.Abs(walk.Spawn().Y) < 0.001f, "landing drops vertical prediction");
            var jump = new Walk();
            jump.Move(velocity);
            Check(Math.Abs(jump.Spawn().Y) < 0.001f, "ground jump ignored");
            var lift = new Walk();
            lift.Move(Vector3.UnitY * vertical, flight: true);
            var slot = lift.Spawn(2);
            Check(Math.Abs(slot.Y - 2 * vertical) < 0.01f && slot.Z <= -3, "vertical flight retains forward clearance");
        }
        Console.WriteLine("PASS  Uphill, downhill and vertical flight, landing and ground jump isolation");
    }

    private static void Interruptions()
    {
        var walk = new Walk();
        var velocity = new Vector3(0, 0, -8);
        walk.Move(velocity);
        walk.Spawn();
        var plane = walk.Scene.Planes.Single();
        var center = plane.Center;
        for (int i = 0; i < 9; i++) walk.Step(default, 1d / 60);
        Check(walk.Spawn().Z == -14 && plane.Center == center, "stop returns to base without dragging old lyrics");
        walk.Move(velocity);
        walk.Scene.Clear(keepMovement: true);
        Check(Math.Abs(walk.Spawn().Z + 24) < 0.01f, "seek retains speed");
        walk.Move(-velocity);
        Check(walk.Spawn().Z == -14, "reversing cannot move a camera-front card behind the player");
        walk.Config.Placement = SpawnMode.PlayerFront;
        Check(Math.Abs(walk.Spawn(yaw: 0).Z - 24) < 0.01f, "actor heading after reversal");
        walk.Config.Placement = SpawnMode.CameraFront;
        foreach (var interruption in new[] { "teleport", "stall", "freeze", "gpose", "clear", "off" })
        {
            walk.Move(velocity);
            switch (interruption)
            {
                case "teleport": walk.Step(new(0, 0, -25), 0.016); break;
                case "stall": walk.Step(velocity, 1); break;
                case "freeze": walk.Step(default, 0.016, frozen: true); walk.Step(default, 0.016); break;
                case "gpose": walk.Step(default, 0.016, gpose: true); break;
                case "clear": walk.Scene.Clear(); break;
                case "off": walk.Config.AdaptToMovement = false; break;
            }
            Check(Math.Abs(walk.Spawn().Z + 14) < 0.001f, interruption + " resets prediction");
        }
        Console.WriteLine("PASS  Stop, reversal, seek, teleport, frame gap, GPose, freeze, scene clear and opt-out");
    }

    private static void Modes()
    {
        var old = JsonConvert.DeserializeObject<Configuration>("""{"Version":13,"Distance":18}""")!;
        Check(old.AdaptToMovement && old.Distance == 18, "existing manual distance kept");
        old.AdaptToMovement = false;
        Check(!JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(old))!.AdaptToMovement, "opt-out persists");
        var walk = new Walk();
        walk.Move(new(0, 0, -10));
        foreach (var anchor in new[] { WorldAnchorMode.Elastic, WorldAnchorMode.Stage })
        {
            walk.Config.WorldAnchor = anchor;
            Check(!walk.Config.SupportsMovement && walk.Spawn().Z == -14, "unchanged " + anchor);
        }
        walk.Config.WorldAnchor = WorldAnchorMode.World;
        walk.Config.RandomDistanceRange = walk.Config.RandomElevationRange = 0;
        walk.Config.Placement = SpawnMode.Around360;
        Check(Math.Abs(walk.Spawn().Length() - 14) < 0.001f, "full circle keeps its radius");
        walk.Config.Placement = SpawnMode.OverheadRing;
        Check(walk.Spawn().Length() < 4, "ring stays close");
        walk.Config.Placement = SpawnMode.TrailPath;
        walk.Scene.Clear(keepMovement: true);
        var ahead = walk.Spawn(2);
        var beside = walk.Spawn(2);
        Check(Math.Abs(ahead.Z + 20) < 0.01f && ahead.X >= 3 && beside.X <= -3 && beside.Z >= -2.5f,
              "roadside lead, alternating lanes and adjacent slots");
        Console.WriteLine("PASS  Legacy settings, persisted opt-out, elastic/stage/ring/360 isolation and roadside lead");
    }

    private static void FanContact()
    {
        var walk = new Walk();
        var c = walk.Config;
        c.Placement = SpawnMode.ForwardFan;
        c.RandomSpreadDeg = 66.235f;
        c.RandomDistanceRange = 4.788f;
        c.RandomElevationRange = 1.017f;
        c.Distance = 13.47f;
        c.Elevation = 2.24f;
        c.TextHeight = 0.64f;
        c.Hover = true;
        c.EntryEffect = EntryEffect.SweepReveal;
        c.Dynamics = new() { Interaction = InteractionMode.WaterRipple };
        var velocity = new Vector3(6, 0, -8);
        walk.Move(velocity);
        var temp = Directory.CreateTempSubdirectory("WorldLyrics-travel-");
        try
        {
            using var fonts = new FontCatalog(temp.FullName);
            var glyph = TextRaster.Make("Across the sky", null, new Ink(c), fonts, default).GlyphSize;
            for (int test = 0; test < 32; ++test)
            {
                var offset = walk.Spawn(2.5);
                var p = walk.Scene.Planes[^1];
                var center = p.Center;
                Check(Vector3.Distance(offset, velocity * 2.5f) < 0.6f, "fast diagonal movement keeps the fan near the path");
                for (int i = 1; i <= 158; ++i)
                {
                    walk.Step(velocity / 60, 1d / 60);
                    walk.Scene.UpdateLyric(1.5 + i / 60d, false);
                    walk.Scene.Animate(p, glyph, walk.Feet, double.PositiveInfinity);
                }
                Check(p.Center == center && p.RippleBorn - p.Created is > 2.38 and < 2.62 &&
                      p.SweepDuration == 4 && p.PlaybackElapsed > 4,
                      $"contact near line end at {p.RippleBorn - p.Created:F3}s, offset {offset}, glyph {glyph}");
            }
        }
        finally { temp.Delete(recursive: true); }
        Console.WriteLine("PASS  32 diagonal fan placements, real glyph bounds, fixed world centers and ripple contact near phrase end");
    }
}
