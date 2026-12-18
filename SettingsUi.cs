using Dalamud.Bindings.ImGui;
using static WorldLyrics.Studio;
using WorldLyrics.Core.DepthOcclusion;
using WorldLyrics.Gallery;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

namespace WorldLyrics;

internal sealed partial class SettingsUi(Configuration c, LyricLibrary library, WorldScene scene, FontCatalog fonts, ParticleCatalog particles, GallerySettingsUi? galleryUi = null, TextureCache? previewCache = null, PlayerPicker? players = null) : IDisposable
{
    public bool Open;
    public bool FocusGalleryTab;
    public enum SceneAction { None, Import, Export, Rearrange, GenerateSelected, LegacyExport, LegacyImport }
    public SceneAction RequestedSceneAction;
    public string PoseStatus = "";
    private Sheet? pickerSheet;
    private readonly SortedSet<int> picked = [];
    private string filter = "";
    private bool includeTranslation;
    internal PortraitLine[] SelectedLyrics() => picked.Select(i => pickerSheet!.Lines[i])
        .Select(l => new PortraitLine(l.Original, includeTranslation && l.Translation.Length > 0 ? l.Translation : null)).ToArray();

    private string shareStatus = "";
    private const int PortraitInputBytes = 3 * SceneShare.MaxText * WorldScene.Capacity;
    private string portraitText = "";
    private string presetName = "";
    private string? requestedPortrait;
    private Task<CacheResult>? cacheClear;
    private readonly record struct CacheResult(string Message, string? ReloadSong = null);
    internal bool EditingLrcDirectory { get; private set; }
    internal bool HasPendingSceneWork => requestedPortrait != null || RequestedSceneAction != SceneAction.None;

    public string? TakePortrait()
    {
        var text = requestedPortrait;
        requestedPortrait = null;
        return text;
    }

    internal static readonly (SpawnMode Mode, string Label)[] Placements = [
        (SpawnMode.CameraFront, "镜头前方"), (SpawnMode.PlayerFront, "角色前方"),
        (SpawnMode.ForwardFan, "前方扇形随机"), (SpawnMode.Around360, "360° 周围随机"),
        (SpawnMode.TrailPath, "路侧广告牌（沿路两侧）"),
        (SpawnMode.OverheadRing, "周身环绕漂浮"),
    ];
    private static readonly string[] PlacementNames = Placements.Select(p => p.Label).ToArray();
    private static readonly string[] Effects = ["柔和淡入淡出", "轻浮升起", "缩放淡入", "自定义动效", "流光擦入"];
    private static readonly string[] Formations = ["单条多行", "弧形环绕", "错落阶梯", "纵深斜列", "360° 环形剧场", "双翼对称", "竖排侧翼"];

    private static readonly string[] ShapeNames = ["圆形光点", "菱形", "流星", "弯月", "四角星芒", "爱心", "本地自定义 PNG", "爪印", "音符", "泡泡", "雪花", "闪电", "四叶草"];
    private static readonly string[] FillNames = ["纯色", "双色渐变", "彩虹渐变"];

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

    internal static string AnchorHint(Configuration config) => config.LeavesTrail
        ? "路侧广告牌固定在世界坐标，走过后仍留在原地。"
        : config.EffectiveAnchor switch
        {
            WorldAnchorMode.Elastic => "字幕会带一点轻柔弹性跟着角色一起移动，不会走丢。",
            WorldAnchorMode.Stage => "锁定一个地面点位后，无论人走到哪，新字幕都只围绕该点位生成（切图自动清除）。",
            _ => "字幕留在生成时的原地，走开后会甩在身后，回头穿过去可触发碰撞。",
        };

