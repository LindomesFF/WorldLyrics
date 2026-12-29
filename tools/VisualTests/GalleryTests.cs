using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using WorldLyrics;
using WorldLyrics.Gallery;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

internal static class GalleryTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    internal static void Run()
    {
        TestLrcExpansionBudget();
        TestNullStringMigrationAndCorruptBackup();
        TestWorldDrawListDepthOrdering();
        TestWorldLyricsIpcContracts();
        TestExifOrientation();
        TestGalleryLifecycleAndRendering();
    }

    private static void TestLrcExpansionBudget()
    {
        // 64 rows, each with 200 distinct timestamps and 1800-char payload:
        // Unbounded expansion would allocate 64 * 200 * 1800 = ~23M chars (~46 MB) from ~160 KB input.
        var sb = new StringBuilder();
        var stamps = new StringBuilder();
        for (int t = 0; t < 200; t++)
            stamps.Append($"[{t / 60:00}:{t % 60:00}.00]");
        string stampPrefix = stamps.ToString();
        for (int r = 0; r < 64; r++)
            sb.Append(stampPrefix).Append((char)('A' + (r % 26))).Append(new string('x', 1800)).Append('\n');
        sb.Append("[09:59.00]\n"); // meaningful empty end-marker timestamp

        var sheet = Lrc.Parse("test", sb.ToString());
        long totalChars = sheet.Lines.Sum(static l => (long)l.Original.Length);
        Check(totalChars <= Lrc.MaxExpandedChars, $"LRC expanded chars {totalChars} exceeded budget {Lrc.MaxExpandedChars}");
        Check(sheet.Lines.All(static l => l.Original.Length <= Lrc.MaxGroupChars), "LRC per-timestamp group char cap");
        Check(sheet.Lines[^1].Ms == 599_000 && sheet.Lines[^1].Original.Length == 0, "empty timestamp marker preserved");
    }

    private static void TestNullStringMigrationAndCorruptBackup()
    {
        var cfg = JsonConvert.DeserializeObject<Configuration>(
            """{"Version":13,"PresetName":null,"Font":null,"LrcDirectory":null,"TitleFormat":null,"PatternTexture":null,"Gallery":{"ImageDirectory":null}}""")!;
        Check(cfg.Migrate(), "null strings must mark migration as repaired");
        Check(cfg.PresetName == "" && cfg.Font == VisualStyle.DefaultFont && cfg.LrcDirectory == "" &&
              cfg.Gallery.ImageDirectory == "" && !cfg.Migrate(), "null strings repaired idempotently");

        var temp = Directory.CreateTempSubdirectory("WorldLyrics-backup-");
        try
        {
            string corruptPath = Path.Combine(temp.FullName, "WorldLyrics.json");
            File.WriteAllText(corruptPath, "{ broken json", Encoding.UTF8);
            Check(Plugin.TryBackupCorruptConfig(corruptPath), "corrupt config backup succeeds");
            var backups = Directory.GetFiles(temp.FullName, "WorldLyrics.json.corrupt-*.bak");
            Check(backups.Length == 1 && File.ReadAllText(backups[0], Encoding.UTF8) == "{ broken json",
                "backup preserves exact original corrupt file");
            Check(!Plugin.TryBackupCorruptConfig(Path.Combine(temp.FullName, "offline-missing-dir", "WorldLyrics.json")),
                "inaccessible/missing parent directory must not falsely clear corrupt backup protection");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void TestWorldDrawListDepthOrdering()
    {
        var ctx = ImGui.CreateContext();
        ImGui.SetCurrentContext(ctx);
        try
        {
            ImGui.GetIO().DisplaySize = new(1280, 720);
            ImGui.GetIO().Fonts.Build();
            var list = ImGui.ImDrawList(ImGui.GetDrawListSharedData());
            try
            {
                list._ResetForNewFrame();
                var draws = new WorldDrawList();
                List<string> order = [];
                draws.Add(8f, _ => order.Add("near-1"), masked: false);
                draws.Add(20f, _ => order.Add("far"), masked: false);
                draws.Add(12f, _ => order.Add("mid-A"), masked: false);
                draws.Add(12f, _ => order.Add("mid-B"), masked: false);
                draws.Add(8f, _ => order.Add("near-2"), masked: false);
                draws.Flush(list, () => null);
                draws.EndFrame();
                Check(order.SequenceEqual(["far", "mid-A", "mid-B", "near-1", "near-2"]),
                    "WorldDrawList must sort back-to-front and preserve submission order on equal depth");
            }
            finally { list.Destroy(); }
        }
        finally { ImGui.DestroyContext(ctx); }
    }

    private static void TestWorldLyricsIpcContracts()
    {
        long now = 10_000;
        var track1 = new Track("Player", "Song A", "Artist A", "Album");
        var track2 = new Track("Player", "Song B", "Artist B", "Album");
        Playback currentPlayback = new(track1, true, 5.0, 180.0, 0.0, Stopwatch.GetTimestamp(), "Playing", 1);
        int lyricsHeartbeatCount = 0;
        int yieldTransitionCount = 0;

        var cfg = new Configuration();
        cfg.Gallery.ImageDirectory = @"C:\Screenshots";
        using var ipc = new WorldLyricsIpc(cfg, @"C:\Config", () => currentPlayback,
            onLyricsRequested: () => lyricsHeartbeatCount++, clock: () => now,
            onBoardYieldChanged: () => yieldTransitionCount++);

        Check(!ipc.HoloBoardYielding && !ipc.HoloWantsLyrics, "IPC starts inactive");
        var initialStyle = ipc.GetStyle();
        var initialGallery = ipc.GetGallery();
        Check(initialStyle.Revision == 1 && initialGallery.Revision == 1 && initialGallery.Directory == @"C:\Screenshots",
            "IPC initial snapshots ready before first change");

        ipc.OnHeartbeat(holoBoardActive: true, wantsLyrics: true);
        Check(lyricsHeartbeatCount == 1 && yieldTransitionCount == 1 && ipc.HoloBoardYielding && ipc.HoloWantsLyrics,
            "IPC heartbeat activates both flags and notifies yield transition");
        now += 1500;
        Check(ipc.HoloBoardYielding && ipc.HoloWantsLyrics, "IPC heartbeat valid at exact 1500ms boundary");
        now += 1;
        Check(!ipc.HoloBoardYielding && !ipc.HoloWantsLyrics, "IPC heartbeat expires at 1501ms");

        ipc.OnHeartbeat(holoBoardActive: true, wantsLyrics: true);
        Check(ipc.HoloBoardYielding && ipc.HoloWantsLyrics && yieldTransitionCount == 2, "IPC heartbeat renews");
        ipc.OnHeartbeat(holoBoardActive: false, wantsLyrics: false);
        Check(!ipc.HoloBoardYielding && !ipc.HoloWantsLyrics && yieldTransitionCount == 3,
            "explicit false heartbeat releases immediately and notifies transition");

        // Unrelated config edits must not bump style or gallery revisions; memory style edits publish without disk save.
        cfg.Distance = 22f;
        ipc.PublishConfig(cfg);
        Check(ipc.GetStyle().Revision == initialStyle.Revision && ipc.GetGallery().Revision == initialGallery.Revision,
            "unrelated config field does not re-serialize or bump style/gallery revisions");

        cfg.Color = new Vector3(0.2f, 0.5f, 0.9f);
        ipc.PublishConfig(cfg);
        var updatedStyle = ipc.GetStyle();
        Check(updatedStyle.Revision == initialStyle.Revision + 1 && updatedStyle.StyleCode != initialStyle.StyleCode,
            "in-memory style edit publishes new revision and matching style code atomically");

        // Directory typing gate holds old directory until commitGalleryDirectory: true, and rejects web URIs.
        cfg.Gallery.ImageDirectory = @"C:\Screenshots\Typing";
        ipc.PublishConfig(cfg, commitGalleryDirectory: false);
        Check(ipc.GetGallery().Directory == @"C:\Screenshots" && ipc.GetGallery().Revision == initialGallery.Revision,
            "uncommitted directory typing does not trigger downstream WorldHolo rescan");
        ipc.PublishConfig(cfg, commitGalleryDirectory: true);
        Check(ipc.GetGallery().Directory == @"C:\Screenshots\Typing" && ipc.GetGallery().Revision == initialGallery.Revision + 1,
            "committed directory publishes new revision");

        cfg.Gallery.ImageDirectory = "https://example.com/remote.png";
        ipc.PublishConfig(cfg, commitGalleryDirectory: true);
        Check(ipc.GetGallery().Directory == "", "rejected URI is never published as a gallery folder");

        // Caption consistency when track switches ahead of sheet publication.
        var sheet1 = Lrc.Parse("test", "[00:02.00]Hello world", "[00:02.00]你好世界");
        ipc.PublishLyrics(track1, sheet1, cfg);
        var cap1 = ipc.GetCaption();
        Check(cap1.Text == "Hello world" && cap1.Translation == "你好世界" && !cap1.Dormant, "caption matches active sheet");
        cfg.OffsetMs = 200;
        cfg.Remember(track1, new(OffsetMs: 300));
        ipc.PublishLyrics(track1, Lrc.Parse("test", "[00:05.00]First\n[00:05.45]Second"), cfg);
        Check(ipc.GetCaption().Text == "Second", "IPC and board use combined per-song/global offset");
        cfg.Remember(track1, SongPreference.Default);
        ipc.PublishConfig(cfg);
        Check(ipc.GetCaption().Text == "First", "restoring global offset updates IPC without a new sheet");
        currentPlayback = currentPlayback with { Track = track2 };
        var capMismatch = ipc.GetCaption();
        Check(capMismatch.Dormant && capMismatch.Text == "Song B", "mismatched track never pairs with previous song sheet");
    }

    private static void TestExifOrientation()
    {
        using var bitmap = new Bitmap(32, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.White, 0, 0, 16, 8);
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Jpeg);
        byte[] jpeg = stream.ToArray();
        var style = new GalleryOptions().ImageStyle with { FrameMode = FrameMode.None };
        foreach (byte orientation in new byte[] { 5, 7 })
        {
            // Insert an EXIF APP1 segment with one little-endian SHORT (Orientation) after JPEG SOI.
            byte[] tagged = [.. jpeg[..2], 0xff, 0xe1, 0, 34, .. "Exif\0\0"u8,
                0x49, 0x49, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0,
                orientation, 0, 0, 0, 0, 0, 0, 0, .. jpeg[2..]];
            var image = ImageDecoder.DecodeBytes(tagged, style, default);
            Check(image.Width == 16 && image.Height == 32, $"EXIF {orientation} swaps dimensions");
            foreach (int x in new[] { 4, 12 })
            foreach (int y in new[] { 8, 24 })
            {
                bool white = orientation == 5 ? x == 4 && y == 8 : x == 12 && y == 24;
                byte red = image.Rgba[(y * image.Width + x) * 4];
                Check(white ? red > 220 : red < 35, $"EXIF {orientation} quadrant at ({x}, {y})");
            }
        }
    }

    private static void TestGalleryLifecycleAndRendering()
    {
        var tempA = Directory.CreateTempSubdirectory("WorldLyrics-galleryA-");
        var tempB = Directory.CreateTempSubdirectory("WorldLyrics-galleryB-");
        try
        {
            string imgA = Path.Combine(tempA.FullName, "sampleA.png");
            string imgB = Path.Combine(tempB.FullName, "sampleB.png");
            foreach (string path in new[] { imgA, imgB })
            {
                using var bmp = new Bitmap(64, 48, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(bmp);
                g.Clear(Color.FromArgb(255, 80, 140, 220));
                bmp.Save(path, ImageFormat.Png);
            }

            using var catalog = new ImageCatalog();
            Check(LocalFiles.IsLocalDrive(DriveType.Fixed) && LocalFiles.IsLocalDrive(DriveType.Removable) &&
                !LocalFiles.IsLocalDrive(DriveType.Network) && !LocalFiles.IsLocalDrive(DriveType.Unknown) &&
                !LocalFiles.IsLocalDrive(DriveType.NoRootDirectory), "mapped and unknown drives are not local");
            catalog.Refresh("https://example.com/not-local", false);
            Check(catalog.Items.Count == 0 && catalog.Status.Contains("URI"), "URI path rejected before filesystem access");
            foreach (string path in new[] { @"\\localhost\gallery", "//localhost/gallery", @"\\?\" + tempA.FullName,
                         @"\\.\" + tempA.FullName, "file:///C:/gallery", "C:gallery", @"C:\gallery:stream" })
            {
                Check(ImageCatalog.IsRejectedUri(path), "gallery rejects non-local path: " + path);
                catalog.RefreshAsync(path, false);
                Check(!catalog.ScanPending && catalog.Items.Count == 0 && catalog.Status.Contains("URI"),
                    "invalid gallery target rejected before queuing a scan");
            }

            catalog.Refresh(tempA.FullName, false);
            Check(catalog.Items.Count == 1 && catalog.Items[0].DisplayName == "sampleA.png", "gallery catalog indexing");
            int revBeforeSame = catalog.TargetRevision;
            catalog.RefreshAsync(tempA.FullName, false);
            Check(catalog.TargetRevision == revBeforeSame && catalog.Items.Count == 1,
                "same-directory refresh retains previous index while scanning");
            while (catalog.ScanPending) { Thread.Sleep(5); catalog.Poll(); }

            catalog.RefreshAsync(tempB.FullName, false);
            Check(catalog.TargetRevision > revBeforeSame && catalog.Items.Count == 0,
                "switching directory immediately clears previous directory items");
            while (catalog.ScanPending) { Thread.Sleep(5); catalog.Poll(); }
            Check(catalog.Items.Count == 1 && catalog.Items[0].DisplayName == "sampleB.png", "new directory items published");

            // Failed decode recovery via explicit ClearFailed (including faulted job not yet polled by Get).
            bool failDecode = true;
            var faultGate = new ManualResetEventSlim(false);
            using var recoverableCache = new ImageTextureCache(
                _ =>
                {
                    var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
                    ((Release023.Wrap)(object)wrap).Released = () => { };
                    return wrap;
                },
                _ => { },
                (path, style, token) =>
                {
                    if (failDecode)
                    {
                        faultGate.Set();
                        throw new IOException("transient lock");
                    }
                    return ImageDecoder.DecodeFile(path, style, token);
                });
            var keyB = ImageTextureCache.Key.For(catalog.Items[0], new GalleryOptions().ImageStyle);
            _ = recoverableCache.Get(keyB, out _, out _); // queues background job; do not poll Get() again before ClearFailed
            Check(faultGate.Wait(3000), "background decode faulted");
            Thread.Sleep(20);
            failDecode = false;
            recoverableCache.ClearFailed();
            IDalamudTextureWrap? recoveredTex = null;
            var swRetry = Stopwatch.StartNew();
            while (swRetry.Elapsed.TotalSeconds < 3)
            {
                recoveredTex = recoverableCache.Get(keyB, out _, out bool stillFailed);
                Check(!stillFailed, "unpolled faulted job must be evicted by ClearFailed");
                if (recoveredTex != null) break;
                Thread.Sleep(5);
            }
            Check(recoveredTex != null, "ClearFailed allows explicit refresh to recover transient failure");

            // Disabled startup skips scan; first next/spawn triggers on-demand scan without dropping request; clear waits full interval.
            var ctrlCfg = new GalleryOptions
            {
                Enabled = false,
                AutoSpawn = true,
                Interval = 5f,
                ImageDirectory = tempA.FullName,
                Placement = GallerySpawnMode.CameraFront,
                Distance = 16f,
                DepthOcclusion = true,
            };
            using var ctrlCatalog = new ImageCatalog();
            using var ctrlCache = new ImageTextureCache(decoded =>
            {
                var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
                ((Release023.Wrap)(object)wrap).Released = () => { };
                return wrap;
            }, ex => throw ex);
            using var controller = new GalleryController(ctrlCfg, ctrlCatalog, ctrlCache);
            Check(!ctrlCatalog.ScanPending && ctrlCatalog.Items.Count == 0, "disabled gallery does not scan on startup");

            var cam = Release022.Camera(new Vector3(0, 1.65f, 6f));
            ctrlCfg.AutoSpawn = false;
            ctrlCfg.Enabled = true;
            // Simulate /wl img next when catalog is not yet scanned.
            typeof(GalleryController).GetField("spawnNextCommand", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(controller, true);
            controller.ClearScene();
            Check(!(bool)typeof(GalleryController).GetField("spawnNextCommand", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!,
                "ClearScene cancels queued spawnNextCommand");

            typeof(GalleryController).GetField("spawnNextCommand", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(controller, true);
            var swScan = Stopwatch.StartNew();
            while (swScan.Elapsed.TotalSeconds < 3 && controller.Scene.Planes.Count == 0)
            {
                controller.Update(1, Vector3.Zero, true, false, false, false, false, false, cam, Vector3.Zero, 0, uiOpen: false);
                Thread.Sleep(5);
            }
            Check(controller.Scene.Planes.Count == 1, "first spawn command waits for on-demand scan instead of dropping");

            ctrlCfg.AutoSpawn = true;
            controller.ClearScene();
            controller.Update(1, Vector3.Zero, true, false, false, false, false, false, cam, Vector3.Zero, 0, uiOpen: false);
            Check(controller.Scene.Planes.Count == 0, "manual clear does not immediately respawn on the same frame");
            Check(!controller.MayDrawDepth(false, false, false, false, false),
                "MayDrawDepth stays false during empty auto-spawn interval after clear");

            ctrlCfg.AutoSpawn = false;
            var itemA = ctrlCatalog.Items.Single();
            Check(controller.Scene.Spawn(itemA, Vector3.Zero, 0, cam), "old directory plane spawned");
            var keyA = ImageTextureCache.Key.For(itemA, ctrlCfg.ImageStyle);
            Check(SpinWait.SpinUntil(() => ctrlCache.Get(keyA, out _, out _) != null, 3000), "old texture is resident");
            ctrlCfg.ImageDirectory = tempB.FullName;
            controller.Update(1, Vector3.Zero, true, false, false, false, false, false, cam, Vector3.Zero, 0);
            Check(controller.Scene.Planes.Count == 0 && ctrlCache.ResidentCount == 0,
                "switching gallery directory clears active planes and resident textures on the next update");

            var galleryCfg = new GalleryOptions { Enabled = true, ImageDirectory = tempA.FullName, Placement = GallerySpawnMode.CameraFront, Distance = 16f };
            Check(!galleryCfg.Migrate(), "gallery config migration clean");

            using var imgCache = new ImageTextureCache(decoded =>
            {
                var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
                var impl = (Release023.Wrap)(object)wrap;
                impl.Released = () => { };
                return wrap;
            }, ex => throw ex);

            using var fonts = new FontCatalog(tempA.FullName);
            using var textCache = new TextureCache(_ =>
            {
                var wrap = DispatchProxy.Create<IDalamudTextureWrap, Release023.Wrap>();
                ((Release023.Wrap)(object)wrap).Released = () => { };
                return wrap;
            }, ex => throw ex, fonts);

            var cfg = new Configuration
            {
                Enabled = true,
                Gallery = galleryCfg, SmartComposition = true,
                Placement = SpawnMode.CameraFront,
                Distance = 10f,
                OccludeByGameWindows = false,
                Board = new BoardOptions { Enabled = true },
            };
            var lyricScene = new WorldScene(textCache, cfg);
            var imgScene = new WorldImageScene(imgCache, galleryCfg);

            using var activeCatalog = new ImageCatalog();
            activeCatalog.Refresh(tempA.FullName, false);
            lyricScene.BeginFrame(false, 10);
            imgScene.BeginFrame(false, 10);
            lyricScene.Spawn("Front Lyric", Vector3.Zero, 0, cam, false, 10, synced: true, translation: "前方歌词");
            lyricScene.UpdateLyric(1, resumed: false);
            Check(imgScene.Spawn(activeCatalog.Items[0], Vector3.Zero, 0, cam), "gallery spawn");
            lyricScene.Board.Update(cfg.Board, Vector3.Zero, 0, cam, 10, new("Board", null, 0.5f, false), true);
            lyricScene.Board.Update(cfg.Board, Vector3.Zero, 0, cam, 11, new("Board", null, 0.5f, false), true);

            var ctx = ImGui.CreateContext();
            ImGui.SetCurrentContext(ctx);
            try
            {
                ImGui.GetIO().DisplaySize = new(1920, 1080);
                ImGui.GetIO().Fonts.Build();
                var list = ImGui.ImDrawList(ImGui.GetDrawListSharedData());
                try
                {
                    var draws = new WorldDrawList();
                    var sw = Stopwatch.StartNew();
                    int verticesWithBoard = 0;
                    int readyFrames = 0;
                    while (sw.Elapsed.TotalSeconds < 5)
                    {
                        list._ResetForNewFrame();
                        list.PushClipRect(Vector2.Zero, new Vector2(1280, 720));
                        list.PushTextureID(ImGui.GetFontTexIdWhitePixel());
                        lyricScene.BeginFrame(false, 11);
                        imgScene.BeginFrame(false, 11);
                        lyricScene.Submit(cam, Vector3.Zero, draws, suppressBoard: false);
                        imgScene.Submit(cam, draws);
                        draws.Flush(list, () => null);
                        draws.EndFrame();
                        if (imgCache.ResidentCount == 1 && textCache.GetReticle() != null &&
                            lyricScene.Planes.Single().GlyphSize != default && list.VtxBuffer.Size > 0)
                        {
                            if (++readyFrames >= 4)
                            {
                                verticesWithBoard = list.VtxBuffer.Size;
                                break;
                            }
                        }
                        Thread.Sleep(5);
                    }
                    Check(imgCache.ResidentCount == 1 && verticesWithBoard > 0, "unified draw list rendered both lyrics, board, and gallery image");

                    list._ResetForNewFrame();
                    // This standalone draw list has no ImGui.NewFrame to populate the fullscreen clip rect.
                    list.PushClipRect(Vector2.Zero, cam.HalfSize * 2);
                    list.PushTextureID(ImGui.GetFontTexIdWhitePixel());
                    lyricScene.Submit(cam, Vector3.Zero, draws, suppressBoard: true);
                    imgScene.Submit(cam, draws);
                    draws.Flush(list, () => null);
                    draws.EndFrame();
                    Check(list.VtxBuffer.Size > 0 && list.VtxBuffer.Size < verticesWithBoard,
                        "suppressBoard yields companion board cleanly when WorldHolo board is active");

                    cfg.ShowLyricsWhenUiHidden = cfg.OccludeByGameWindows = true;
                    int RenderLayers(bool hidden, bool images = false, bool lyrics = true, bool blockScreen = false)
                    {
                        list._ResetForNewFrame();
                        list.PushClipRect(Vector2.Zero, cam.HalfSize * 2);
                        list.PushTextureID(ImGui.GetFontTexIdWhitePixel());
                        if (lyrics) lyricScene.Submit(cam, Vector3.Zero, draws, suppressBoard: hidden, skipWindowMask: hidden);
                        if (images) imgScene.Submit(cam, draws, skipWindowMask: hidden);
                        try { draws.Flush(list, () => hidden ? throw new Exception("hidden menu mask") : blockScreen ? [] : null); }
                        finally { draws.EndFrame(); }
                        return list.VtxBuffer.Size;
                    }
                    lyricScene.BeginFrame(false, 12);
                    lyricScene.UpdateLyric(2, resumed: false);
                    int lyricsOnly = RenderLayers(true, lyrics: cfg.HiddenUiLayers(false).Lyrics);
                    int restored = RenderLayers(false);
                    Check(lyricsOnly > 0, $"timed lyrics should render on hidden HUD ({lyricsOnly} vertices, {restored} restored)");
                    Check(!lyricScene.Frozen && lyricScene.Planes.Single().PlaybackElapsed == 2, "playback clock continues");
                    Check(lyricScene.Board.Ready && restored > lyricsOnly, "board returns when showing the HUD");
                    Console.WriteLine("PASS  Hidden UI bilingual lyric draw, playback clock, window masking and board restoration");
                    imgScene.BeginFrame(false, 12);
                    var layers = cfg.HiddenUiLayers(false);
                    int imagesOnly = RenderLayers(true, images: true, lyrics: false);
                    int both = RenderLayers(true, images: layers.Images, lyrics: layers.Lyrics);
                    Check(imagesOnly > 0 && both == lyricsOnly + imagesOnly, "gallery renders alone and alongside timed lyrics");
                    Check(!imgScene.Frozen && imgScene.Time == 12 && RenderLayers(false, true, false, blockScreen: true) == 0,
                        "gallery runs without hidden window masks, then respects visible windows");
                    // Start a fresh scene, independent of the five-second manual-clear delay tested above.
                    controller.OnTerritoryChanged(2);
                    ctrlCfg.AutoSpawn = true;
                    Check(SpinWait.SpinUntil(() =>
                    {
                        controller.Update(2, Vector3.Zero, true, false, false, false, false, false, cam, Vector3.Zero, 0);
                        return controller.Scene.Planes.Count > 0;
                    }, 3000), "automatic gallery starts without a settings window");
                    ctrlCfg.HideInDuty = ctrlCfg.HideInCutscene = ctrlCfg.HideInCombat = true;
                    Check(controller.MayDrawDepth(false, false, false, false, false) &&
                          !controller.MayDrawDepth(false, false, true, false, false) &&
                          !controller.MayDrawDepth(false, false, false, true, false) &&
                          !controller.MayDrawDepth(false, false, false, false, true), "gallery depth and scene filters");
                    Console.WriteLine("PASS  Hidden HUD images, mixed layers, restored masks, automatic slideshow and gallery depth eligibility");
                    lyricScene.Clear();
                    lyricScene.Spawn("Timing", Vector3.Zero, 0, cam, false, 8, synced: true);
                    var current = lyricScene.Planes.Single();
                    var originalSlot = current.Center;
                    lyricScene.BeginFrame(false, 13);
                    Check(SpinWait.SpinUntil(() =>
                    {
                        lyricScene.UpdateLyric(1, false);
                        return RenderLayers(true) > 0;
                    }, 5000), "original visible before translation");
                    var pos = current.Center; // Layout settles when the original glyphs are first visible.
                    Check(pos != originalSlot && current.Layout == WorldScene.LayoutPass.None,
                        "live submission resolves the initial player overlap before rendering");
                    Check(SpinWait.SpinUntil(() =>
                    {
                        lyricScene.UpdateLyric(1.5, false, "时间");
                        Check(RenderLayers(true) > 0, "no blank frame while warming bilingual texture");
                        return current.Translation == "时间";
                    }, 5000) && ReferenceEquals(current, lyricScene.Planes.Single()) && current.Center == pos &&
                       current.PlaybackElapsed == 1.5 && current.Caption == "Timing 时间", "late translation in place");
                    Console.WriteLine("PASS  Late translation while rendering, preserving vertices, current plane and clock");
                    lyricScene.EndLyric();
                    lyricScene.Spawn("Next", Vector3.Zero, 0, cam, false, 4, synced: true);
                    lyricScene.BeginFrame(false, 14);
                    Check(SpinWait.SpinUntil(() =>
                    {
                        lyricScene.UpdateLyric(1, false);
                        return RenderLayers(true) > 0 && lyricScene.Planes[^1].GlyphSize != default;
                    }, 5000) && current.OpacityFactor is > 0 and <= 0.49f &&
                       lyricScene.Planes[^1].OpacityFactor == 1 && current.Center == pos,
                       "hidden HUD draw keeps current lyrics bright and history fixed");
                    Console.WriteLine("PASS  First-frame composition and history brightness in actual hidden HUD submission");
                }
                finally { list.Destroy(); }
            }
            finally { ImGui.DestroyContext(ctx); }

            Console.WriteLine("PASS  LRC expansion cap, null migration & corrupt backup, WorldDrawList depth order, IPC snapshots/heartbeat, and Gallery lifecycle");
        }
        finally
        {
            tempA.Delete(recursive: true);
            tempB.Delete(recursive: true);
        }
    }
}
