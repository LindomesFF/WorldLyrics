using System.Runtime.InteropServices;
using System.Windows.Forms;
using Dalamud.Bindings.ImGui;
using WorldLyrics.Core.DepthOcclusion;
using WorldLyrics.Rendering;
using static WorldLyrics.Studio;

namespace WorldLyrics.Gallery;

internal sealed class GallerySettingsUi(GalleryOptions c, ImageCatalog catalog, ImageTextureCache cache, WorldImageScene scene, Action clear) : IDisposable
{
    private Task<string?>? folderBrowse;
    private readonly object browseLock = new();
    private Form? browseOwner;
    private Action? closeDialog;
    private bool disposed;
    private int selectedIndex = -1;
    private int observedTargetRevision = -1;
    private ImageItem? requestedManualItem;
    private bool requestedNext;
    internal bool EditingDirectory { get; private set; }
    internal bool HasNextRequest => requestedNext;
    internal bool HasManualRequest => requestedManualItem != null;
    internal bool HasSpawnRequest => requestedNext || requestedManualItem != null;

    internal void SyncCatalogTarget()
    {
        if (observedTargetRevision == catalog.TargetRevision) return;
        observedTargetRevision = catalog.TargetRevision;
        thumbs.Clear();
        selectedIndex = -1;
        requestedManualItem = null;
    }

    internal static readonly (GallerySpawnMode Mode, string Label)[] Placements =
    [
        (GallerySpawnMode.CameraFront, "镜头前方"),
        (GallerySpawnMode.PlayerFront, "角色前方"),
        (GallerySpawnMode.ForwardFan, "前方扇形随机"),
        (GallerySpawnMode.Around360, "360° 周围随机"),
        (GallerySpawnMode.TrailPath, "路侧广告牌（沿路两侧）"),
        (GallerySpawnMode.OverheadRing, "周身环绕漂浮"),
    ];

    private static readonly string[] PlacementNames = Placements.Select(static p => p.Label).ToArray();
    private static readonly string[] AnchorNames = ["钉在世界坐标", "弹性跟随角色", "定点舞台"];
    private static readonly string[] FrameModes = ["自动", "细边框", "无边框"];
    private static readonly string[] Effects = ["淡入", "升起", "缩放", "擦入"];
    private static readonly int[] ResolutionChoices = [512, 1024, 1536];
    private static readonly string[] ResolutionLabels = ["512 px（省显存）", "1024 px（推荐）", "1536 px（高清）"];

    public bool TakeNextRequest()
    {
        bool result = requestedNext;
        requestedNext = false;
        return result;
    }

    public ImageItem? TakeManualItem()
    {
        var item = requestedManualItem;
        requestedManualItem = null;
        return item;
    }

    private static string AnchorHint(GalleryOptions config) => config.LeavesTrail
        ? "路侧广告牌固定在世界坐标，走过后仍留在原地。"
        : config.EffectiveAnchor switch
        {
            WorldAnchorMode.Elastic => "图片会带轻柔弹性跟着角色移动，不会走丢。",
            WorldAnchorMode.Stage => "锁定一个地面点位后，新图片只围绕该点位生成（切图自动清除）。",
            _ => "图片留在生成时的世界坐标，走开后会留在原地。",
        };

    private int section, page, revision = -1;
    private const int PageSize = 12;
    private string search = "";
    private readonly List<int> matches = [];
    private readonly ImageTextureCache thumbs = cache.CreatePreviewCache();
    private static readonly ImageStyle Thumbnail = new(FrameMode.None, Vector3.One, 1, 0, false, 256);
    private bool separateFades = c.FadeIn != c.FadeOut;

