using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using WorldLyrics.Rendering;

namespace WorldLyrics.Gallery;

internal sealed class GalleryController : IDisposable
{
    private readonly GalleryOptions config;
    private readonly ImageCatalog catalog;
    private readonly ImageTextureCache cache;
    private readonly WorldImageScene scene;
    private readonly GallerySettingsUi ui;
    private Vector3? lastPlayer;
    private uint territory;
    private double? lastAutoSpawn;
    private double retryAutoAt;
    private ImageItem? pendingAutoItem;
    private int catalogRevision;
    private int targetRevision;
    private bool visible, ready, spawnNextCommand, wasEnabled, deferAutoAfterClear;

    internal ImageCatalog Catalog => catalog;
    internal GallerySettingsUi Ui => ui;
    internal WorldImageScene Scene => scene;

    public GalleryController(GalleryOptions config, ITextureProvider provider, IPluginLog log)
        : this(config, new ImageCatalog(), new ImageTextureCache(provider, log))
    { }

    internal GalleryController(GalleryOptions config, ImageCatalog catalog, ImageTextureCache cache)
    {
        this.config = config;
        this.catalog = catalog;
        this.cache = cache;
        wasEnabled = config.Enabled;
        scene = new(cache, config);
        ui = new(config, catalog, cache, scene, () => ClearScene());
        if (config.Enabled && !string.IsNullOrWhiteSpace(config.ImageDirectory))
            catalog.RefreshAsync(config.ImageDirectory, config.IncludeSubdirectories);
    }

    internal bool MayDrawDepth(bool freeze, bool gpose, bool inDuty, bool inCutscene, bool inCombat)
    {
        if (!config.DepthOcclusion || !config.Enabled || !config.AllowsScene(gpose, inDuty, inCutscene, inCombat))
            return false;
        if (scene.Planes.Count != 0 || ui.HasManualRequest)
            return true;
        if ((spawnNextCommand || ui.HasNextRequest) && catalog.Items.Count != 0)
            return true;
        if (freeze || !config.AutoSpawn || deferAutoAfterClear)
            return false;
        double predicted = scene.PredictTime(freeze);
        if (predicted < retryAutoAt) return false;
        if (lastAutoSpawn != null && predicted - lastAutoSpawn.Value < config.Interval) return false;
        return catalog.Items.Count != 0;
    }

    internal bool HandleCommand(string arguments, IChatGui chat, Action openGalleryTab, out bool saveConfig)
    {
        saveConfig = false;
        string verb = arguments.Trim().ToLowerInvariant();
        switch (verb)
        {
            case "":
                openGalleryTab();
                return true;
            case "toggle":
                config.Enabled = !config.Enabled;
                saveConfig = true;
                chat.Print(config.Enabled ? "WorldLyrics 世界图片已启用" : "WorldLyrics 世界图片已停用");
                return true;
            case "next":
            case "spawn":
                if (!config.Enabled)
                {
                    config.Enabled = true;
                    saveConfig = true;
                }
                spawnNextCommand = true;
                return true;
            case "clear":
                ClearScene();
                return true;
            case "refresh":
                cache.ClearFailed();
                catalog.RefreshAsync(config.ImageDirectory, config.IncludeSubdirectories);
                chat.Print($"WorldLyrics：{catalog.Status}");
                return true;
            default:
                return false;
        }
    }

    internal void OnTerritoryChanged(uint id)
    {
        territory = id;
        scene.UpdateStageContext(id, null);
        ResetScene(cancelRequests: true);
    }

    internal void ResetScene(bool cancelRequests = false)
    {
        ready = false;
        ClearScene(deferAuto: false, cancelRequests: cancelRequests);
        lastPlayer = null;
    }

    internal void ClearScene(bool deferAuto = true, bool cancelRequests = true)
    {
        scene.Clear();
        pendingAutoItem = null;
        retryAutoAt = 0;
        lastAutoSpawn = null;
        deferAutoAfterClear = deferAuto;
        if (cancelRequests)
        {
            spawnNextCommand = false;
            _ = ui.TakeNextRequest();
            _ = ui.TakeManualItem();
        }
    }

