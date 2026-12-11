using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class AdaptiveWorldTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    internal static void Run(ImDrawListPtr list)
    {
        ConfigCompatibility();
        VerticalLighting(list);
        var temp = Directory.CreateTempSubdirectory("WorldLyrics-lifestyle-");
        try
        {
            using var fonts = new FontCatalog(temp.FullName);
            Render(list, fonts);
            SideOrnamentLifestyle(list, fonts);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void VerticalLighting(ImDrawListPtr list)
    {
        var cam = Release022.Camera(Vector3.Zero);
        var center = new Vector3(0, 0, -9);
        var normal = Vector3.Normalize(new Vector3(0.42f, 0, 1));
        var baseline = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, normal)) * 3;
        const float reveal = 0.57f;
        foreach (bool flip in new[] { false, true })
        foreach (var direction in Enum.GetValues<SweepDirection>())
        {
            var right = flip ? -baseline : baseline;
            var wave = new RippleField { Size = new(6, 2), Curvature = flip ? -0.65f : 0.65f };
            ImDrawVert[] Paint(Vector3 layer, uint tint, GlyphLighting light)
            {
                int start = list.VtxBuffer.Size;
                PerspectivePlane.DrawPlane(list, cam, new ImTextureID(1), layer, right, Vector3.UnitY,
                    Vector2.Zero, TextRaster.FaceUvMax,
                    tint, wave, normal, flip: flip, reveal: reveal, direction: direction, lighting: light);
                return Enumerable.Range(start, list.VtxBuffer.Size - start).Select(i => list.VtxBuffer[i]).ToArray();
            }
            var poor = new GlyphLighting(LifestyleCue.Poor, 0.43f);
            foreach (bool extrusion in new[] { false, true })
            {
                uint tint = extrusion ? 0x806080a0u : 0xffffffffu;
                var shaded = Paint(extrusion ? center - normal * 0.30f : center, tint, poor);
                Check(shaded.Length != 0 && shaded.All(v =>
                    Math.Abs((int)(v.Col & 255) - (int)((tint & 255) * poor.Shade(v.Uv.X))) <= 1) &&
                    shaded.Any(v => (v.Col & 255) <= (tint & 255) * 0.40f), "deeper poor RGB (~62% drop) on curved face and extrusion");
            }
        }
        Console.WriteLine("PASS  Deeper poor RGB shading (~62% drop) on curved front/back faces and extrusion");
    }

    private static void ConfigCompatibility()
    {
        var c = JsonConvert.DeserializeObject<Configuration>(
            """{"Version":10,"PresetName":"旧预设","Particles":false,"AdaptiveDaylight":true,"DaylightIntensity":0.75}""")!;
        var code = StyleShare.Export(c);
        var ink = new Ink(c);
        Check(c.Migrate() && !c.Migrate() && c.HqCelebration == InteractionMode.Shatter &&
              !c.LifestyleEffects && c.CraftEffects && c.FishingEffects && c.GatheringEffects, "legacy config defaults");
        c.LifestyleEffects = true;
        c.HqCelebration = InteractionMode.Crystal;
        Check(c.Migrate() && !c.Migrate() && c.HqCelebration == InteractionMode.Shatter &&
              c.PresetName == "旧预设" && StyleShare.Export(c) == code && ink.Matches(c), "repair without changing preset, share or ink");
        Console.WriteLine("PASS  Lifestyle config compatibility and legacy daylight JSON tolerance");
    }

    private static void Render(ImDrawListPtr list, FontCatalog fonts)
    {
        int uploads = 0;
        using var cache = new TextureCache(_ =>
        {
            uploads++;
            var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
            ((Release023.Wrap)(object)wrap).Released = () => { };
            return wrap;
        }, ex => throw ex, fonts);
        var c = new Configuration { LifestyleEffects = true, LyricSweep = false, Particles = false, Hover = false,
            Extrusion = true, Raster = new() { Shadow = true }, OccludeByGameWindows = false, Placement = SpawnMode.CameraFront, Hold = 30 };
        var scene = new WorldScene(cache, c);
        var cam = Release022.Camera(Vector3.Zero);
        scene.BeginFrame(false, 100);
        scene.SetLifestyleContext(Lifestyle.Craft, cam);
        scene.ApplyLifestyleCue(LifestyleCue.HighQuality);
        scene.Spawn("test", default, 0, cam, false, synced: true);
        var p = scene.Planes.Single();
        scene.BeginFrame(false, 101);
        ImDrawVert[] Draw()
        {
            int start = list.VtxBuffer.Size;
            scene.Draw(cam, default);
            return Enumerable.Range(start, list.VtxBuffer.Size - start).Select(i => list.VtxBuffer[i]).ToArray();
        }
        var timer = Stopwatch.StartNew();
        while (Draw().Length == 0)
        {
            if (timer.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for lifestyle test face");
            Thread.Sleep(1);
        }
        var baseFace = Draw();
        int count = baseFace.Length;
        c.LyricSweep = true;
        p.SweepDuration = 4;
        var litFace = Draw();
        Check(litFace.Length > count, "fixture has an active lyric sweep");
        c.LyricSweep = false;
        p.SweepDuration = 0;
        c.Particles = true;
        var withStars = Draw();
        Check(withStars.Length > count && withStars.Take(count).SequenceEqual(baseFace) && uploads == 1,
              "visible ambient stars surround original face with one texture upload");
        c.Particles = false;
        scene.SetLifestyleContext(Lifestyle.Craft, cam with { ViewProjection = default });
        scene.ApplyLifestyleCue(LifestyleCue.Excellent);
        Check(p.Feedback.Condition == default, "ignore offscreen lyric");
        scene.SetLifestyleContext(Lifestyle.Craft, cam);
        scene.ApplyLifestyleCue(LifestyleCue.Step | LifestyleCue.Gather | LifestyleCue.Finished);
        Check(Draw().SequenceEqual(baseFace), "ordinary activities leave every vertex alone");

        // All legacy lifestyle particles are removed: with Decoration == None, non-Poor craft/gather/catch cues emit zero extra vertices.
        foreach (var pureCue in new[] { LifestyleCue.Good, LifestyleCue.Excellent, LifestyleCue.Expert, LifestyleCue.HighQuality })
        {
            scene.ApplyLifestyleCue(pureCue);
            scene.BeginFrame(false, scene.Time + 0.12);
            Check(Draw().SequenceEqual(baseFace), "craft cue emits zero lifestyle particles and leaves text untouched: " + pureCue);
        }
        scene.BeginFrame(false, 104.00);
        scene.ApplyLifestyleCue(LifestyleCue.Poor);
        scene.BeginFrame(false, 104.43);
        var dark = Draw();
        Check(p.Feedback.Ball == LifestyleCue.Poor && dark.All(v => v.Uv.Y <= 0.5f) &&
              dark.Any(v => (v.Col & 255) is >= 90 and <= 115 && (v.Col >> 24) > 150) &&
              !p.Wave.HasImpact, "poor deepens face & extrusion darkening (~62% drop) with zero particles");
        scene.BeginFrame(false, 105.75);
        var darkPulse2 = Draw();
        Check(darkPulse2.Any(v => (v.Col & 255) < 165 && (v.Col >> 24) > 150), "poor sustains ongoing dim pulse");
        scene.ApplyLifestyleCue(LifestyleCue.Normal);
        Check(Draw().SequenceEqual(baseFace), "white orb immediately restores original face");

        scene.SetLifestyleContext(Lifestyle.Gather, cam);
        scene.ApplyLifestyleCue(LifestyleCue.MultipleItems);
        scene.BeginFrame(false, 105.80);
        scene.ApplyLifestyleCue(LifestyleCue.IntegrityRestored);
        Check(Math.Abs(p.Feedback.Lift.Born - p.Feedback.Converge.Born - 0.16) < 1e-6, "inventory-first gather stagger");
        scene.BeginFrame(false, 106.02);
        Check(p.Feedback.Lift.Active(scene.Time) && p.Feedback.Converge.Active(scene.Time) &&
              Draw().SequenceEqual(baseFace), "gather cues emit zero lifestyle particles and leave text untouched");
        scene.ApplyLifestyleCue(LifestyleCue.GatherCollectable);
        Check(p.Feedback.Finish.Active(scene.Time) && p.Feedback.Premium && Draw().SequenceEqual(baseFace) &&
              p.Recipe == null && p.Burst == null && double.IsPositiveInfinity(p.Exit),
              "collectable cue records finale state with zero particle burst");
        scene.SetLifestyleContext(Lifestyle.None, default);
        Check(Draw().SequenceEqual(baseFace) && !p.Wave.HasImpact, "leave activity restores original face");

        scene.SetLifestyleContext(Lifestyle.Fish, cam);
        c.Dynamics = c.Dynamics with { RippleStrength = 1, Interaction = InteractionMode.None };
        scene.ApplyLifestyleCue(LifestyleCue.Bite);
        scene.BeginFrame(false, 106.15);
        Check(Draw().SequenceEqual(baseFace) && !p.Wave.HasImpact && p.Feedback.HoldingBite && p.Feedback.Bite.Active(scene.Time),
              "fishing bite keeps lyric mesh flat and pure while holding side-ornament bite state");
        scene.BeginFrame(false, 107.25);
        Check(Draw().SequenceEqual(baseFace) && p.Feedback.HoldingBite && Math.Abs(p.Feedback.BiteGain - 0.75f) < 1e-5f,
              "unhooked bite sustains 1.10s Rhythm-A pulse state without text distortion");
        scene.SetFishingBiteHold(false);
        Check(!p.Feedback.HoldingBite && p.Feedback.Bite == default, "hooking immediately stops bite hold state");
        scene.ApplyLifestyleCue(LifestyleCue.Catch);
        Check(Draw().SequenceEqual(baseFace) && p.Feedback.Lighting(scene.Time) == default,
              "fishing catch leaves lyric text pure and emits zero particles");

        scene.BeginFrame(true, 108.10);
        var saved = scene.CaptureScene(p.Basis).Lines.Single();
        Check(saved.Burst == null && saved.RippleAge == null, "frozen scene shares omit lifestyle overlays");
        scene.ApplyLifestyleCue(LifestyleCue.Bite | LifestyleCue.HighQuality);
        Check(Draw().Length == count && p.Feedback.Bite == default && uploads == 1, "freeze clears feedback");
        scene.BeginFrame(false, 108.35);
        scene.SetLifestyleContext(Lifestyle.Fish, cam);
        scene.ApplyLifestyleCue(LifestyleCue.Bite);
        scene.SetLifestyleContext(Lifestyle.None, cam);
        scene.ApplyLifestyleCue(LifestyleCue.Good);
        Check(p.Feedback.Bite == default && p.Feedback.Condition == default, "None context gates events");

        scene.Spawn("test", new(2, 0, 0), 0, cam, false);
        var secondPlane = scene.Planes.Last();
        scene.BeginFrame(false, 110.25);
        Draw();
        scene.SetLifestyleContext(Lifestyle.Craft, cam);
        scene.ApplyLifestyleCue(LifestyleCue.Good);
        Check(p.Feedback.Ball == LifestyleCue.Good && secondPlane.Feedback.Ball == LifestyleCue.Good,
              "all visible lyrics receive crafting state simultaneously");
        scene.ApplyLifestyleCue(LifestyleCue.HighQuality);
        Check(p.Feedback.Finish.Active(scene.Time) && secondPlane.Feedback.Finish.Active(scene.Time) &&
              p.Feedback.Golden && secondPlane.Feedback.Golden,
              "all visible lyrics receive HQ finale state simultaneously");
        scene.Clear();
        scene.BeginFrame(false, 112);
        scene.SetLifestyleContext(Lifestyle.Craft, cam);
        scene.Spawn("♪ Title — Stream", new(-2, 0, 0), 0, cam, true);
        scene.SpawnPattern(new(2, 0, 0), 0, cam);
        var titlePlane = scene.Planes[0];
        var patternPlane = scene.Planes[1];
        scene.ApplyLifestyleCue(LifestyleCue.Good);
        Check(titlePlane.Feedback.Ball == LifestyleCue.Good && patternPlane.Feedback.Ball == default,
            "ambient title receives lifestyle cues when no synced lyric exists, while pattern cards stay excluded");
        scene.Spawn("synced line", default, 0, cam, false, synced: true);
        var syncedPlane = scene.Planes[2];
        scene.BeginFrame(false, 112.1);
        scene.ApplyLifestyleCue(LifestyleCue.Excellent);
        Check(syncedPlane.Feedback.Ball == LifestyleCue.Excellent && titlePlane.Feedback.Ball == LifestyleCue.Good,
            "synced lyric takes priority over ambient title");
        p = syncedPlane;
        c.LifestyleEffects = false;
        scene.SetLifestyleContext(Lifestyle.Craft, cam);
        scene.ApplyLifestyleCue(LifestyleCue.MultipleItems);
        Check(p.Feedback.Lift == default, "master switch gates external triggers");
        scene.Clear();
        Console.WriteLine("PASS  Particle-only ET vertices, zero legacy lifestyle particles, untouched glyphs and sweep, single texture upload");
    }

    private static void SideOrnamentLifestyle(ImDrawListPtr list, FontCatalog fonts)
    {
        int ornamentUploads = 0, releasedOrnaments = 0;
        var cache = new TextureCache(pixels =>
        {
            bool isOrnament = pixels.Width == SideOrnament.ZoneWidth && pixels.Height == SideOrnament.AtlasHeight;
            if (isOrnament) ornamentUploads++;
            var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
            ((Release023.Wrap)(object)wrap).Released = () => { if (isOrnament) releasedOrnaments++; };
            return wrap;
        }, ex => throw ex, fonts);
        try
        {
            var c = new Configuration
            {
                LifestyleEffects = true, LyricSweep = false, Particles = false, Hover = false,
                Extrusion = true, OccludeByGameWindows = false, Placement = SpawnMode.CameraFront, Hold = 30,
                Raster = new() { Decoration = DecorationKind.None, DecorationOpacity = 0.45f },
            };
            var scene = new WorldScene(cache, c);
            var cam = Release022.Camera(Vector3.Zero);
            scene.BeginFrame(false, 200);
            scene.Spawn("Through the sunlit tide", default, 0, cam, false, synced: true, translation: "穿过日光潮汐");
            scene.BeginFrame(false, 201);

            ImDrawVert[] DrawFrame()
            {
                int start = list.VtxBuffer.Size;
                scene.Draw(cam, default);
                return Enumerable.Range(start, list.VtxBuffer.Size - start).Select(i => list.VtxBuffer[i]).ToArray();
            }

            var sw = Stopwatch.StartNew();
            while (DrawFrame().Length == 0)
            {
                if (sw.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for bilingual ornament test card");
                Thread.Sleep(1);
            }
            var plainTextVertices = DrawFrame();
            int textCount = plainTextVertices.Length;
            float textCenterX = cam.ScreenCenter.X;

            // Verify Single-Side (S1, S3) vs Dual-Side (B, C, D) 3D placement and pure untouched text vertices.
            foreach (var kind in new[]
            {
                DecorationKind.OrbitalSingle, DecorationKind.OnsetSingle,
                DecorationKind.OrbitalDual, DecorationKind.TuningPinDual, DecorationKind.ResonanceDual,
            })
            {
                c.Raster = c.Raster with { Decoration = kind, DecorationOpacity = 0.45f };
                scene.RefreshInk();
                sw.Restart();
                ImDrawVert[] frame;
                while ((frame = DrawFrame()).Length <= textCount)
                {
                    if (sw.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for ornament switch " + kind);
                    Thread.Sleep(1);
                }
                Check(frame.Length > textCount && frame.Take(textCount).SequenceEqual(plainTextVertices),
                      "lyric text vertices stay 100% pure with " + kind);
                var ornVerts = frame.Skip(textCount).ToArray();
                bool isDual = kind >= DecorationKind.OrbitalDual;
                bool hasLeft = ornVerts.Any(v => v.Pos.X < textCenterX - 20f);
                bool hasRight = ornVerts.Any(v => v.Pos.X > textCenterX + 20f);
                Check(hasLeft && hasRight == isDual,
                      $"expected left=true right={isDual} placement for {kind} (got left={hasLeft}, right={hasRight})");
            }
            Check(ornamentUploads == 5, "each of the five side ornaments uploads once lazily");

            // Verify ReadableBackface keeps single-side ornaments on the reading-left edge of the flipped card.
            c.Raster = c.Raster with { Decoration = DecorationKind.OrbitalSingle, DecorationOpacity = 0.5f };
            scene.RefreshInk();
            sw.Restart();
            while (DrawFrame().Length == 0)
            {
                if (sw.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for single-side backface test");
                Thread.Sleep(1);
            }
            var plane = scene.Planes.Single();
            var behindEye = plane.Center - plane.Normal * 12f;
            var backView = Matrix4x4.CreateLookAt(behindEye, plane.Center, Vector3.UnitY);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.1f, 120f);
            var backCam = new CameraFrame(behindEye, Vector3.Normalize(plane.Center - behindEye), backView * proj, new(640, 360), new(640, 360));
            int backStart = list.VtxBuffer.Size;
            scene.Draw(backCam, default);
            var backVerts = Enumerable.Range(backStart, list.VtxBuffer.Size - backStart).Select(i => list.VtxBuffer[i]).ToArray();
            var backOrn = backVerts.Skip(textCount).ToArray();
            Check(backOrn.Length > 0 && backOrn.All(v => v.Pos.X < backCam.ScreenCenter.X),
                  "ReadableBackface keeps single-side ornament strictly on the reading-left edge");

            // Verify zero-opacity silent mode + full Crafting & Gathering state ignition and immediate stop.
            c.Raster = c.Raster with { Decoration = DecorationKind.OrbitalDual, DecorationOpacity = 0f };
            scene.RefreshInk();
            sw.Restart();
            while (DrawFrame().Length == 0)
            {
                if (sw.Elapsed.TotalSeconds > 5) throw new TimeoutException("waiting for zero-opacity silent test");
                Thread.Sleep(1);
            }
            Check(DrawFrame().Length == textCount, "zero silent opacity hides ornament completely when idle");

            ImDrawVert[] OrnBody()
            {
                var activeRaster = c.Raster;
                c.Raster = activeRaster with { Decoration = DecorationKind.None };
                var textOnly = DrawFrame();
                c.Raster = activeRaster;
                var combined = DrawFrame();
                int ornLen = combined.Length - textOnly.Length;
                Check(ornLen >= 0, "ornament never removes vertices");
                if (ornLen == 0)
                {
                    Check(combined.SequenceEqual(textOnly), "quiet ornament frame matches undecorated frame");
                    return [];
                }
                int prefix = 0;
                while (prefix < textOnly.Length && combined[prefix].Equals(textOnly[prefix])) prefix++;
                int suffix = textOnly.Length - prefix;
                Check(prefix >= textCount &&
                      combined.AsSpan(combined.Length - suffix, suffix).SequenceEqual(textOnly.AsSpan(prefix, suffix)),
                      "ornament preserves all lyric text and particle vertices verbatim");
                return combined.Skip(prefix).Take(ornLen)
                    .Where(v => v.Uv.Y >= SideOrnament.BodyUvMin.Y && v.Uv.Y <= SideOrnament.BodyUvMax.Y)
                    .ToArray();
            }

            scene.SetLifestyleContext(Lifestyle.Craft, cam);
            // Red Good orb
            scene.ApplyLifestyleCue(LifestyleCue.Good);
            scene.BeginFrame(false, 201.10);
            var redOrn = OrnBody();
            Check(redOrn.Length > 0 && redOrn.Any(v => (v.Col & 255) > 220 && ((v.Col >> 8) & 255) < 120 && ((v.Col >> 16) & 255) < 120),
                  "red orb ignites side ornament crimson while text remains untouched");
            // White Normal orb stops immediately
            scene.ApplyLifestyleCue(LifestyleCue.Normal);
            scene.BeginFrame(false, 202.80);
            Check(OrnBody().Length == 0, "white Normal orb immediately quiets side ornament");

            // Rainbow Excellent orb (multi-stop vertical spectrum)
            scene.ApplyLifestyleCue(LifestyleCue.Excellent);
            scene.BeginFrame(false, 202.95);
            var rainbowBody = OrnBody().Select(v => v.Col & 0x00FFFFFFu).Distinct().Count();
            Check(rainbowBody >= 5, $"excellent orb flows prismatic rainbow across ornament vertices (got {rainbowBody} stops)");

            // Expert cool cyan orb
            scene.ApplyLifestyleCue(LifestyleCue.Expert);
            scene.BeginFrame(false, 203.20);
            var cyanOrn = OrnBody();
            Check(cyanOrn.Length > 0 && cyanOrn.Any(v => ((v.Col >> 16) & 255) > 220 && (v.Col & 255) < 130),
                  "expert functional orb lights cool sapphire-cyan side ornament");

            // Black Poor orb
            scene.ApplyLifestyleCue(LifestyleCue.Poor);
            scene.BeginFrame(false, 203.45);
            var poorOrn = OrnBody();
            Check(poorOrn.Length > 0 && poorOrn.All(v => (v.Col & 255) < 120 && ((v.Col >> 8) & 255) < 120),
                  "poor black orb dims side ornament into smoked obsidian");

            // NQ Finished stops held orb immediately
            scene.ApplyLifestyleCue(LifestyleCue.Finished);
            scene.BeginFrame(false, 203.60);
            Check(OrnBody().Length == 0, "NQ craft finish stops held orb pulse immediately");

            // HQ Gold completion finale
            scene.ApplyLifestyleCue(LifestyleCue.HighQuality);
            scene.BeginFrame(false, 203.75);
            var goldOrn = OrnBody();
            Check(goldOrn.Length > 0 && goldOrn.Any(v => (v.Col & 255) > 230 && ((v.Col >> 8) & 255) > 180 && ((v.Col >> 16) & 255) < 120),
                  "HQ craft finale lights champagne-gold side ornament");

            // Gathering states: IntegrityRestored (Emerald), MultipleItems (Citrine upward wave), GatherCollectable (Amethyst)
            scene.BeginFrame(false, 206.00);
            scene.SetLifestyleContext(Lifestyle.Gather, cam);
            scene.ApplyLifestyleCue(LifestyleCue.IntegrityRestored);
            scene.BeginFrame(false, 206.20);
            var emeraldOrn = OrnBody();
            Check(emeraldOrn.Length > 0 && emeraldOrn.Any(v => ((v.Col >> 8) & 255) > 210 && (v.Col & 255) < 120),
                  "durability restore lights emerald-jade side ornament");

            scene.BeginFrame(false, 207.20);
            scene.ApplyLifestyleCue(LifestyleCue.MultipleItems);
            scene.BeginFrame(false, 207.55);
            var liftOrn = OrnBody();
            Check(liftOrn.Length > 0 && liftOrn.Select(v => v.Col & 0x00FFFFFFu).Distinct().Count() == 1 &&
                  liftOrn.Any(v => (v.Col & 255) > 235 && ((v.Col >> 8) & 255) > 180 && ((v.Col >> 16) & 255) < 100),
                  "multi-yield gather lights uniform whole-ornament citrine pulse without scanning band");

            scene.ApplyLifestyleCue(LifestyleCue.GatherCollectable);
            scene.BeginFrame(false, 207.75);
            var collectOrn = OrnBody();
            Check(collectOrn.Length > 0 && collectOrn.Any(v => ((v.Col >> 16) & 255) > 220 && (v.Col & 255) > 170 && ((v.Col >> 8) & 255) < 160),
                  "collectable gather flares amethyst-crystal side ornament");

            // Fishing bite (Mother-of-Pearl sustained pulse, immediate stop on hook) -> Catch / PremiumFish (Transition A)
            scene.BeginFrame(false, 209.50);
            scene.SetLifestyleContext(Lifestyle.Fish, cam);
            scene.ApplyLifestyleCue(LifestyleCue.Bite);
            scene.BeginFrame(false, 209.58);
            var pearlBite = OrnBody();
            Check(pearlBite.Length > 0 && !plane.Wave.HasImpact &&
                  pearlBite.All(v => (v.Col & 255) > 245 && ((v.Col >> 8) & 255) > 235 && ((v.Col >> 16) & 255) > 215 && (v.Col >> 24) > 220),
                  "fishing bite ignites Mother-of-Pearl side-ornament pulse while keeping lyric mesh unwarped");
            scene.BeginFrame(false, 210.68);
            Check(OrnBody().Length > 0, "unhooked fishing bite sustains 1.10s pearl pulse");
            scene.SetFishingBiteHold(false);
            scene.BeginFrame(false, 210.72);
            Check(OrnBody().Length == 0, "hooking immediately stops pearl bite pulse");

            scene.ApplyLifestyleCue(LifestyleCue.Catch);
            scene.BeginFrame(false, 210.88);
            var normalFishOrn = OrnBody();
            Check(normalFishOrn.Length > 0 && normalFishOrn.Any(v => ((v.Col >> 16) & 255) > 215 && ((v.Col >> 8) & 255) > 195 && (v.Col & 255) < 140),
                  "ordinary fish catch transitions to clear ocean-blue shimmer");

            scene.ApplyLifestyleCue(LifestyleCue.PremiumFish);
            scene.BeginFrame(false, 211.05);
            var fishOrn = OrnBody();
            Check(fishOrn.Length > 0 && fishOrn.Any(v => ((v.Col >> 8) & 255) > 220 && ((v.Col >> 16) & 255) > 200 && (v.Col & 255) < 140),
                  "premium fish catch lights sea-aquamarine side ornament with zero particles");

            // Zero managed heap allocation check on steady-state SideOrnament evaluation + 3D mesh draw
            _ = DrawFrame();
            var hotState = SideOrnament.EvaluateState(plane.Feedback, scene.Time, c.Raster, true);
            SideOrnament.Draw(list, cam, new ImTextureID(1), plane, plane.Pose.Center, plane.Pose.Right, plane.Pose.Up,
                              false, c.Raster, hotState, SweepDirection.CenterOut);
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            var hotState2 = SideOrnament.EvaluateState(plane.Feedback, scene.Time, c.Raster, true);
            SideOrnament.Draw(list, cam, new ImTextureID(1), plane, plane.Pose.Center, plane.Pose.Right, plane.Pose.Up,
                              false, c.Raster, hotState2, SweepDirection.CenterOut);
            long afterBytes = GC.GetAllocatedBytesForCurrentThread();
            Check(afterBytes - beforeBytes == 0, $"zero managed bytes allocated during SideOrnament draw (got {afterBytes - beforeBytes})");
        }
        finally
        {
            cache.Dispose();
        }
        Check(releasedOrnaments == 5, "TextureCache.Dispose releases all five uploaded ornament textures");
        Console.WriteLine("PASS  Five 3-zone side ornaments: single/dual 3D placement, backface left-anchor, all craft/gather pulses and zero-alloc draw");
    }
}