    public bool Draw(string depthStatus)
    {
        EditingDirectory = false;
        SyncCatalogTarget();
        bool changed = PollFolderBrowse();
        changed |= Toggle("世界图片", ref c.Enabled, "显示图库中的图片", 10 * E);
        ImGui.SameLine();
        ImGui.BeginDisabled(catalog.Items.Count == 0);
        if (ImGui.Button("下一张"))
        {
            if (!c.Enabled) { c.Enabled = true; changed = true; }
            requestedNext = true;
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("清空画面")) clear();
        ImGui.SameLine();
        if (ImGui.Button("管理图库")) ImGui.OpenPopup("管理");
        if (ImGui.BeginPopup("管理"))
        {
            ImGui.SetNextItemWidth(23 * E);
            if (ImGui.InputTextWithHint("##directory", "图片文件夹", ref c.ImageDirectory, 512)) changed = true;
            EditingDirectory = ImGui.IsItemActive();
            if (ImGui.IsItemDeactivatedAfterEdit()) catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
            ImGui.SameLine();
            ImGui.BeginDisabled(folderBrowse is { IsCompleted: false });
            if (ImGui.Button("浏览")) StartFolderBrowse();
            ImGui.EndDisabled();
            if (ImGui.Checkbox("包含子文件夹", ref c.IncludeSubdirectories))
            {
                changed = true;
                catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
            }
            if (ImGui.Button("刷新图库"))
            {
                cache.ClearFailed();
                thumbs.Clear();
                catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
            }
            ImGui.SameLine();
            if (ImGui.Button("清理显存缓存")) { cache.Clear(); thumbs.Clear(); }
            ImGui.TextUnformatted($"图片与缩略图    {(cache.ResidentBytes + thumbs.ResidentBytes) / 1048576f:F1} MB");
            ImGui.TextDisabled("仅本地读取    PNG / JPG / WebP / BMP / GIF    ≤ 16 MB");
            ImGui.TextWrapped(catalog.Status);
            ImGui.EndPopup();
        }
        Tabs("gallery", ref section, ["图库与播放", "空间布局", "外观与动效"]);
        if (section == 0) changed |= DrawLibrary();
        if (section == 1) changed |= DrawSpaceTab(depthStatus);
        if (section == 2) changed |= DrawAppearanceTab();
        return changed;
    }