    public bool Draw(Playback playback, string source, Sheet? sheet, bool frozen, Action preview, Action reload, Action toggleFreeze,
        Action<LyricVersion?> chooseVersion, Func<string, string>? depthStatusFor = null, bool holoBoardYielding = false)
    {
        if (!Open)
        {
            EditingLrcDirectory = false;
            return false;
        }
        EditingLrcDirectory = false;
        if (!ReferenceEquals(sheet, pickerSheet))
        {
            pickerSheet = sheet;
            picked.Clear();
        }
        using var theme = new Studio.Theme();
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowSizeConstraints(Vector2.Min(new Vector2(36 * E, 20 * E), display), display);
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(43 * E, 52 * E), display * .92f), ImGuiCond.FirstUseEver);
        bool changed = false;
        if (ImGui.Begin("WorldLyrics###WorldLyricsSettings", ref Open, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            changed |= Header(playback, source, frozen, preview, reload, toggleFreeze);
            if (FocusGalleryTab && galleryUi != null) { page = 3; FocusGalleryTab = false; }
            Tabs("main", ref page, Pages, true);
            ImGui.Spacing();
            if (page != 2 && versions != null) StopVersionSearch();
            if (page != 1 && previewInk != null) ClearSample();
            if (ImGui.BeginChild("##page" + page, new Vector2(0, 0)))
            {
                switch (page)
                {
                    case 0: changed |= DrawSpace(depthStatusFor); break;
                    case 1: changed |= DrawVisuals(); break;
                    case 2: changed |= DrawSong(playback, sheet, chooseVersion, source); break;
                    case 3: changed |= galleryUi?.Draw(depthStatusFor?.Invoke("gallery") ?? "已关闭") ?? false; break;
                    case 4: changed |= DrawBoardSettings(depthStatusFor?.Invoke("board") ?? "已关闭", holoBoardYielding); break;
                    case 5: changed |= DrawPose(); break;
                }
                ImGui.Spacing();
            }
            ImGui.EndChild();
        }
        ImGui.End();
        return changed;
    }

    private static readonly string[] Pages = ["世界空间", "文字与星光", "音乐与歌词", "世界图片", "悬浮板", "GPose 摆拍"];
    private int page, stylePage;

    private bool Header(Playback playback, string source, bool frozen, Action preview, Action reload, Action toggleFreeze)
    {
        var p = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        var track = playback.Track;
        var size = 3.1f * E;
        dl.AddRectFilled(p, p + new Vector2(size), Hex(0x462d33), .55f * E);
        for (int i = 0; i < 5; i++)
        {
            float h = (i switch { 0 => .7f, 1 => 1.25f, 2 => 1.9f, 3 => 1.05f, _ => .62f }) * E;
            var b = p + new Vector2(.65f + i * .41f, 2.46f) * E;
            dl.AddRectFilled(b - new Vector2(0, h), b + new Vector2(E * .21f, 0), Hex(Coral), E * .08f);
        }
        float w = W, actions = 18.6f * E, textWidth = w - actions - size - 1.5f * E;
        Vector2 left = p + new Vector2(size + E * .7f, .23f * E);
        bool locked = c.LockedPlayerApp.Length > 0;
        string app = PlayerOption.Label(locked ? c.LockedPlayerApp : track?.App ?? "");
        string title = track?.Title ?? (locked ? $"等待 {app}" : "等待播放");
        if (players != null) textWidth -= 1.4f * E;
        dl.AddText(left, Hex(0xfff6f3), Fit(title, textWidth));
        string duration = playback.Duration > 0 ? $" / {Time(playback.Duration)}" : "";
        string time = $"{Time(playback.Position)}{duration}";
        string artist = locked ? app : track?.Artist ?? "";
        var line = left + new Vector2(0, 1.53f * E);
        dl.AddText(line, Hex(Muted), track == null ? (locked ? "点击更换播放器" : "点击选择播放器") : Fit(artist, Math.Max(0, textWidth - ImGui.CalcTextSize(time).X - 2 * E)) + "   " + time);
        bool changed = false;
        if (players != null)
        {
            var area = new Vector2(w - actions - Gap, size);
            var center = p + new Vector2(area.X - .72f * E, .5f * size);
            if (ImGui.InvisibleButton("##choosePlayer", area))
            {
                players.RequestTitles();
                ImGui.OpenPopup("选择播放器");
            }
            bool hover = ImGui.IsItemHovered();
            if (hover) dl.AddRectFilled(p, p + area, Hex(Coral, .09f), E * .45f);
            uint color = Hex(hover || locked ? Coral : Muted);
            if (locked)
            {
                var r = E * .29f;
                dl.AddCircle(center - new Vector2(0, r * .65f), r, color, 18, E * .1f);
                dl.AddRectFilled(center + new Vector2(-1.55f, -.5f) * r, center + new Vector2(1.55f, 1.72f) * r, color, E * .13f);
            }
            else
            {
                var bottom = center + new Vector2(0, .18f * E);
                dl.AddLine(center + new Vector2(-.4f, -.2f) * E, bottom, color, E * .11f);
                dl.AddLine(center + new Vector2(.4f, -.2f) * E, bottom, color, E * .11f);
            }
            string state = locked ? $"已锁定 {app}" : players.Players.Holding ? $"正在跟随 {app}" : "自动跟随";
            Hint(track == null ? $"{state}，点击更换播放器" : $"{title} — {track.Artist}\n{state}    ·    点击更换\n{playback.Status}  ·  {source}");
            changed = PlayerMenu(players);
        }
        else ImGui.Dummy(new(w - actions - Gap, size));
        ImGui.SetCursorScreenPos(p + new Vector2(w - actions, (size - H) / 2));
        ImGui.BeginGroup();
        if (ImGui.Button("预览")) preview();
        ImGui.SameLine();
        if (ImGui.Button(frozen ? "解冻" : "冻结")) toggleFreeze();
        ImGui.SameLine();
        if (ImGui.Button("刷新")) reload();
        Hint("重新读取当前歌词");
        ImGui.SameLine();
        changed |= Toggle("启用歌词", ref c.Enabled, "启用世界空间歌词");
        ImGui.EndGroup();
        ImGui.Dummy(new Vector2(0, Math.Max(0, (size - H) / 2 - ImGui.GetStyle().ItemSpacing.Y)));
        return changed;
    }

    private bool PlayerMenu(PlayerPicker picker)
    {
        ImGui.SetNextWindowSizeConstraints(new(22 * E, 0), new(31 * E, 23 * E));
        if (!ImGui.BeginPopup("选择播放器")) return false;
        bool changed = false;
        bool locked = c.LockedPlayerApp.Length > 0;
        var menu = picker.Players;
        ImGui.TextDisabled("跟随哪个播放器");
        if (ImGui.Selectable(locked ? "恢复自动跟随" : "自动跟随", !locked))
        {
            c.LockedPlayerApp = "";
            picker.Choose(null);
            changed = true;
        }
        Hint("优先保持正在听的歌。点选下方播放器后，关闭它也不会跳到其他软件。");
        ImGui.Separator();
        if (locked && menu.Current == 0)
            ImGui.TextUnformatted(Fit($"等待 {PlayerOption.Label(c.LockedPlayerApp)}，也可以重新选择", 27 * E));
        if (menu.Items.Length == 0 && !locked) ImGui.TextDisabled("请先在播放器里放一首歌");
        foreach (var item in menu.Items)
        {
            if (item.App.Length == 0) continue;
            string name = PlayerOption.Label(item.App);
            string title = item.Title.Replace('\n', ' ').Replace('\r', ' ');
            string label = name + (title.Length == 0 ? "" : "    ·    " + title);
            bool current = item.Id == menu.Current;
            ImGui.PushID(item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (ImGui.Selectable(Fit(label, 23 * E).Replace("##", "＃＃") + "###player", current && locked,
                ImGuiSelectableFlags.None, new Vector2(25 * E, 0)))
            {
                c.LockedPlayerApp = item.App;
                picker.Choose(item);
                changed = true;
            }
            Hint($"{label}\n点击锁定，切歌和暂停都会跟随这个播放器。");
            ImGui.PopID();
        }
        ImGui.EndPopup();
        return changed;
    }

    private bool DrawSpace(Func<string, string>? depthStatusFor)
    {
        Caption("空间布局");
        int mode = Math.Max(0, Array.FindIndex(Placements, p => p.Mode == c.Placement));
        float half = (W - Gap) * .5f;
        bool changed = Select("生成位置", ref mode, PlacementNames, half - E * 5, 5);
        if (changed)
        {
            c.Placement = Placements[mode].Mode;
            c.CameraHeading = c.Placement == SpawnMode.CameraFront;
        }
        ImGui.SameLine();
        int anchor = (int)c.EffectiveAnchor;
        ImGui.BeginDisabled(c.LeavesTrail);
        if (Select("锚定方式", ref anchor, ["钉在世界坐标", "弹性跟随角色", "定点舞台"], -1, 5))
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
        ImGui.Spacing();
        changed |= SpatialControls(mode, ref c.Distance, ref c.Elevation, ref c.TextHeight, ref c.MaxPlanes,
            ref c.RandomSpreadDeg, ref c.RandomDistanceRange, ref c.RandomElevationRange, 16);
        Caption("显示时长");
        changed |= Timing(ref c.FadeIn, ref c.Hold, ref c.FadeOut, 1, 30);
        Caption("显示规则");
        Label("隐藏游戏 UI 时", 12);
        int hud = c.ShowLyricsWhenUiHidden ? 0 : 1;
        if (Tabs("hud", ref hud, ["保留歌词", "一并隐藏"])) { c.ShowLyricsWhenUiHidden = hud == 0; changed = true; }
        changed |= Scenes(ref c.HideInDuty, ref c.HideInCutscene, ref c.HideInCombat);
        changed |= Toggle("智能构图与歌词避让", ref c.SmartComposition, "新句避开角色和旧句，唱完后逐渐变淡。周身环绕时建议关闭。");
        if (DepthOcclusionRenderer.Included)
        {
            changed |= Toggle("3D 深度遮挡    ·    实验性", ref c.DepthOcclusion);
            if (c.DepthOcclusion && depthStatusFor != null) ImGui.TextWrapped(depthStatusFor("lyrics"));
        }
        return changed;
    }

    private bool DrawPose()
    {
        bool changed = false;
        Section("显示与冻结");
        changed |= ImGui.Checkbox("允许 GPose 显示", ref c.EnableGPose);
        if (c.EnableGPose)
        {
            ImGui.Indent();
            changed |= ImGui.Checkbox("进入 GPose 时自动冻结字幕", ref c.GPoseFreeze);
            ImGui.Unindent();
        }
        Section("摆拍内容与阵型");
        ImGui.TextUnformatted("摆拍字幕内容（每行一句，按回车换行）：");
        int capacity = Math.Clamp(System.Text.Encoding.UTF8.GetByteCount(portraitText) + 256, 8192, PortraitInputBytes + 1);
        ImGui.InputTextMultiline("##PortraitText", ref portraitText, capacity, new Vector2(-1, 72));
        int anchor = (int)c.Anchor;
        if (Choice("生成锚点", ref anchor, ["镜头前方", "角色自身"]))
        {
            c.Anchor = (PoseAnchorKind)anchor;
            changed = true;
        }
        int formation = (int)c.Formation;
        if (ImGui.Combo("生成阵型", ref formation, Formations, Formations.Length))
        {
            c.Formation = (PoseFormation)formation;
            changed = true;
        }
        if (c.Formation != PoseFormation.Multiline)
        {
            ImGui.Indent();
            int split = (int)c.Split;
            if (Choice("拆分方式", ref split, ["自动（多行按行，单行按词/字）", "按行", "按单字"]))
            {
                c.Split = (PoseSplit)split;
                changed = true;
            }
            ImGui.Unindent();
        }
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(portraitText));
        if (ImGui.Button("按锚点生成摆拍字幕")) requestedPortrait = portraitText.Trim();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("清空全部字幕")) scene.Clear();
        if (ImGui.TreeNode("从当前歌曲选句"))
        {
            DrawPicker();
            ImGui.TreePop();
        }
        Section("重排与快照");
        ImGui.BeginDisabled(!scene.Planes.Any(p => p.Recipe == null));
        if (ImGui.Button("重排当前字幕为所选阵型")) RequestedSceneAction = SceneAction.Rearrange;
        if (ImGui.Button("导出摆拍快照到剪贴板")) RequestedSceneAction = SceneAction.Export;
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("从剪贴板导入摆拍快照")) RequestedSceneAction = SceneAction.Import;
        if (ImGui.TreeNode("完整冻结场景（WLS1）"))
        {
            ImGui.BeginDisabled(!scene.Frozen || scene.Planes.Count == 0);
            if (ImGui.Button("复制冻结场景码")) RequestedSceneAction = SceneAction.LegacyExport;
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("从剪贴板还原并冻结场景")) RequestedSceneAction = SceneAction.LegacyImport;
            ImGui.TreePop();
        }
        if (PoseStatus.Length > 0) ImGui.TextWrapped(PoseStatus);
        if (scene.Selected != null) Section("单牌微调");
        DrawPoseControls();
        return changed;
    }

    internal string BoardStatus => !c.Board.Enabled ? "已关闭" : scene.Board.Mode switch
    {
        BoardMode.Stay => "原地留驻",
        BoardMode.Showcase => "眼前展示",
        BoardMode.Orbit => "停步环绕",
        _ => c.Board.LeftShoulder ? "左肩跟随" : "右肩跟随",
    };

    private bool DrawBoardSettings(string depthStatus, bool holoBoardYielding)
    {
        var b = c.Board;
        if (holoBoardYielding)
        {
            ImGui.TextColored(new Vector4(0.55f, 0.85f, 1f, 1f),
                "已检测到 WorldHolo 悬浮板正在启用并独占接管，本插件内置悬浮板已自动退让（在 WorldHolo 中停用悬浮板后自动恢复）。");
            ImGui.Separator();
        }
        bool changed = ImGui.Checkbox("启用随行悬浮板", ref b.Enabled);
        if (changed && !b.Enabled) scene.Board.Reset();
        ImGui.SameLine();
        ImGui.TextDisabled(holoBoardYielding && b.Enabled ? "已退让给 WorldHolo" : BoardStatus);
        ImGui.BeginDisabled(!b.Enabled);
        BoardButtons();
        ImGui.EndDisabled();
        changed |= ImGui.Checkbox("显示迷你控制条", ref b.ShowBar);
        if (DepthOcclusionRenderer.Included)
        {
            changed |= ImGui.Checkbox("[实验性] 留驻/展示时 3D 深度遮挡", ref b.DepthOcclusion);
            string hint = !b.DepthOcclusion ? "已关闭"
                : scene.Board.Mode is not (BoardMode.Stay or BoardMode.Showcase) && !scene.Frozen
                    ? "当前为跟随/环绕模式，暂不遮挡（切为留驻或冻结时自动生效）"
                    : depthStatus == "已关闭" ? "等待可见的 3D 世界内容" : depthStatus;
            SmallHint($"3D 深度状态：{hint}");
        }
        Section("位置与跟随");
        int shoulder = b.LeftShoulder ? 1 : 0;
        if (Choice("肩侧", ref shoulder, ["右肩", "左肩"])) { b.LeftShoulder = shoulder == 1; changed = true; }
        changed |= ImGui.SliderFloat("肩侧距离（米）", ref b.Side, 0.2f, 3, "%.2f");
        changed |= ImGui.SliderFloat("前后偏移（米）", ref b.Forward, -3, 3, "%.2f");
        changed |= ImGui.SliderFloat("离地高度（米）", ref b.Height, 0.3f, 3.5f, "%.2f");
        int facing = b.FacePlayerHeading ? 1 : 0;
        if (Choice("朝向", ref facing, ["阻尼面向镜头", "跟随角色朝向"])) { b.FacePlayerHeading = facing == 1; changed = true; }
        changed |= ImGui.Checkbox("停步后自动环绕", ref b.AutoOrbit);
        Section("星轨悬镜");
        SmallHint("正文与译文同步「文字与星光」的字体、配色、发光和扫光。");
        changed |= ImGui.SliderFloat("悬浮板尺寸倍率", ref b.Scale, 0.5f, 2, "%.2f");
        changed |= ImGui.SliderFloat("正文字号倍率", ref b.TextScale, 0.5f, 2, "%.2f");
        changed |= ImGui.ColorEdit3("星轨弧环颜色", ref b.RingColor);
        changed |= ImGui.SliderFloat("星轨透明度", ref b.RingOpacity, 0, 1, "%.2f");
        changed |= ImGui.ColorEdit3("星芒光核颜色", ref b.CoreColor);
        return changed;
    }

    private void BoardButtons()
    {
        if (ImGui.SmallButton("跟随")) scene.Board.SetMode(BoardMode.Follow);
        ImGui.SameLine();
        if (ImGui.SmallButton("留驻")) scene.Board.SetMode(BoardMode.Stay);
        ImGui.SameLine();
        if (ImGui.SmallButton("环绕")) scene.Board.ToggleMode(BoardMode.Orbit);
    }

    private float barAlpha = 0.38f;
    internal void DrawBoardBar()
    {
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().WorkPos + new Vector2(32, 160), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowBgAlpha(0.52f);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, barAlpha);
        if (ImGui.Begin("悬浮板控制条###WorldLyricsBoardBar", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoDocking))
        {
            var origin = ImGui.GetCursorScreenPos();
            float h = ImGui.GetTextLineHeight();
            ImGui.InvisibleButton("##拖动", new Vector2(h * 0.85f, h));
            var list = ImGui.GetWindowDrawList();
            uint color = ImGui.GetColorU32(ImGuiCol.TextDisabled);
            for (int i = 0; i < 2; i++)
            {
                var top = origin + new Vector2(h * (0.28f + 0.21f * i), h * 0.20f);
                list.AddLine(top, top + new Vector2(0, h * 0.60f), color);
            }
            bool dragging = ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left);
            if (dragging) ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("拖动控制条");
            ImGui.SameLine();
            BoardButtons();
            barAlpha = float.Lerp(barAlpha, dragging || ImGui.IsWindowHovered() ? 1 : 0.38f,
                1 - MathF.Exp(-10 * ImGui.GetIO().DeltaTime));
        }
        ImGui.End();
        ImGui.PopStyleVar();
    }

    private void DrawPicker()
    {
        if (pickerSheet is not { Lines.Length: > 0 })
        {
            ImGui.TextUnformatted("当前没有已加载的歌词。");
            return;
        }
        ImGui.InputText("关键词过滤", ref filter, 256);
        ImGui.Checkbox("带译文生成", ref includeTranslation);
        ImGui.SameLine();
        if (ImGui.Button("全清勾选")) picked.Clear();
        if (ImGui.BeginChild("##LyricsList", new Vector2(0, 155)))
        {
            int rendered = 0;
            for (int i = 0; i < pickerSheet.Lines.Length; i++)
            {
                var lyric = pickerSheet.Lines[i];
                if (string.IsNullOrWhiteSpace(lyric.Original) ||
                    !(lyric.Original.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                      lyric.Translation.Contains(filter, StringComparison.OrdinalIgnoreCase))) continue;
                if (rendered == 512)
                {
                    ImGui.TextUnformatted("仅显示前 512 条匹配歌词，可输入更具体的关键词。");
                    break;
                }
                rendered++;
                ImGui.PushID(i);
                bool selected = picked.Contains(i);
                if (ImGui.Checkbox("##Pick", ref selected))
                {
                    if (selected) picked.Add(i); else picked.Remove(i);
                }
                ImGui.SameLine();
                ImGui.TextWrapped($"[{Time(lyric.Ms / 1000d)}] {lyric.Original}");
                if (includeTranslation && lyric.Translation.Length != 0) ImGui.TextWrapped(lyric.Translation);
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
        ImGui.BeginDisabled(picked.Count == 0);
        if (ImGui.Button("按所选阵型生成选中句")) RequestedSceneAction = SceneAction.GenerateSelected;
        ImGui.SameLine();
        if (ImGui.Button("填入自定义输入框"))
        {
            var lines = SelectedLyrics();
            long bytes = lines.Sum(l => (long)System.Text.Encoding.UTF8.GetByteCount(l.Text) +
                (l.Translation == null ? 0 : 1 + System.Text.Encoding.UTF8.GetByteCount(l.Translation))) + lines.Length - 1;
            if (bytes <= PortraitInputBytes)
                portraitText = string.Join("\n", lines.Select(l => l.Translation == null ? l.Text : l.Text + "\n" + l.Translation));
            else PoseStatus = "所选歌词超出输入框容量，请减少选句。";
        }
        ImGui.EndDisabled();
    }

    private bool DrawVisuals()
    {
        var before = c.Raster;
        var dynamics = c.Dynamics;
        bool changed = DrawPresets();
        DrawSample();
        if (Tabs("style", ref stylePage, ["排版", "配色", "立体装饰", "动效", "粒子"])) ImGui.SetScrollY(0);
        switch (stylePage)
        {
            case 0: changed |= DrawTypography(); break;
            case 1: changed |= DrawMaterial(); break;
            case 2:
                Caption("立体与弧度");
                changed |= Toggle("立体厚度", ref c.Extrusion);
                if (c.Extrusion)
                {
                    changed |= Range("厚度", ref c.Thickness, .02f, .45f, "%.2f m");
                    changed |= Count("背衬层数", ref c.ExtrusionLayers, 2, 8);
                }
                if (Slider("弯曲度", c.Dynamics.PlaneCurvature, -1, 1, out var curve))
                    c.Dynamics = c.Dynamics with { PlaneCurvature = curve };
                Caption("装饰");
                DrawDecoration();
                break;
            case 3:
                Caption("出入场与扫光");
                changed |= DrawMotion();
                Caption("人物碰撞");
                changed |= DrawInteraction();
                break;
            case 4: changed |= DrawParticles(); break;
        }
        return changed || before != c.Raster || dynamics != c.Dynamics;
    }

    private void DrawSample()
    {
        var dl = ImGui.GetWindowDrawList();
        Vector2 p = ImGui.GetCursorScreenPos(), size = new(W, 9.6f * E);
        var end = p + size;
        dl.PushClipRect(p, end, true);
        uint sky = Hex(0x131a31), horizon = Hex(0x405876), water = Hex(0x101826);
        var shore = p + size * new Vector2(1, .77f);
        dl.AddRectFilledMultiColor(p, shore, sky, sky, horizon, horizon);
        dl.AddRectFilledMultiColor(new(p.X, shore.Y), end, horizon, horizon, water, water);
        float t = (float)(ImGui.GetTime() % 600);
        for (int i = 1; i <= 76; i++)
        {
            Vector2 star = p + size * new Vector2((i * 173 % 317) / 317f, .57f * (i * 137 % 211) / 211f);
            dl.AddCircleFilled(star, .045f * E, Hex(0xdbe7ff, .55f + .28f * MathF.Sin(t + i)), 5);
        }
        for (int j = 0; j < 3; j++)
        {
            Vector2 Ridge(int i)
            {
                float x = i / 64f;
                float y = .27f + .14f * j + .25f * MathF.Sin(x * 3.14f) + .048f * MathF.Sin(x * 22 + j * 4) + .025f * MathF.Sin(i * 2.24f);
                return p + size * new Vector2(x, Math.Min(.769f, y));
            }
            for (int i = 0; i < 64; i++)
            {
                var a = Ridge(i); var b = Ridge(i + 1);
                dl.AddQuadFilled(a, b, new(b.X, shore.Y), new(a.X, shore.Y), Hex(j == 0 ? 0x253b56 : j == 1 ? 0x1a2e48 : 0x122135));
            }
        }
        for (int i = 1; i < 54; i++)
        {
            Vector2 a = p + size * new Vector2((i * 89 % 113) / 113f, .78f + (i * 31 % 53) / 245f);
            dl.AddLine(a, a + new Vector2(E * (.5f + .6f * MathF.Sin(i * .33f)), 0), Hex(0xcad9ff, .21f));
        }
        var center = p + size * .5f;
        var ink = new Ink(c, sampleGeneration);
        if (previewInk != null && !previewInk.Equals(ink)) previewCache?.Clear();
        previewInk = ink;
        const string sample = "Where the river meets the stars";
        var key = new TextureCache.Key(sample, c.Translation ? "河流与星光相遇" : null, ink);
        var texture = previewCache?.Get(ref key, out _, out _);
        if (texture != null)
        {
            var dims = new Vector2(texture.Width, texture.Height * .5f);
            var half = dims * (.5f * Math.Min(size.X * .8f / dims.X, size.Y * .92f / dims.Y));
            dl.AddImage(texture.Handle, center - half, center + half, Vector2.Zero, TextRaster.FaceUvMax, Hex(0xffffff, c.Opacity));
        }
        else dl.AddText(center - ImGui.CalcTextSize(sample) * .5f, ImGui.GetColorU32(new Vector4(c.Color, c.Opacity)), sample);
        if (c.Particles)
        {
            var brush = ParticleBrush.Resolve(c.Dynamics, ink, particles);
            for (int i = 0; i < Math.Min(c.ParticleCount, 32); i++)
            {
                float a = i * 2.4f, u = t * c.Dynamics.ParticleSpeed;
                float x = (i * 17 % 31) / 32f + .028f, y = i % 2 == 0 ? .15f : .84f;
                Vector2 drift = c.Dynamics.Drift switch
                {
                    ParticleDrift.Orbit => new(MathF.Cos(a + u), MathF.Sin(a + u)),
                    ParticleDrift.Scatter => new Vector2(MathF.Cos(a), MathF.Sin(a)) * MathF.Sin(u),
                    ParticleDrift.Breeze => new(MathF.Sin(u + a) * 2, .25f * MathF.Cos(u + a)),
                    _ => new(.3f * MathF.Sin(u + a), ((a + u) % 2 - 1) * (c.Dynamics.Drift == ParticleDrift.Rise ? -1 : 1)),
                };
                brush.Draw(dl, p + size * new Vector2(x, y) + E * drift, .17f * E, .8f);
            }
        }
        dl.PopClipRect();
        ImGui.Dummy(size);
        Hint("字体、配色与粒子预览。使用顶部预览可在游戏场景中查看完整动效。");
    }

    private int sampleGeneration;
    private Ink? previewInk;

    private bool DrawMotion()
    {
        var d = c.Dynamics;
        bool changed = false;
        int effect = (int)c.EntryEffect;
        if (Select("出入场动效", ref effect, Effects))
        {
            c.EntryEffect = (EntryEffect)effect;
            changed = true;
        }
        if (c.EntryEffect == EntryEffect.Custom)
        {
            var entry = d.EntryOffset;
            var exit = d.ExitOffset;
            if (ImGui.DragFloat3("入场位移 (m)", ref entry, .02f, -3, 3, "%.2f", ImGuiSliderFlags.AlwaysClamp)) d = d with { EntryOffset = entry };
            if (ImGui.DragFloat3("退场位移 (m)", ref exit, .02f, -3, 3, "%.2f", ImGuiSliderFlags.AlwaysClamp)) d = d with { ExitOffset = exit };
            if (Slider("起始缩放", d.StartScale, 0.25f, 2.5f, out var v)) d = d with { StartScale = v };
            if (Slider("结束缩放", d.EndScale, 0.25f, 2.5f, out v)) d = d with { EndScale = v };
            if (Slider("入场旋转 (°)", d.EntryRoll, -30, 30, out v)) d = d with { EntryRoll = v };
            if (Slider("退场旋转 (°)", d.ExitRoll, -30, 30, out v)) d = d with { ExitRoll = v };
            if (Slider("入场闪光强度", d.EntryFlash, 0, 1, out v)) d = d with { EntryFlash = v };
            int curve = (int)d.Curve;
            if (Select("缓动曲线", ref curve, ["Linear", "OutCubic", "EaseInOutSine", "BackOut", "Smooth"])) d = d with { Curve = (MotionCurve)curve };
        }
        changed |= Toggle("当前句柔和扫光", ref c.LyricSweep);
        if (c.LyricSweep)
        {
            var color = d.SweepColor;
            bool own = d.OwnSweepColor;
            if (Toggle("独立扫光颜色", ref own)) d = d with { OwnSweepColor = own };
            if (own)
            {
                if (Color("扫光颜色", ref color)) d = d with { SweepColor = color };
            }
            if (Slider("光带宽度", d.SweepWidth, 0.03f, 0.4f, out var v)) d = d with { SweepWidth = v };
            if (Slider("扫光亮度倍率", d.SweepBrightness, 0, 2, out v)) d = d with { SweepBrightness = v };
        }
        if (c.LyricSweep || c.EntryEffect == EntryEffect.SweepReveal)
        {
            int direction = (int)d.SweepDirection;
            if (Select("扫光方向", ref direction, ["从左到右", "中心向外", "从右到左"])) d = d with { SweepDirection = (SweepDirection)direction };
        }
        changed |= Toggle("悬浮呼吸", ref c.Hover);
        if (c.Hover)
        {
            if (Slider("呼吸速度倍率", d.BreathHz / (1.1f / MathF.Tau), 0, 8, out var v)) d = d with { BreathHz = v * (1.1f / MathF.Tau) };
            if (Slider("呼吸幅度倍率", d.BreathAmplitude / 0.045f, 0, 6, out v)) d = d with { BreathAmplitude = v * 0.045f };
        }
        c.Dynamics = d;
        return changed;
    }

    private bool DrawParticles()
    {
        Caption("粒子形状");
        var d = c.Dynamics;
        var shape = d.Shape;
        bool changed = ShapeGrid(ref shape, ref c.Particles, true);
        if (c.Particles)
        {
            if (shape == ParticleShape.CustomPng)
            {
                string texture = d.ParticleTexture;
                if (ChooseTexture(ref texture)) d = d with { ParticleTexture = texture };
            }
            int direction = (int)d.Drift;
            Label("飘动方向");
            if (Tabs("drift", ref direction, ["上升", "下落", "环绕", "四散", "横向微风"], icons: true)) d = d with { Drift = (ParticleDrift)direction };
            changed |= Count("每句数量", ref c.ParticleCount, 1, VisualStyle.MaxParticles);
            if (Slider("尺寸", d.ParticleSize, .25f, 3, out var v)) d = d with { ParticleSize = v };
            if (Slider("速度", d.ParticleSpeed, 0, 4, out v)) d = d with { ParticleSpeed = v };
            int follow = d.FollowGlow ? 0 : 1;
            Label("粒子颜色");
            if (Tabs("color", ref follow, ["跟随文字", "自定义"])) d = d with { FollowGlow = follow == 0 };
            var color = d.ParticleColor;
            if (!d.FollowGlow && Color("自定义颜色", ref color)) d = d with { ParticleColor = color };
            if (d.Shape != shape) d = d with { Shape = shape };
            c.Dynamics = d;
        }
        return changed;
    }

    private bool ShapeGrid(ref ParticleShape shape, ref bool enabled, bool full)
    {
        int cols = full ? 7 : 6;
        float w = (W - (cols - 1) * Gap) / cols, h = 3.55f * E;
        bool changed = false;
        var dl = ImGui.GetWindowDrawList();
        for (int i = 0; i < (full ? 14 : 12); i++)
        {
            int j = full ? i - 1 : i;
            int id = j == 12 ? 6 : j >= 6 ? j + 1 : j;
            if (i % cols != 0) ImGui.SameLine();
            var p = ImGui.GetCursorScreenPos();
            ImGui.PushID(i);
            if (ImGui.InvisibleButton("##particle", new Vector2(w, h)))
            {
                enabled = id >= 0;
                if (enabled) shape = (ParticleShape)id;
                if (full && enabled && c.ParticleCount == 0) c.ParticleCount = 14;
                changed = true;
            }
            bool selected = enabled ? id == (int)shape : id < 0;
            bool hot = ImGui.IsItemHovered();
            dl.AddRectFilled(p, p + new Vector2(w, h), Hex(selected ? 0x523137 : hot ? 0x3c3e48 : 0x22242b), .37f * E);
            dl.AddRect(p, p + new Vector2(w, h), Hex(selected ? Coral : hot ? Muted : Studio.Line), .37f * E, ImDrawFlags.None, selected ? 2 : 1);
            var center = p + new Vector2(w, h) * .5f;
            float r = E * .71f;
            uint fg = Hex(0xfff5f2);
            if (id < 0)
            {
                dl.AddCircle(center, r, fg, 24, 1.8f);
                dl.AddLine(center - new Vector2(.7f, -.7f) * r, center + new Vector2(.7f, -.7f) * r, fg, 1.8f);
            }
            else if (id == 6)
            {
                dl.AddLine(center - new Vector2(0, r), center + new Vector2(0, r), fg, 2);
                dl.AddLine(center - new Vector2(r, 0), center + new Vector2(r, 0), fg, 2);
            }
            else new ParticleBrush((ParticleShape)id, Vector3.One, Vector3.One, 1, null).Draw(dl, center, E * .38f, 1);
            Hint(id < 0 ? "关闭粒子" : ShapeNames[id]);
            ImGui.PopID();
        }
        return changed;
    }

    private bool ChooseTexture(ref string texture)
    {
        var before = texture;
        if (ImGui.BeginCombo("本地贴图", texture == "" ? "圆形光点（默认）" : texture))
        {
            if (ImGui.Selectable("圆形光点（默认）", texture == "")) texture = "";
            foreach (var name in particles.Names)
                if (ImGui.Selectable(name, texture == name)) texture = name;
            ImGui.EndCombo();
        }
        DrawTextureLibrary();
        if (texture.Length != 0 && !particles.Contains(texture))
            ImGui.TextUnformatted("所选贴图不可用，已回退到圆形光点。");
        return texture != before;
    }

    private void DrawTextureLibrary()
    {
        Hint(particles.DirectoryPath);
        if (ImGui.Button("刷新本地粒子")) particles.Refresh();
        Hint(particles.Status + "\n" + particles.DirectoryPath);
    }

    private bool DrawInteraction()
    {
        ReadOnlySpan<InteractionMode> modes = [InteractionMode.None, InteractionMode.Shatter, InteractionMode.Crystal, InteractionMode.WaterRipple, InteractionMode.Meteor];
        var d = c.Dynamics;
        int index = modes.IndexOf(d.Interaction);
        bool changed = Select("碰撞效果", ref index, ["关闭", "光尘破碎", "字块撞飞", "水波涟漪", "流星坠落"]);
        if (changed)
        {
            d = d with { Interaction = modes[index] };
            c.Shatter = d.Interaction != InteractionMode.None;
        }
        if (d.Interaction is InteractionMode.Shatter or InteractionMode.Crystal)
        {
            bool dust = d.Interaction == InteractionMode.Shatter;
            changed |= Range(dust ? "逸散强度" : "字块撞飞强度", ref c.ShatterStrength, 0.25f, 2, "%.2f");

        }
        if (d.Interaction == InteractionMode.WaterRipple)
        {
            if (Slider("涟漪强度", d.RippleStrength, 0, 2, out var value)) d = d with { RippleStrength = value };
            if (Slider("扩散速度", d.RippleSpeed, 0.5f, 8, out value)) d = d with { RippleSpeed = value };
            if (Slider("波纹频率", d.RippleFrequency, 0.5f, 5, out value)) d = d with { RippleFrequency = value };
        }
        c.Dynamics = d;
        return changed;
    }

    private static bool Slider(string label, float current, float min, float max, out float value)
    {
        value = current;
        return Range(label, ref value, min, max, "%.2f");
    }

    private static bool Choice(string label, ref int current, string[] options) =>
        ImGui.Combo(label, ref current, options, options.Length);

    private bool DrawTypography()
    {
        Caption("通用排版");

        bool changed = ChooseFont("原文字体", ref c.Font);
        ImGui.SameLine();
        var bold = c.Raster.Bold;
        if (ImGui.Checkbox("粗体", ref bold))
            c.Raster = c.Raster with { Bold = bold };
        ImGui.SameLine();
        var italic = c.Raster.Italic;
        if (ImGui.Checkbox("斜体", ref italic))
            c.Raster = c.Raster with { Italic = italic };
        var letterSpacing = c.Raster.LetterSpacing;
        if (Range("字距 (px)", ref letterSpacing, -3, 20, "%.2f"))
            c.Raster = c.Raster with { LetterSpacing = letterSpacing };
        var lineSpacing = c.Raster.LineSpacing;
        if (Range("行距 (px)", ref lineSpacing, -8, 32, "%.2f"))
            c.Raster = c.Raster with { LineSpacing = lineSpacing };
        Caption("译文排版");
        var translationFont = c.Raster.TranslationFont;
        if (ChooseFont("译文字体", ref translationFont, allowFollow: true))
            c.Raster = c.Raster with { TranslationFont = translationFont };
        var translationScale = c.Raster.TranslationScale;
        if (Range("译文字号比例", ref translationScale, 0.5f, 1.2f, "%.2f"))
            c.Raster = c.Raster with { TranslationScale = translationScale };
        var translationOpacity = c.Raster.TranslationOpacity;
        if (Range("译文透明度", ref translationOpacity, 0.3f, 1, "%.2f"))
            c.Raster = c.Raster with { TranslationOpacity = translationOpacity };
        var translationOwnColor = c.Raster.TranslationOwnColor;
        if (Toggle("译文独立颜色", ref translationOwnColor))
            c.Raster = c.Raster with { TranslationOwnColor = translationOwnColor };
        if (c.Raster.TranslationOwnColor)
        {
            var translationColor = c.Raster.TranslationColor;
            if (Color("译文颜色", ref translationColor))
                c.Raster = c.Raster with { TranslationColor = translationColor };
        }
        if (ImGui.TreeNode("本地字体目录与刷新"))
        {
            ImGui.TextWrapped($"本地字体目录  {fonts.DirectoryPath}");
            if (ImGui.Button("刷新本地字体"))
            {
                fonts.Refresh();
                sampleGeneration++;
                scene.RefreshInk(fontsChanged: true);
            }
            ImGui.TextWrapped(fonts.Status);
            ImGui.TreePop();
        }
        return changed;
    }

    private bool ChooseFont(string label, ref string value, bool allowFollow = false)
    {
        bool changed = false;
        Label(label);
        ImGui.SetNextItemWidth(allowFollow ? -1 : W - 11 * E);
        if (!ImGui.BeginCombo("##" + label, value.Length == 0 ? "跟随原文" : value)) return false;
        if (allowFollow && ImGui.Selectable("跟随原文", value.Length == 0)) { value = ""; changed = true; }
        foreach (string font in fonts.Choices)
        {
            if (ImGui.Selectable(font, value == font)) { value = font; changed = true; }
            if (font == value) ImGui.SetItemDefaultFocus();
        }
        ImGui.EndCombo();
        return changed;
    }

    private bool DrawMaterial()
    {
        Caption("文字填色");
        int fill = (int)c.Raster.Fill;
        if (Tabs("fill", ref fill, FillNames)) c.Raster = c.Raster.WithFill((FillMode)fill);
        bool changed = Color("文字颜色", ref c.Color);
        if (c.Raster.Fill != FillMode.Solid)
        {
            if (c.Raster.Fill == FillMode.Gradient)
            {
                var end = c.Raster.GradientEnd;
                if (Color("渐变终点", ref end)) c.Raster = c.Raster with { GradientEnd = end };
            }
            if (c.Raster.Fill == FillMode.Gradient)
            {
                var start = ImGui.GetCursorScreenPos();
                var end = start + new Vector2(W, E * .35f);
                uint a = ImGui.GetColorU32(new Vector4(c.Color, 1)), b = ImGui.GetColorU32(new Vector4(c.Raster.GradientEnd, 1));
                ImGui.GetWindowDrawList().AddRectFilledMultiColor(start, end, a, b, b, a);
                ImGui.Dummy(end - start);
            }
            if (Slider("渐变角度 (°)", c.Raster.GradientAngle, 0, 360, out var angle))
                c.Raster = c.Raster with { GradientAngle = angle };
        }
        Caption("光效与层次");
        changed |= Color("发光颜色", ref c.Glow);
        changed |= Range("发光强度", ref c.GlowStrength, 0, 2, "%.2f");
        var outline = c.Raster.Outline;
        if (Toggle("独立描边", ref outline))
            c.Raster = c.Raster with { Outline = outline };
        if (c.Raster.Outline)
        {
            var outlineColor = c.Raster.OutlineColor;
            if (Color("描边颜色", ref outlineColor))
                c.Raster = c.Raster with { OutlineColor = outlineColor };
            var outlineWidth = c.Raster.OutlineWidth;
            if (Range("描边粗细 (px)", ref outlineWidth, 0.5f, 8, "%.2f"))
                c.Raster = c.Raster with { OutlineWidth = outlineWidth };
        }
        if (ImGui.TreeNode("投影细节"))
        {
            var shadow = c.Raster.Shadow;
            if (Toggle("柔和投影", ref shadow)) c.Raster = c.Raster with { Shadow = shadow };
            if (shadow)
            {
                var color = c.Raster.ShadowColor;
                if (Color("阴影颜色", ref color)) c.Raster = c.Raster with { ShadowColor = color };
                if (Slider("水平偏移", c.Raster.ShadowX, -20, 20, out var x)) c.Raster = c.Raster with { ShadowX = x };
                if (Slider("垂直偏移", c.Raster.ShadowY, -20, 20, out var y)) c.Raster = c.Raster with { ShadowY = y };
                if (Slider("投影强度", c.Raster.ShadowOpacity, 0, 1, out var opacity)) c.Raster = c.Raster with { ShadowOpacity = opacity };
            }
            ImGui.TreePop();
        }
        Caption("全局透明与远景");
        changed |= Range("全局不透明度", ref c.Opacity, 0.15f, 1f, "%.2f");
        changed |= Toggle("远景距离淡化", ref c.DistanceFade);
        return changed;
    }

    internal static readonly (DecorationKind Kind, string Label)[] Decorations = [
        (DecorationKind.None, "无"),
        (DecorationKind.OrbitalSingle, "星轨刻度徽（单边）"),
        (DecorationKind.OnsetSingle, "起音弦徽（单边）"),
        (DecorationKind.OrbitalDual, "星轨微纹（双边）"),
        (DecorationKind.TuningPinDual, "音叉折光（双边）"),
        (DecorationKind.ResonanceDual, "流光星芒（双边）"),
    ];
    private static readonly string[] DecorationNames = Decorations.Select(d => d.Label).ToArray();

    private void DrawDecoration()
    {
        int index = Array.FindIndex(Decorations, d => d.Kind == c.Raster.Decoration);
        if (index < 0) index = 0;
        if (Select("装饰", ref index, DecorationNames))
            c.Raster = c.Raster with { Decoration = Decorations[index].Kind };
        if (!RasterStyle.IsActiveDecoration(c.Raster.Decoration) || c.Raster.Decoration == DecorationKind.None) return;
        var decorationColor = c.Raster.DecorationColor;
        if (Color("静默底色", ref decorationColor))
            c.Raster = c.Raster with { DecorationColor = decorationColor };
        var decorationWidth = Math.Clamp(c.Raster.DecorationWidth, 0.5f, 8f);
        if (Range("装饰尺寸", ref decorationWidth, 0.5f, 8f, "%.2f"))
            c.Raster = c.Raster with { DecorationWidth = decorationWidth };
        var decorationPadding = c.Raster.DecorationPadding;
        if (Range("文字间距", ref decorationPadding, 0, 32, "%.1f"))
            c.Raster = c.Raster with { DecorationPadding = decorationPadding };
        var decorationOpacity = c.Raster.DecorationOpacity;
        if (Range("静默透明度", ref decorationOpacity, 0, 1, "%.2f"))
            c.Raster = c.Raster with { DecorationOpacity = decorationOpacity };

    }

    private bool DrawPresets()
    {
        bool changed = false;
        var active = c.FindPreset(c.PresetName);
        string label = active != null && active.Style == VisualStyle.Capture(c) ? active.Name : "自定义参数";
        Label("风格预设", 5.5f);
        ImGui.SetNextItemWidth(W - ImGui.CalcTextSize("另存为分享").X - 4 * ImGui.GetStyle().FramePadding.X - 2 * Gap);
        if (ImGui.BeginCombo("##风格预设", label))
        {
            var list = c.ActivePresets.ToArray();
            if (list.Length == 0)
            {
                ImGui.TextDisabled("暂无预设，请点击另存为创建");
            }
            else
            {
                float deleteWidth = ImGui.CalcTextSize("删除").X + ImGui.GetStyle().FramePadding.X * 2f;
                float gap = ImGui.GetStyle().ItemSpacing.X;
                for (int i = 0; i < list.Length; i++)
                {
                    var preset = list[i];
                    ImGui.PushID(i);
                    float rowWidth = Math.Max(48f, ImGui.GetContentRegionAvail().X - deleteWidth - gap);
                    if (ImGui.Selectable(preset.Name, preset.Name == label, ImGuiSelectableFlags.None, new Vector2(rowWidth, 0)))
                    {
                        changed |= c.ApplyPreset(preset.Name);
                        presetName = c.CustomPresets.Contains(preset) ? preset.Name : "";
                    }
                    ImGui.SameLine(0, gap);
                    if (ImGui.SmallButton("删除"))
                    {
                        if (c.DeletePreset(preset.Name))
                        {
                            if (Configuration.SameName(presetName, preset.Name)) presetName = "";
                            changed = true;
                        }
                    }
                    ImGui.PopID();
                }
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.Button("另存为")) ImGui.OpenPopup("另存风格");
        if (ImGui.BeginPopup("另存风格"))
        {
            ImGui.SetNextItemWidth(16 * E);
            ImGui.InputText("##预设名称", ref presetName, 128);
            string name = presetName.Trim();
            var existing = c.FindPreset(name);
            bool custom = existing != null && c.CustomPresets.Contains(existing);
            ImGui.BeginDisabled(name.Length == 0 || existing != null && !custom);
            if (ImGui.Button(custom ? "覆盖自定义预设" : "保存自定义预设") && c.SavePreset(name))
            {
                changed = true;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.EndPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("分享")) { shareStatus = ""; ImGui.OpenPopup("分享风格"); }
        if (ImGui.BeginPopup("分享风格"))
        {
            if (ImGui.Button("导出分享码到剪贴板"))
            {
                try
                {
                    ImGui.SetClipboardText(StyleShare.Export(c));
                    shareStatus = "已复制风格分享码。";
                }
                catch (FormatException) { shareStatus = "当前风格包含无效值，无法导出。"; }
            }
            ImGui.SameLine();
            if (ImGui.Button("从剪贴板导入"))
            {
                if (StyleShare.TryImport(ImGui.GetClipboardTextU8(), c, out shareStatus))
                {
                    presetName = "";
                    changed = true;
                }
            }
            if (shareStatus.Length > 0) ImGui.TextWrapped(shareStatus);
            ImGui.EndPopup();
        }
        return changed;
    }

    private CacheResult ClearCache(Track? track = null, double duration = 0)
    {
        try
        {
            if (track != null)
                return new($"已清除本曲的 {library.ClearTrackCache(track, duration)} 个缓存文件", track.SongKey);
            int count = library.ClearCache();
            return new(count == 0 ? "歌词缓存已为空" : $"已清理 {count} 个缓存文件");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new($"歌词缓存清理未完成，{e.Message}");
        }
    }

    private void ClearSample()
    {
        previewCache?.Clear();
        previewInk = null;
    }

    public void Dispose()
    {
        previewCache?.Dispose();
        StopVersionSearch();
        Task.WhenAll(retiredSearches).GetAwaiter().GetResult();
        cacheClear?.GetAwaiter().GetResult();
    }

    private void DrawPoseControls()
    {
        var selected = scene.Selected;
        if (selected == null) return;
        if (ImGui.BeginCombo("调整字幕", selected.Caption))
        {
            for (int i = 0; i < scene.Planes.Count; ++i)
            {
                var p = scene.Planes[i];
                if (p.Recipe != null) continue;
                ImGui.PushID(i);
                if (ImGui.Selectable(p.Caption, ReferenceEquals(selected, p))) scene.Selected = selected = p;
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
        var a = selected.Adjustment;
        ImGui.SliderFloat("前后推拉 (m)", ref a.Forward, -10, 10, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("左右平移 (m)", ref a.Side, -8, 8, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("上下高度 (m)", ref a.Height, -5, 5, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("Yaw (°)", ref a.Yaw, -180, 180, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("Pitch (°)", ref a.Pitch, -45, 45, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SliderFloat("缩放 (x)", ref a.Scale, 0.4f, 2.5f, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        float opacity = a.Opacity;
        if (ImGui.SliderFloat("单句不透明度", ref opacity, 0.10f, 1f, "%.2f", ImGuiSliderFlags.AlwaysClamp))
            a.Opacity = opacity;
        if (ImGui.Button("重置本句微调")) selected.Adjustment = new();
    }

    private static string Time(double s) => $"{(int)(s / 60):00}:{(int)(s % 60):00}";
}
