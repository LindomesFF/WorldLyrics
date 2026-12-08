using System.Diagnostics;
using System.Numerics;
using System.Text;
using WorldLyrics;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

internal static class Release0212
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run()
    {
        CacheSafety();
        LrcHardening();
        TitleAndMetadata();
        PoseAdjustmentGuard();
    }

    private static void CacheSafety()
    {
        string hex64 = new('a', 64);
        string hex64Upper = new('F', 64);
        string hex32 = new('0', 32);
        Check(LyricLibrary.IsCacheFile(hex64 + ".json"), "lowercase 64-hex json");
        Check(LyricLibrary.IsCacheFile(hex64Upper + ".json"), "uppercase 64-hex json");
        Check(!LyricLibrary.IsCacheFile(hex64 + ".json." + hex32 + ".tmp", includeTemp: false), "tmp excluded unless requested");
        Check(LyricLibrary.IsCacheFile(hex64 + ".json." + hex32 + ".tmp", includeTemp: true), "valid tmp accepted");
        foreach (string bad in new[]
        {
            "other.json",
            new string('a', 63) + ".json",
            new string('a', 65) + ".json",
            "g" + new string('a', 63) + ".json",
            hex64 + ".json.short.tmp",
            hex64 + ".json." + hex32 + ".txt",
            hex64 + ".tmp",
        })
            Check(!LyricLibrary.IsCacheFile(bad, includeTemp: true), "reject non-cache filename: " + bad);

        var root = Directory.CreateTempSubdirectory("WorldLyrics-cache-");
        try
        {
            using var library = new LyricLibrary(root.FullName);
            string cacheDir = Path.Combine(root.FullName, "lyrics-cache");
            Directory.CreateDirectory(cacheDir);
            string unrelatedJson = Path.Combine(cacheDir, "important.json");
            string unrelatedTmp = Path.Combine(cacheDir, "notes.json.1234.tmp");
            File.WriteAllText(unrelatedJson, "{}");
            File.WriteAllText(unrelatedTmp, "tmp");

            var baseTime = DateTime.UtcNow.AddMinutes(-300);
            for (int i = 0; i < 260; i++)
            {
                string name = i.ToString("x64") + ".json";
                string path = Path.Combine(cacheDir, name);
                File.WriteAllText(path, "{}");
                File.SetLastWriteTimeUtc(path, baseTime.AddSeconds(i));
            }
            for (int i = 0; i < 2; i++)
            {
                string name = (1000 + i).ToString("x64") + ".json." + i.ToString("x32") + ".tmp";
                File.WriteAllText(Path.Combine(cacheDir, name), "tmp");
            }

            string newest = (9999).ToString("x64") + ".json";
            library.Store(Path.Combine(cacheDir, newest), new Stored("[00:01]ok", null, false), 0, CancellationToken.None);
            Check(File.Exists(unrelatedJson) && File.Exists(unrelatedTmp), "auto-eviction preserves unrelated files");
            int remainingCache = Directory.EnumerateFiles(cacheDir, "*.json")
                .Count(p => LyricLibrary.IsCacheFile(Path.GetFileName(p)));
            Check(remainingCache == 256 && File.Exists(Path.Combine(cacheDir, newest)),
                  $"auto-eviction keeps newest 256 cache entries (got {remainingCache})");

            int cleared = library.ClearCache();
            Check(cleared == 258, $"ClearCache removes 256 json + 2 tmp (got {cleared})");
            Check(File.Exists(unrelatedJson) && File.Exists(unrelatedTmp), "ClearCache preserves unrelated files");

            // Leaf junction protection
            var targetDir = Directory.CreateTempSubdirectory("WorldLyrics-target-");
            string leafRoot = Path.Combine(root.FullName, "leaf-root");
            Directory.CreateDirectory(leafRoot);
            string leafLink = Path.Combine(leafRoot, "lyrics-cache");
            string victim = Path.Combine(targetDir.FullName, hex64 + ".json");
            File.WriteAllText(victim, "{\"Original\":\"keep\"}");
            try
            {
                CreateJunction(leafLink, targetDir.FullName);
                using var leafLib = new LyricLibrary(leafRoot);
                bool threw = false;
                try { leafLib.ClearCache(); }
                catch (IOException) { threw = true; }
                Check(threw && File.Exists(victim), "leaf junction rejected by ClearCache without deleting target");

                string injected = Path.Combine(leafLink, hex64Upper + ".json");
                leafLib.Store(injected, new Stored("[00:01]x", null, false), 1, CancellationToken.None);
                Check(!File.Exists(Path.Combine(targetDir.FullName, hex64Upper + ".json")),
                      "leaf junction rejected by Store without writing to target");

                // Ancestor junction protection
                string realAncestor = Path.Combine(root.FullName, "real-ancestor");
                string realCache = Path.Combine(realAncestor, "lyrics-cache");
                Directory.CreateDirectory(realCache);
                string ancestorVictim = Path.Combine(realCache, hex64 + ".json");
                File.WriteAllText(ancestorVictim, "{\"Original\":\"keep\"}");
                string ancestorLink = Path.Combine(root.FullName, "linked-ancestor");
                CreateJunction(ancestorLink, realAncestor);
                try
                {
                    using var ancestorLib = new LyricLibrary(ancestorLink);
                    bool ancestorThrew = false;
                    try { ancestorLib.ClearCache(); }
                    catch (IOException) { ancestorThrew = true; }
                    Check(ancestorThrew && File.Exists(ancestorVictim),
                          "ancestor junction rejected by ClearCache without deleting target");
                }
                finally
                {
                    if (Directory.Exists(ancestorLink)) Directory.Delete(ancestorLink, false);
                }
            }
            finally
            {
                if (Directory.Exists(leafLink)) Directory.Delete(leafLink, false);
                targetDir.Delete(true);
            }
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS  Lyric cache naming guard, auto-eviction, ClearCache and leaf/ancestor junction protection");
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        proc.WaitForExit();
        Check(proc.ExitCode == 0, "mklink /J succeeded");
    }

    private static void LrcHardening()
    {
        var fullWidth = Lrc.Parse("test", "[offset:１００]\n[００:０１.００]全角时间戳\n[00:02.50]正常歌词");
        Check(!fullWidth.Instrumental && fullWidth.Lines is [{ Ms: 2500, Original: "正常歌词" }],
              "full-width Unicode digits do not throw and valid ASCII lines still parse");

        var sb = new StringBuilder();
        for (int i = 0; i < 4000; i++)
            sb.Append("[00:01.00]line ").Append(i).Append('\n');
        var sw = Stopwatch.StartNew();
        var merged = Lrc.Parse("test", sb.ToString());
        sw.Stop();
        Check(merged.Lines.Length == 1 && merged.Lines[0].Ms == 1000 &&
              merged.Lines[0].Original.Split('\n').Length == 4000 && sw.ElapsedMilliseconds < 1000,
              $"4000 duplicate timestamps merged in linear time ({sw.ElapsedMilliseconds} ms)");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceled = false;
        try { Lrc.Parse("test", "[00:01.00]hello", token: cts.Token); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "Lrc.Parse respects CancellationToken");
        Console.WriteLine($"PASS  LRC ASCII timestamp hardening, 4000 duplicate timestamps ({sw.ElapsedMilliseconds} ms) and cancellation");
    }

    private static void TitleAndMetadata()
    {
        var track = new Track("app", "Song {artist} {album}", "Singer {album}", "Record {title}");
        string formatted = Plugin.FormatTitle("{title} — {artist} ({album})", track);
        Check(formatted == "Song {artist} {album} — Singer {album} (Record {title})",
              "single-pass title template prevents double expansion: " + formatted);

        Check(Plugin.FormatTitle("   ", track) == "♪ Song {artist} {album}", "blank template falls back to title");

        string boundary = new string('x', 511) + "🐺tail";
        string truncated = MediaMonitor.Truncate(boundary, 512);
        Check(truncated.Length == 511 && !char.IsHighSurrogate(truncated[^1]),
              "metadata truncation caps length without splitting surrogate pairs");

        string cappedTitle = Plugin.FormatTitle("{title} - {artist}", new Track("app", new string('a', 400), new string('b', 400), ""), 512);
        Check(cappedTitle.Length == 512, "formatted title capped to maxLength");
        Console.WriteLine("PASS  SMTC metadata truncation, surrogate safety and single-pass title formatting");
    }

    private static void PoseAdjustmentGuard()
    {
        var camera = Release022.Camera(new(0, 2, 16));
        var config = new Configuration { Hover = false, Dynamics = new() { Interaction = InteractionMode.WaterRipple } };
        var scene = new WorldScene(null!, config);
        scene.BeginFrame(false, 1);
        scene.Spawn("guard", Vector3.Zero, 0, camera, false);
        var p = scene.Planes.Single();

        foreach (float badScale in new[] { -2f, 0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            p.Adjustment.Scale = badScale;
            p.Adjustment.Forward = float.NaN;
            p.Adjustment.Side = float.PositiveInfinity;
            p.Adjustment.Height = float.NegativeInfinity;
            p.Adjustment.Yaw = float.NaN;
            p.Adjustment.Pitch = -999f;
            scene.TrackMovement(p.Center + p.Normal, camera);
            scene.BeginFrame(false, scene.Time + 0.05);
            scene.TrackMovement(p.Center - p.Normal, camera);
            scene.Animate(p, new(160, 60), p.Center - p.Normal, double.PositiveInfinity);
            Check(float.IsFinite(p.HalfWidth) && p.HalfWidth > 0 &&
                  float.IsFinite(p.HalfHeight) && p.HalfHeight > 0 &&
                  p.Adjustment.Scale is >= 0.4f and <= 2.5f &&
                  float.IsFinite(p.Adjustment.Forward) && p.Adjustment.Pitch == -45f,
                  $"sanitized non-finite / non-positive pose adjustment for scale={badScale}");
        }
        Console.WriteLine("PASS  PoseAdjustment clamps non-positive scale and non-finite fields before render and collision");
    }
}