    internal void Update(uint territoryId, Vector3? stageFeet, bool available, bool freeze,
        bool gpose, bool inDuty, bool inCutscene, bool inCombat, CameraFrame? cameraOpt, Vector3 pos, float yaw,
        bool uiOpen = false)
    {
        if (!uiOpen && ui.EditingDirectory)
        {
            // UI closed while directory input was active; allow pending directory change to commit.
        }
        bool editingDirectory = uiOpen && ui.EditingDirectory;

        if (wasEnabled != config.Enabled)
        {
            if (!config.Enabled) ResetScene();
            wasEnabled = config.Enabled;
        }

        if (!editingDirectory && catalog.NeedsRefresh(config.ImageDirectory, config.IncludeSubdirectories))
        {
            if (string.IsNullOrWhiteSpace(config.ImageDirectory))
                catalog.Refresh("", config.IncludeSubdirectories);
            else if (config.Enabled || uiOpen || spawnNextCommand || ui.HasSpawnRequest)
                catalog.RefreshAsync(config.ImageDirectory, config.IncludeSubdirectories);
        }
        catalog.Poll();
        if (targetRevision != catalog.TargetRevision)
        {
            targetRevision = catalog.TargetRevision;
            if (scene.Planes.Count > 0 || cache.ResidentCount > 0)
            {
                scene.Clear();
                cache.Clear();
            }
            pendingAutoItem = null;
            retryAutoAt = 0;
            ui.SyncCatalogTarget();
        }
        if (catalogRevision != catalog.Revision)
        {
            catalogRevision = catalog.Revision;
            pendingAutoItem = null;
            retryAutoAt = 0;
        }

        ready = false;
        scene.UpdateStageContext(territoryId, stageFeet);
        scene.BeginFrame(freeze);
        if (deferAutoAfterClear)
        {
            lastAutoSpawn = scene.Time;
            deferAutoAfterClear = false;
        }

        bool allowed = config.Enabled && available && config.AllowsScene(gpose, inDuty, inCutscene, inCombat);
        if (!allowed || cameraOpt is not { } camera)
        {
            if (!freeze && !allowed && visible) ResetScene();
            if (!freeze && !allowed) visible = false;
            spawnNextCommand = false;
            _ = ui.TakeNextRequest();
            _ = ui.TakeManualItem();
            return;
        }

        if (territory != territoryId)
        {
            ResetScene();
            territory = territoryId;
        }
        else if (!freeze && lastPlayer.HasValue && Vector3.DistanceSquared(pos, lastPlayer.Value) > 10000f)
        {
            ResetScene();
        }

        visible = true;
        lastPlayer = pos;
        scene.TrackMovement(pos, camera);

        if (ui.TakeManualItem() is { } manualItem)
        {
            pendingAutoItem = null;
            retryAutoAt = 0;
            scene.Spawn(manualItem, pos, yaw, camera);
            lastAutoSpawn = scene.Time;
        }
        else if (spawnNextCommand || ui.HasNextRequest)
        {
            if (catalog.Items.Count > 0 || !catalog.ScanPending)
            {
                spawnNextCommand = false;
                _ = ui.TakeNextRequest();
                pendingAutoItem = null;
                retryAutoAt = 0;
                if (catalog.Next(config.RandomOrder) is { } nextItem)
                {
                    scene.Spawn(nextItem, pos, yaw, camera);
                    lastAutoSpawn = scene.Time;
                }
            }
        }
        else if (!freeze && config.AutoSpawn && catalog.Items.Count > 0 && scene.Time >= retryAutoAt &&
                 (lastAutoSpawn == null || scene.Time - lastAutoSpawn.Value >= config.Interval))
        {
            pendingAutoItem ??= catalog.Next(config.RandomOrder);
            if (pendingAutoItem != null && scene.Spawn(pendingAutoItem, pos, yaw, camera))
            {
                pendingAutoItem = null;
                lastAutoSpawn = scene.Time;
            }
            else retryAutoAt = scene.Time + 0.5;
        }

        ready = true;
    }

    internal void SubmitDraw(CameraFrame camera, WorldDrawList draws, bool skipWindowMask = false)
    {
        if (ready) scene.Submit(camera, draws, skipWindowMask);
    }

    public void Dispose()
    {
        try { ui.Dispose(); }
        finally
        {
            catalog.Dispose();
            scene.Clear();
            cache.Dispose();
        }
    }
}
