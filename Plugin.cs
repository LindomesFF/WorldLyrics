using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Textures;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

namespace WorldLyrics;

public sealed class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IObjectTable objects;
    private readonly ParticleCatalog particles;
    private readonly ICondition condition;
    private readonly IClientState client;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly Configuration config;
    private readonly SettingsUi ui;
    private readonly MediaMonitor media;
    private readonly LyricLibrary library;
    private readonly TextureCache textures;
    private readonly FontCatalog fonts;
    private readonly WorldScene scene;
    private readonly bool ownsLongCommand, ownsAlias;
    private CancellationTokenSource? lookupStop;
    private Task<Sheet>? lookup;
    private readonly List<Task> retiring = [];
    private Sheet? sheet;
    private Track? active;
    private Sources sources;
    private int line = -2;
    private long revision = -1;
    private double? lastTitle, lastPattern;
    private Vector3? lastPlayer;
    private float traveled;
    private bool preview, reload, visible;
    private bool manualFreeze, autoFreeze;
    private bool? poseFreezeOverride;
    private uint territory;
    private readonly LookupRecovery recovery = new();
    private bool resetAfterFreeze;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IObjectTable objects,
                  ITextureProvider provider, ICondition condition, IClientState client, IPluginLog log, IChatGui chat)
    {
        this.pi = pi;
        this.commands = commands;
        this.objects = objects;
        this.condition = condition;
        this.client = client;
        this.log = log;
        this.chat = chat;
        bool configCorrupt = false;
        try
        {
            config = pi.GetPluginConfig() as Configuration ?? new();
        }
        catch (Exception ex)
        {
            configCorrupt = true;
            log.Warning(ex, "Failed to load plugin configuration; starting with defaults without overwriting the existing file.");
            config = new();
        }
        if (!configCorrupt && config.Migrate()) TrySaveConfig();
        string configDirectory = pi.GetPluginConfigDirectory();
        library = new(configDirectory);
        fonts = new(configDirectory);
        textures = new(provider, log, fonts);
        particles = new(configDirectory, (w, h, rgba) =>
            provider.CreateFromRaw(RawImageSpecification.Rgba32(w,h), rgba, "WorldLyrics particle"));
        particles.Refresh();
        scene = new(textures, config, particles);
        ui = new(config, library, scene, fonts, particles);
        pi.UiBuilder.DisableGposeUiHide = true;
        UpdatePoseUi();
        sources = ReadSources();
        media = new(log);
        var command = new CommandInfo(OnCommand)
        {
            HelpMessage = "切换设置窗口 / Toggle settings. /wl 或 /wlyrics + toggle（启停）、freeze（冻结/解冻）、clear（清空）、preview（预览）、preset <预设名>（切换风格）",
        };
        ownsLongCommand = commands.AddHandler("/wlyrics", command);
        ownsAlias = commands.AddHandler("/wl", new CommandInfo(OnCommand) { ShowInHelp = false });
        pi.UiBuilder.OpenConfigUi += Open;
        pi.UiBuilder.OpenMainUi += Open;
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.HideUi += UpdatePoseUi;
        condition.ConditionChange += OnConditionChange;
        client.TerritoryChanged += OnTerritoryChanged;
    }

    private bool TrySaveConfig()
    {
        try
        {
            pi.SavePluginConfig(config);
            return true;
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Failed to save plugin configuration.");
            return false;
        }
    }

    internal static string FormatTitle(string? format, Track track, int maxLength = 512)
    {
        string template = format ?? "";
        var sb = new System.Text.StringBuilder(Math.Min(template.Length + 64, maxLength));
        int i = 0;
        while (i < template.Length && sb.Length < maxLength)
        {
            if (template[i] == '{')
            {
                if (template.AsSpan(i).StartsWith("{title}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Title, maxLength);
                    i += "{title}".Length;
                    continue;
                }
                if (template.AsSpan(i).StartsWith("{artist}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Artist, maxLength);
                    i += "{artist}".Length;
                    continue;
                }
                if (template.AsSpan(i).StartsWith("{album}", StringComparison.Ordinal))
                {
                    AppendCapped(sb, track.Album, maxLength);
                    i += "{album}".Length;
                    continue;
                }
            }
            sb.Append(template[i++]);
        }
        string title = sb.ToString();
        if (string.IsNullOrWhiteSpace(title))
        {
            sb.Clear();
            AppendCapped(sb, "♪ " + track.Title, maxLength);
            title = sb.ToString();
        }
        return title;

        static void AppendCapped(System.Text.StringBuilder builder, string value, int limit)
        {
            int remaining = limit - builder.Length;
            if (remaining <= 0 || value.Length == 0) return;
            if (value.Length <= remaining) { builder.Append(value); return; }
            int cut = remaining;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
            builder.Append(value, 0, cut);
        }
    }

    private void Open() => ui.Open = true;

    private void OnCommand(string command, string arguments)
    {
        string args = arguments.Trim();
        int space = args.AsSpan().IndexOfAny(' ', '\t');
        string verb = (space < 0 ? args : args[..space]).ToLowerInvariant();
        string name = space < 0 ? "" : args[(space + 1)..].Trim();
        switch (verb)
        {
            case "": ui.Open = !ui.Open; break;
            case "toggle":
                config.Enabled = !config.Enabled;
                TrySaveConfig();
                UpdatePoseUi();
                chat.Print(config.Enabled ? "WorldLyrics 已启用" : "WorldLyrics 已停用");
                break;
            case "freeze":
                if (!config.Enabled || !client.IsLoggedIn) break;
                bool frozen = UpdateFreeze(toggle: true);
                UpdatePoseUi();
                chat.Print(frozen ? "WorldLyrics 字幕已冻结" : "WorldLyrics 字幕已解冻");
                break;
            case "clear": scene.Clear(); preview = false; break;
            case "preview": preview = true; break;
            case "preset" when config.ApplyPreset(name):
                scene.RefreshInk();
                TrySaveConfig();
                break;
            case "preset": chat.Print($"WorldLyrics 找不到预设「{name}」。请使用「文字与星光」中的完整预设名。"); break;
            default: chat.Print($"用法：{command} [toggle | freeze | clear | preview | preset <预设名>]"); break;
        }
    }

    private bool UpdateFreeze(bool toggle = false)
    {
        if (!config.Enabled || !client.IsLoggedIn)
        {
            manualFreeze = autoFreeze = false;
            poseFreezeOverride = null;
            return false;
        }
        bool automatic = client.IsGPosing && config.EnableGPose && config.GPoseFreeze;
        if (autoFreeze != automatic) poseFreezeOverride = null;
        autoFreeze = automatic;
        if (!automatic)
        {
            if (toggle) manualFreeze = !manualFreeze;
            return manualFreeze;
        }
        if (toggle) poseFreezeOverride = !(poseFreezeOverride ?? true);
        return poseFreezeOverride ?? true;
    }
    private Sources ReadSources() => new(config.LrcDirectory, config.UseLrclib, config.UseNetEase);
    private void CancelLookup()
    {
        if (lookupStop == null) return;
        var cts = lookupStop;
        cts.Cancel();
        if (lookup != null)
            retiring.Add(lookup.ContinueWith(t => { _ = t.Exception; cts.Dispose(); }, TaskScheduler.Default));
        else cts.Dispose();
        lookupStop = null;
        lookup = null;
        retiring.RemoveAll(t => t.IsCompleted);
    }

    private bool BetweenAreas => condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
    private bool InDuty => condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
    private bool InCutscene => condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78] ||
                               condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.OccupiedInQuestEvent];
    private void OnTerritoryChanged(uint id) => scene.UpdateStageContext(id, null);

    private void UpdatePoseUi()
    {
        pi.UiBuilder.DisableCutsceneUiHide = config.Enabled && (!config.HideInCutscene || client.IsGPosing && config.EnableGPose);
        pi.UiBuilder.DisableUserUiHide = config.Enabled && (client.IsGPosing ? config.EnableGPose : manualFreeze);
    }

    // Draw can be suspended while the HUD is hidden.
    private void OnConditionChange(ConditionFlag flag, bool value) => UpdatePoseUi();

    private void ResetScene()
    {
        scene.Clear();
        ResetPlaybackCursor();
    }

    private void ResetPlaybackCursor()
    {
        scene.EndLyric();
        line = -2;
        lastTitle = lastPattern = null;
        lastPlayer = null;
        traveled = 0;
    }

    private void Draw()
    {
        var state = media.Current;
        bool gpose = client.IsGPosing;
        var player = objects.LocalPlayer;
        var position = player?.Position;
        bool validPosition = position is { } p && float.IsFinite(p.LengthSquared());
        bool available = client.IsLoggedIn && !BetweenAreas && validPosition && float.IsFinite(player!.Rotation);
        scene.UpdateStageContext(client.IsLoggedIn ? client.TerritoryType : 0, available || !validPosition ? position : null);
        bool resetStyle = false;
        if (lookup is { IsCompleted: true }) FinishLookup();
        if (ui.Open)
        {
            var source = state.Track != active ? "等待读取" : lookup != null ? "检索歌词中" : sheet?.Source ?? "等待曲目";
            bool translation = config.Translation, atmosphere = config.Atmosphere;
            var display = config.InstrumentalDisplay;
            if (ui.Draw(state, source, state.Track == active ? sheet : null, UpdateFreeze(), () => preview = true, () => reload = true, () => UpdateFreeze(toggle: true)))
            {
                config.Migrate();
                TrySaveConfig();
                scene.RefreshInk();
                var updated = ReadSources();
                reload |= sources != updated;
                sources = updated;
                resetStyle = translation != config.Translation || atmosphere != config.Atmosphere || display != config.InstrumentalDisplay;
            }
        }
        var current = config.Enabled ? state.Track : null;
        bool freeze = UpdateFreeze();
        UpdatePoseUi();
        bool resumed = scene.Frozen && !freeze;
        scene.BeginFrame(freeze);
        if (!freeze && resetStyle && !resumed) ResetScene();
        UpdateTrack(state, current, resumed, freeze);
        bool allowed = config.Enabled && available && config.AllowsScene(gpose, InDuty, InCutscene, condition[ConditionFlag.InCombat]);
        string? portrait = ui.TakePortrait();
        var sceneAction = ui.RequestedSceneAction;
        ui.RequestedSceneAction = SettingsUi.SceneAction.None;
        if (!allowed || !CameraFrame.TryRead(out var camera))
        {
            if (portrait != null || sceneAction != SettingsUi.SceneAction.None) ui.PoseStatus = "当前场景或镜头不可用。";
            if (!freeze && !allowed && visible) ResetScene();
            if (!freeze && !allowed) visible = false;
            preview = false;
            return;
        }
        var pos = player!.Position;
        float yaw = player.Rotation;
        if (territory != client.TerritoryType)
        {
            ResetScene();
            territory = client.TerritoryType;
        }
        else if (!freeze && !resumed && lastPlayer.HasValue && Vector3.DistanceSquared(pos, lastPlayer.Value) > 10000)
            ResetScene();
        visible = true;
        scene.TrackMovement(pos, camera);

        if (portrait != null || sceneAction != SettingsUi.SceneAction.None)
        {
            var anchor = PoseAnchor.Resolve(config.Anchor, camera, new(pos, yaw), config.Distance, config.Elevation);
            if (portrait != null)
            {
                scene.SpawnPortrait(portrait, camera, anchor);
                ui.PoseStatus = "已生成摆拍字幕。";
            }
            if (sceneAction == SettingsUi.SceneAction.GenerateSelected)
            {
                scene.SpawnSelected(ui.SelectedLyrics(), camera, anchor);
                ui.PoseStatus = "已生成选中句。";
            }
            if (sceneAction == SettingsUi.SceneAction.Rearrange)
                ui.PoseStatus = $"已重排 {scene.Rearrange(camera, anchor)} 条字幕。";
            if (sceneAction is SettingsUi.SceneAction.Export or SettingsUi.SceneAction.LegacyExport)
            {
                try
                {
                    bool full = sceneAction == SettingsUi.SceneAction.LegacyExport;
                    ImGui.SetClipboardText(full ? SceneShare.Encode(scene.CaptureScene(anchor)) : PortraitShare.Export(scene.CapturePortrait(anchor)));
                    ui.PoseStatus = (full ? "已复制冻结场景码。" : "已复制摆拍快照。");
                }
                catch (FormatException) { ui.PoseStatus = "无法导出，请检查字幕数量、文本长度与快照大小。"; }
            }
            else if (sceneAction is SettingsUi.SceneAction.Import or SettingsUi.SceneAction.LegacyImport)
            {
                var code = ImGui.GetClipboardTextU8();
                bool full = sceneAction == SettingsUi.SceneAction.LegacyImport;
                if (full ? scene.ImportScene(code, anchor) :
                    scene.ImportPortrait(code, camera, new(pos, yaw)))
                {
                    if (!freeze)
                    {
                        UpdateFreeze(toggle: true);
                        freeze = true;
                        UpdatePoseUi();
                    }
                    bool saved = !full || TrySaveConfig();
                    ui.PoseStatus = saved
                        ? $"已还原并冻结 {scene.Planes.Count} 条字幕。"
                        : $"已还原并冻结 {scene.Planes.Count} 条字幕（配置已应用于本次会话，但保存失败）。";
                }
                else ui.PoseStatus = "场景码无效或超出限制，当前场景已保留。";
            }
        }

        if (preview)
        {
            scene.Spawn("星光落在前路  ·  星の道  ·  Starlight", pos, yaw, camera, false, config.Hold);
            preview = false;
        }
        if (freeze)
        {
            scene.Draw(camera, pos);
            return;
        }
        if (!resumed && lastPlayer is { } last && state.Playing) traveled += Vector3.Distance(pos, last);
        lastPlayer = pos;
        if (resumed && revision != state.Revision)
        {
            revision = state.Revision;
            ResetPlaybackCursor();
        }
        if ((state.Playing || line >= 0) && current != null && sheet != null)
        {
            if (revision != state.Revision)
            {
                if (revision >= 0) scene.Clear();
                revision = state.Revision;
                line = -2;
                lastTitle = lastPattern = null;
            }
            if (sheet.Lines.Length != 0)
            {
                double trackPos = state.Position + config.OffsetMs / 1000d;
                int index = sheet.At(trackPos);
                if (index != line) scene.EndLyric();
                if (index != line && index >= 0 && sheet.Lines[index] is { Original.Length: > 0 } lyric)
                {
                    string? translation = config.Translation && lyric.Translation.Length > 0 ? lyric.Translation : null;
                    double duration = index + 1 < sheet.Lines.Length
                        ? (sheet.Lines[index + 1].Ms - lyric.Ms) / 1000d : config.Hold;
                    scene.Spawn(lyric.Original, pos, yaw, camera, false, duration, synced: true, translation: translation);
                }
                line = index;
                if (index >= 0) scene.UpdateLyric(trackPos - sheet.Lines[index].Ms / 1000d, resumed);
            }
            else if (state.Playing && config.Atmosphere)
            {
                var due = InstrumentalCue.Due(config, scene.Time, lastTitle, lastPattern, traveled);
                if (due.Title)
                {
                    scene.Spawn(FormatTitle(config.TitleFormat, current), pos, yaw, camera, true);
                    lastTitle = scene.Time;
                    traveled = 0;
                }
                if (due.Pattern)
                {
                    scene.SpawnPattern(pos, yaw, camera);
                    lastPattern = scene.Time;
                }
                else if (due.Title && config.ShowsPatterns && lastPattern == null)
                    lastPattern = scene.Time; // Give the opening title a full interval at the shared spawn position.
            }
        }
        scene.Draw(camera, pos);
    }

    private void UpdateTrack(Playback state, Track? current, bool resumed, bool frozen)
    {
        if (active != current || reload)
        {
            CancelLookup();
            recovery.Reset();
            reload = false;
            active = current;
            revision = state.Revision;
            sheet = null;
            if (frozen) resetAfterFreeze = true;
            else if (resumed) ResetPlaybackCursor();
            else
            {
                ResetScene();
                textures.Clear();
            }
            if (current != null) StartLookup(current, state.Duration);
        }
        else if (current != null && recovery.ShouldRestart(sheet, state.Duration, lookup != null, Environment.TickCount64))
        {
            CancelLookup();
            StartLookup(current, state.Duration);
        }
        if (!frozen && resetAfterFreeze)
        {
            ResetPlaybackCursor();
            resetAfterFreeze = false;
        }
    }

    private void FinishLookup()
    {
        try { sheet = lookup!.GetAwaiter().GetResult(); }
        catch (Exception e) { log.Debug(e, "Lyric lookup failed."); sheet = new("歌词源暂不可用", []); }
        recovery.Finished(sheet, Environment.TickCount64);
        lookup = null;
        lookupStop!.Dispose();
        lookupStop = null;
    }

    private void StartLookup(Track current, double duration)
    {
        recovery.Started(duration);
        lookupStop = new();
        var token = lookupStop.Token;
        var selected = sources;
        lookup = Task.Run(() => library.Find(current, duration, selected, token), token);
    }

    public void Dispose()
    {
        client.TerritoryChanged -= OnTerritoryChanged;
        condition.ConditionChange -= OnConditionChange;
        pi.UiBuilder.HideUi -= UpdatePoseUi;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= Open;
        if (ownsLongCommand) commands.RemoveHandler("/wlyrics");
        if (ownsAlias) commands.RemoveHandler("/wl");
        CancelLookup();
        Task.WhenAll(retiring).GetAwaiter().GetResult();
        ui.Dispose();
        library.Dispose();
        media.Dispose();
        scene.Clear();
        particles.Dispose();
        textures.Dispose();
        fonts.Dispose();
    }
}

internal sealed class LookupRecovery
{
    private double lookupDuration;
    private int durationRestarts, retries;
    private long retryAt = long.MaxValue;

    internal void Reset()
    {
        durationRestarts = retries = 0;
        retryAt = long.MaxValue;
    }

    internal void Started(double duration)
    {
        lookupDuration = duration;
        retryAt = long.MaxValue;
    }

    internal void Finished(Sheet result, long now)
    {
        retryAt = result is { Lines.Length: 0, Instrumental: false } && retries < 2
            ? now + (retries == 0 ? 3000 : 7000) : long.MaxValue;
    }

    internal bool ShouldRestart(Sheet? result, double duration, bool running, long now)
    {
        if (result is { Instrumental: true } or { Lines.Length: > 0 }) return false;
        if (duration > 0 && Math.Abs(duration - lookupDuration) > 2 && durationRestarts < 2)
        {
            durationRestarts++;
            return true;
        }
        if (running || retries >= 2 || now < retryAt) return false;
        retries++;
        return true;
    }
}
