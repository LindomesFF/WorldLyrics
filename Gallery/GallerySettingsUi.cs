using System.Runtime.InteropServices;
using System.Windows.Forms;
using Dalamud.Bindings.ImGui;
using WorldLyrics.Core.DepthOcclusion;
using WorldLyrics.Rendering;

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
    private static readonly string[] FrameModes = ["自动（透明图无框 / 矩形图细框）", "全部使用极简细框", "无边框直出"];
    private static readonly string[] Effects = ["柔和淡入淡出", "轻浮升起", "缩放淡入", "流光擦入"];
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

    private static void Section(string title)
    {
        ImGui.Separator();
        ImGui.TextUnformatted(title);
    }

    private static void SmallHint(string text)
    {
        float fontScale = ImGuiP.GetCurrentWindowRead().FontWindowScale;
        ImGui.SetWindowFontScale(fontScale * 0.9f);
        ImGui.PushTextWrapPos();
        ImGui.TextDisabled(text);
        ImGui.PopTextWrapPos();
        ImGui.SetWindowFontScale(fontScale);
    }

    private static string AnchorHint(GalleryOptions config) => config.LeavesTrail
        ? "路侧广告牌固定在世界坐标，走过后仍留在原地。"
        : config.EffectiveAnchor switch
        {
            WorldAnchorMode.Elastic => "图片会带轻柔弹性跟着角色移动，不会走丢。",
            WorldAnchorMode.Stage => "锁定一个地面点位后，新图片只围绕该点位生成（切图自动清除）。",
            _ => "图片留在生成时的世界坐标，走开后会留在原地。",
        };

    public bool Draw(string depthStatus)
    {
        EditingDirectory = false;
        SyncCatalogTarget();
        bool changed = PollFolderBrowse();

        changed |= ImGui.Checkbox("启用世界图片", ref c.Enabled);
        ImGui.SameLine();
        ImGui.BeginDisabled(catalog.Items.Count == 0);
        if (ImGui.Button("立即投放下一张"))
        {
            if (!c.Enabled) { c.Enabled = true; changed = true; }
            requestedNext = true;
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("清空当前画面")) clear();

        ImGui.TextWrapped(catalog.Status);

        if (DepthOcclusionRenderer.Included)
        {
            changed |= ImGui.Checkbox("[实验性] 图片 3D 深度遮挡", ref c.DepthOcclusion);
            string status = !c.DepthOcclusion ? "已关闭" : (depthStatus == "已关闭" ? "等待可见的 3D 世界内容" : depthStatus);
            SmallHint($"3D 深度状态：{status}");
        }
        else
        {
            SmallHint(depthStatus);
        }

        if (ImGui.BeginTabBar("WorldLyricsGalleryTabs"))
        {
            if (ImGui.BeginTabItem("图库与轮播"))
            {
                changed |= DrawLibraryTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("图片空间与避让"))
            {
                changed |= DrawSpaceTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("外观与动效"))
            {
                changed |= DrawAppearanceTab();
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        return changed;
    }

    private bool DrawLibraryTab()
    {
        bool changed = false;
        Section("本地图片文件夹");
        float browseWidth = ImGui.CalcTextSize("浏览...").X + ImGui.GetStyle().FramePadding.X * 2f;
        float gap = ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(Math.Max(140f, ImGui.GetContentRegionAvail().X - browseWidth - gap));
        if (ImGui.InputText("##ImageDirectory", ref c.ImageDirectory, 512))
            changed = true;
        EditingDirectory = ImGui.IsItemActive();
        if (ImGui.IsItemDeactivatedAfterEdit()) catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
        ImGui.SameLine();
        ImGui.BeginDisabled(folderBrowse is { IsCompleted: false });
        if (ImGui.Button("浏览...")) StartFolderBrowse();
        ImGui.EndDisabled();

        if (ImGui.Checkbox("包含子文件夹", ref c.IncludeSubdirectories))
        {
            changed = true;
            catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
        }
        ImGui.SameLine();
        if (ImGui.Button("刷新图库"))
        {
            cache.ClearFailed();
            catalog.RefreshAsync(c.ImageDirectory, c.IncludeSubdirectories);
        }
        ImGui.SameLine();
        if (ImGui.Button("清理显存缓存"))
            cache.Clear();

        SmallHint($"仅读取所选文件夹中的图片（PNG / JPG / WebP / BMP / GIF，单文件 ≤ 16 MB），不联网上传或请求外部在线服务。当前显存占用：{cache.ResidentBytes / (1024f * 1024f):F1} MB（{cache.ResidentCount} 张）");

        Section("轮播与时长");
        changed |= ImGui.Checkbox("自动轮播浮现", ref c.AutoSpawn);
        if (c.AutoSpawn)
        {
            ImGui.Indent();
            changed |= ImGui.Checkbox("随机顺序（不连续重复）", ref c.RandomOrder);
            changed |= ImGui.SliderFloat("生成间隔 (s)", ref c.Interval, 1f, 60f, "%.1f", ImGuiSliderFlags.AlwaysClamp);
            ImGui.Unindent();
        }
        changed |= ImGui.SliderFloat("淡入 (s)", ref c.FadeIn, 0.05f, 3f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.SliderFloat("停留 (s)", ref c.Hold, 1.5f, 60f, "%.1f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.SliderFloat("淡出 (s)", ref c.FadeOut, 0.05f, 3f, "%.2f", ImGuiSliderFlags.AlwaysClamp);

        Section("手动投放指定图片");
        if (catalog.Items.Count == 0)
        {
            SmallHint("暂无可投放图片，请先指定包含图片的本地文件夹。");
        }
        else
        {
            if (selectedIndex < 0 || selectedIndex >= catalog.Items.Count) selectedIndex = 0;
            string currentName = catalog.Items[selectedIndex].DisplayName;
            if (ImGui.BeginCombo("选择图片", currentName))
            {
                for (int i = 0; i < catalog.Items.Count; i++)
                {
                    bool isSelected = i == selectedIndex;
                    if (ImGui.Selectable(catalog.Items[i].DisplayName, isSelected))
                        selectedIndex = i;
                    if (isSelected) ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
            if (ImGui.Button("投放所选图片"))
            {
                if (!c.Enabled) { c.Enabled = true; changed = true; }
                requestedManualItem = catalog.Items[selectedIndex];
            }
        }
        return changed;
    }

    private bool DrawSpaceTab()
    {
        bool changed = false;
        Section("生成与锚定");
        int mode = Array.FindIndex(Placements, p => p.Mode == c.Placement);
        if (mode < 0) mode = 2;
        if (ImGui.Combo("生成位置模式", ref mode, PlacementNames, PlacementNames.Length))
        {
            c.Placement = Placements[mode].Mode;
            changed = true;
        }

        int anchorMode = (int)c.EffectiveAnchor;
        ImGui.BeginDisabled(c.LeavesTrail);
        if (ImGui.Combo("锚定方式", ref anchorMode, AnchorNames, AnchorNames.Length))
        {
            c.WorldAnchor = (WorldAnchorMode)anchorMode;
            changed = true;
        }
        ImGui.EndDisabled();
        SmallHint(AnchorHint(c));

        if (c.EffectiveAnchor == WorldAnchorMode.Stage)
        {
            ImGui.Indent();
            ImGui.BeginDisabled(!scene.CanLockStage);
            if (ImGui.Button("锁定当前位置为舞台")) scene.LockStage();
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("清除舞台")) scene.ClearStage();
            ImGui.TextWrapped(scene.StagePosition is { } stage
                ? $"舞台已锁定  X {stage.X:F1}  Y {stage.Y:F1}  Z {stage.Z:F1}"
                : "舞台未锁定，图片以角色当前位置为基准生成。");
            ImGui.Unindent();
        }

        if (c.Placement is GallerySpawnMode.ForwardFan or GallerySpawnMode.Around360 or GallerySpawnMode.TrailPath)
        {
            ImGui.Indent();
            if (c.Placement == GallerySpawnMode.ForwardFan)
                changed |= ImGui.SliderFloat("扇形左右半角 (°)", ref c.RandomSpreadDeg, 10f, 180f, "%.0f", ImGuiSliderFlags.AlwaysClamp);
            if (c.Placement is GallerySpawnMode.ForwardFan or GallerySpawnMode.Around360)
            {
                changed |= ImGui.SliderFloat("随机距离浮动 (±m)", ref c.RandomDistanceRange, 0f, 12f, "%.1f", ImGuiSliderFlags.AlwaysClamp);
                changed |= ImGui.SliderFloat("随机高度浮动 (±m)", ref c.RandomElevationRange, 0f, 4f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            }
            if (c.Placement == GallerySpawnMode.TrailPath)
                SmallHint("图片沿行进路线左右交替排列，停步后沿最后行进方向继续。");
            ImGui.Unindent();
        }

        Section("尺寸与数量");
        string distLabel = c.Placement switch
        {
            GallerySpawnMode.OverheadRing => "漂浮半径（基准距离 m）",
            GallerySpawnMode.Around360 => "环绕半径 (m)",
            _ => "前方距离 (m)",
        };
        changed |= ImGui.SliderFloat(distLabel, ref c.Distance, 2.5f, 35f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.SliderFloat("相对角色脚底高度 (m)", ref c.Elevation, 0.2f, 8f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.SliderFloat("图片基准高度 (m)", ref c.ImageHeight, 0.4f, 6f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.SliderInt("最多同时存在张数", ref c.MaxPlanes, 1, WorldImageScene.Capacity, "%d", ImGuiSliderFlags.AlwaysClamp);

        Section("显示与避让");
        changed |= ImGui.Checkbox("自动避让游戏菜单窗口", ref c.OccludeByGameWindows);
        changed |= ImGui.Checkbox("副本内隐藏", ref c.HideInDuty);
        ImGui.SameLine();
        changed |= ImGui.Checkbox("过场动画 / 对话时隐藏", ref c.HideInCutscene);
        ImGui.SameLine();
        changed |= ImGui.Checkbox("战斗中隐藏", ref c.HideInCombat);
        changed |= ImGui.Checkbox("在 GPose 中显示", ref c.EnableGPose);
        return changed;
    }

    private bool DrawAppearanceTab()
    {
        bool changed = false;
        Section("极简视觉边界");
        int frameMode = (int)c.FrameMode;
        if (ImGui.Combo("边框模式", ref frameMode, FrameModes, FrameModes.Length))
        {
            c.FrameMode = (FrameMode)frameMode;
            changed = true;
        }
        if (c.FrameMode != FrameMode.None)
        {
            ImGui.Indent();
            changed |= ImGui.ColorEdit3("细框颜色", ref c.FrameColor);
            changed |= ImGui.SliderFloat("细框不透明度", ref c.FrameOpacity, 0.05f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            changed |= ImGui.SliderFloat("圆角半径 (px)", ref c.CornerRadius, 0f, 32f, "%.0f", ImGuiSliderFlags.AlwaysClamp);
            changed |= ImGui.Checkbox("轻柔背投影", ref c.SoftShadow);
            ImGui.Unindent();
        }

        Section("画质与通透度");
        int resIndex = Array.IndexOf(ResolutionChoices, c.MaxTextureSide);
        if (resIndex < 0) resIndex = 1;
        if (ImGui.Combo("单图最大清晰度", ref resIndex, ResolutionLabels, ResolutionLabels.Length))
        {
            c.MaxTextureSide = ResolutionChoices[resIndex];
            changed = true;
        }
        changed |= ImGui.SliderFloat("全局不透明度", ref c.Opacity, 0.15f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        changed |= ImGui.Checkbox("远景距离淡化", ref c.DistanceFade);
        changed |= ImGui.Checkbox("背面自动翻转正看", ref c.ReadableBackface);
        changed |= ImGui.SliderFloat("单牌弧面弯曲度", ref c.PlaneCurvature, -1f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp);

        Section("出入场与悬浮呼吸");
        int effect = (int)c.EntryEffect;
        if (ImGui.Combo("出入场动效", ref effect, Effects, Effects.Length))
        {
            c.EntryEffect = (GalleryEntryEffect)effect;
            changed = true;
        }
        changed |= ImGui.Checkbox("悬浮呼吸", ref c.Hover);
        if (c.Hover)
        {
            ImGui.Indent();
            changed |= ImGui.SliderFloat("呼吸速度倍率", ref c.BreathSpeed, 0f, 4f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            changed |= ImGui.SliderFloat("呼吸幅度倍率", ref c.BreathAmplitude, 0f, 4f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
            ImGui.Unindent();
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
        lock (browseLock)
        {
            disposed = true;
            if (browseOwner is not { } owner || closeDialog == null) return;
            try { owner.BeginInvoke(closeDialog); }
            catch (InvalidOperationException) { }
        }
    }
}