    private bool DrawLibrary()
    {
        bool changed = false;
        if (catalog.Items.Count == 0)
        {
            ImGui.TextWrapped(catalog.Status);
            ImGui.BeginDisabled(folderBrowse is { IsCompleted: false });
            if (ImGui.Button("选择图片文件夹")) StartFolderBrowse();
            ImGui.EndDisabled();
        }
        else
        {
            ImGui.SetNextItemWidth(W - 16 * E);
            bool reset = ImGui.InputTextWithHint("##search", "搜索图片文件名", ref search, 160);
            if (revision != catalog.Revision || reset)
            {
                revision = catalog.Revision;
                matches.Clear();
                string query = search.Trim();
                for (int i = 0; i < catalog.Items.Count; i++)
                    if (catalog.Items[i].DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)) matches.Add(i);
                page = 0;
                selectedIndex = -1;
            }
            int pages = Math.Max(1, (matches.Count + PageSize - 1) / PageSize);
            ImGui.SameLine();
            ImGui.BeginDisabled(page == 0);
            if (ImGui.Button("<")) { page--; selectedIndex = -1; }
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextUnformatted($"{page + 1} / {pages}");
            ImGui.SameLine();
            ImGui.BeginDisabled(page >= pages - 1);
            if (ImGui.Button(">")) { page++; selectedIndex = -1; }
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.TextDisabled($"{matches.Count} 张");
            Hint(catalog.Status);
            if (matches.Count == 0) ImGui.TextUnformatted("没有匹配的图片");
            var dl = ImGui.GetWindowDrawList();
            float w = (W - 3 * Gap) / 4, h = Math.Min(w * .60f, 5.3f * E);
            for (int i = 0; i < PageSize && i + page * PageSize < matches.Count; i++)
            {
                int index = matches[i + page * PageSize];
                var item = catalog.Items[index];
                if (i % 4 != 0) ImGui.SameLine();
                ImGui.PushID(i);
                var p = ImGui.GetCursorScreenPos();
                var size = new Vector2(w, h);
                if (ImGui.InvisibleButton("##photo", size)) selectedIndex = index;
                bool hot = ImGui.IsItemHovered();
                if (ImGui.IsItemVisible())
                {
                    dl.AddRectFilled(p, p + size, Hex(0x202128), .28f * E);
                    var texture = thumbs.Get(ImageTextureCache.Key.For(item, Thumbnail), out float aspect, out bool failed);
                    if (texture != null)
                    {
                        var fit = new Vector2(aspect, 1) * Math.Min((w - 6) / aspect, h - 6);
                        var min = p + (size - fit) * .5f;
                        dl.AddImage(texture.Handle, min, min + fit);
                    }
                    else
                    {
                        string state = failed ? "无法读取" : "···";
                        dl.AddText(p + (size - ImGui.CalcTextSize(state)) * .5f, Hex(Muted), state);
                    }
                    dl.AddRect(p, p + size, Hex(index == selectedIndex ? Coral : hot ? Muted : Line), .28f * E, ImDrawFlags.None, index == selectedIndex ? 2 : 1);
                }
                Hint(item.DisplayName);
                ImGui.PopID();
            }
            bool hasSelection = selectedIndex >= 0 && selectedIndex < catalog.Items.Count;
            ImGui.BeginDisabled(!hasSelection);
            if (ImGui.Button("投放所选图片") && hasSelection)
            {
                if (!c.Enabled) { c.Enabled = true; changed = true; }
                requestedManualItem = catalog.Items[selectedIndex];
            }
            ImGui.EndDisabled();
            if (hasSelection)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted(Fit(catalog.Items[selectedIndex].DisplayName, W));
            }
        }

        Caption("播放节奏");
        int mode = !c.AutoSpawn ? 0 : c.RandomOrder ? 2 : 1;
        if (Tabs("mode", ref mode, ["手动", "顺序", "随机"]))
        {
            c.AutoSpawn = mode != 0;
            if (c.AutoSpawn) c.RandomOrder = mode == 2;
            changed = true;
        }
        if (c.AutoSpawn) changed |= Range("生成间隔", ref c.Interval, 1, 60, "%.1f s");
        if (separateFades) changed |= Timing(ref c.FadeIn, ref c.Hold, ref c.FadeOut, 1.5f, 60);
        else
        {
            if (Range("过渡时长", ref c.FadeIn, .05f, 3, "%.2f s")) { c.FadeOut = c.FadeIn; changed = true; }
            changed |= Range("停留时间", ref c.Hold, 1.5f, 60, "%.1f s");
        }
        if (ImGui.SmallButton(separateFades ? "统一淡入淡出" : "分开调整淡入淡出"))
        {
            separateFades = !separateFades;
            if (!separateFades) { c.FadeOut = c.FadeIn; changed = true; }
        }
        return changed;
    }

    private bool DrawSpaceTab(string depthStatus)
    {
        Caption("空间布局");
        int mode = Array.FindIndex(Placements, p => p.Mode == c.Placement);
        if (mode < 0) mode = 2;
        bool changed = Select("生成位置", ref mode, PlacementNames);
        if (changed) c.Placement = Placements[mode].Mode;
        int anchor = (int)c.EffectiveAnchor;
        ImGui.BeginDisabled(c.LeavesTrail);
        if (Select("锚定方式", ref anchor, AnchorNames))
        {
            c.WorldAnchor = (WorldAnchorMode)anchor;
            changed = true;
        }
        ImGui.EndDisabled();
        Hint(AnchorHint(c));
        if (c.EffectiveAnchor == WorldAnchorMode.Stage)
        {
            ImGui.BeginDisabled(!scene.CanLockStage);
            if (ImGui.Button("锁定当前位置")) scene.LockStage();
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("清除舞台")) scene.ClearStage();
            ImGui.SameLine();
            ImGui.TextDisabled(scene.StagePosition is { } stage ? $"X {stage.X:F1}   Y {stage.Y:F1}   Z {stage.Z:F1}" : "尚未锁定");
        }
        changed |= SpatialControls(mode, ref c.Distance, ref c.Elevation, ref c.ImageHeight, ref c.MaxPlanes,
            ref c.RandomSpreadDeg, ref c.RandomDistanceRange, ref c.RandomElevationRange, WorldImageScene.Capacity, true);
        Caption("显示规则");
        Label("隐藏游戏 UI 时", 12);
        int hud = c.ShowImagesWhenUiHidden ? 0 : 1;
        if (Tabs("galleryHud", ref hud, ["保留图片", "一并隐藏"]))
        {
            c.ShowImagesWhenUiHidden = hud == 0;
            changed = true;
        }
        changed |= Scenes(ref c.HideInDuty, ref c.HideInCutscene, ref c.HideInCombat);
        changed |= Toggle("在 GPose 中显示", ref c.EnableGPose);
        if (DepthOcclusionRenderer.Included)
        {
            changed |= Toggle("图片 3D 深度遮挡    ·    实验性", ref c.DepthOcclusion);
            if (c.DepthOcclusion) ImGui.TextWrapped(depthStatus);
        }
        return changed;
    }

    private bool DrawAppearanceTab()
    {
        bool changed = false;
        Caption("图片边框");
        int frameMode = (int)c.FrameMode;
        if (Tabs("frame", ref frameMode, FrameModes, icons: true))
        {
            c.FrameMode = (FrameMode)frameMode;
            changed = true;
        }
        if (c.FrameMode != FrameMode.None)
        {
            changed |= Color("细框颜色", ref c.FrameColor);
            changed |= Range("细框不透明度", ref c.FrameOpacity, 0.05f, 1f, "%.2f");
            changed |= Range("圆角半径 (px)", ref c.CornerRadius, 0f, 32f, "%.0f");
        }

        Caption("画质与通透度");
        int resIndex = Array.IndexOf(ResolutionChoices, c.MaxTextureSide);
        if (resIndex < 0) resIndex = 1;
        if (Select("单图清晰度", ref resIndex, ResolutionLabels))
        {
            c.MaxTextureSide = ResolutionChoices[resIndex];
            changed = true;
        }
        changed |= Range("全局不透明度", ref c.Opacity, 0.15f, 1f, "%.2f");
        changed |= Toggle("远景距离淡化", ref c.DistanceFade);
        changed |= Range("单牌弧面弯曲度", ref c.PlaneCurvature, -1f, 1f, "%.2f");

        Caption("出入场与悬浮呼吸");
        int effect = (int)c.EntryEffect;
        if (Tabs("entry", ref effect, Effects, icons: true))
        {
            c.EntryEffect = (GalleryEntryEffect)effect;
            changed = true;
        }
        changed |= Toggle("悬浮呼吸", ref c.Hover);
        if (c.Hover)
        {
            changed |= Range("呼吸速度倍率", ref c.BreathSpeed, 0f, 4f, "%.2f");
            changed |= Range("呼吸幅度倍率", ref c.BreathAmplitude, 0f, 4f, "%.2f");
        }
        return changed;
    }

    private void StartFolderBrowse()
    {
        if (folderBrowse is { IsCompleted: false }) return;
        string initial = c.ImageDirectory;
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var owner = new Form { ShowInTaskbar = false };
                var handle = owner.Handle;
                using var retryClose = new System.Windows.Forms.Timer { Interval = 50 };
                void RequestClose()
                {
                    var popup = GetWindow(handle, 6);
                    if (popup != 0 && popup != handle) PostMessageW(popup, 0x0010, 0, 0);
                    retryClose.Start();
                }
                retryClose.Tick += (_, _) => RequestClose();
                lock (browseLock)
                {
                    if (disposed) { tcs.TrySetResult(null); return; }
                    browseOwner = owner;
                    closeDialog = RequestClose;
                }
                using var dialog = new FolderBrowserDialog
                {
                    Description = "选择本地图片文件夹",
                    UseDescriptionForTitle = true,
                    InitialDirectory = LocalFiles.TryResolveLocalPath(initial, out var safeInitial) &&
                        Directory.Exists(safeInitial) ? safeInitial : "",
                };
                tcs.TrySetResult(dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null);
            }
            catch
            {
                tcs.TrySetResult(null);
            }
            finally { lock (browseLock) { browseOwner = null; closeDialog = null; } }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        folderBrowse = tcs.Task;
    }

    private bool PollFolderBrowse()
    {
        if (folderBrowse is not { IsCompleted: true }) return false;
        string? picked = folderBrowse.GetAwaiter().GetResult();
        folderBrowse = null;
        if (string.IsNullOrWhiteSpace(picked)) return false;
        c.ImageDirectory = picked;
        catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
        return true;
    }

    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    public void Dispose()
    {
        thumbs.Dispose();
        lock (browseLock)
        {
            disposed = true;
            if (browseOwner is not { } owner || closeDialog == null) return;
            try { owner.BeginInvoke(closeDialog); }
            catch (InvalidOperationException) { }
        }
    }
}
