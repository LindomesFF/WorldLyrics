using System.Collections.Concurrent;
using Dalamud.Bindings.ImGui;
using static WorldLyrics.Studio;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;

namespace WorldLyrics;

internal sealed partial class SettingsUi
{
    private readonly List<Task> retiredSearches = [];
    private VersionSearch? versions;

    private sealed class VersionSearch
    {
        public readonly Track Track;
        public readonly Sources Sources;
        public readonly CancellationTokenSource Stop = new();
        public readonly ConcurrentQueue<LyricVersion> Incoming = new();
        public readonly List<LyricVersion> Results = [];
        public readonly Task<int> Work;

        public VersionSearch(LyricLibrary library, Track track, double duration, Sources sources)
        {
            Track = track;
            Sources = sources;
            var token = Stop.Token;
            Work = Task.Run(() => library.FindVersions(track, duration, sources, Incoming.Enqueue, token), token);
        }
    }

    private void StopVersionSearch()
    {
        if (versions is not { } old) return;
        versions = null;
        old.Stop.Cancel();
        retiredSearches.RemoveAll(t => t.IsCompleted);
        retiredSearches.Add(old.Work.ContinueWith(t =>
        {
            _ = t.Exception;
            old.Stop.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
    }

    internal void CheckVersionSearch(Track? track, Action? reload = null)
    {
        if (!Open && previewInk != null) ClearSample();
        if (cacheClear is { IsCompleted: true } task)
        {
            cacheClear = null;
            cacheStatusUntil = Environment.TickCount64 + 3500;
            if (task.IsCompletedSuccessfully)
            {
                cacheStatus = task.Result.Message;
                if (task.Result.ReloadSong is { } key && track?.SongKey == key) reload?.Invoke();
            }
            else { _ = task.Exception; cacheStatus = "缓存清理失败"; }
        }
        if (versions is { } search && (!Open || track != search.Track || search.Sources != Sources.From(c)))
            StopVersionSearch();
    }

    private long cacheStatusUntil;
    private string cacheStatus = "";

    private bool DrawSong(Playback playback, Sheet? sheet, Action<LyricVersion?> choose, string source)
    {
        bool changed = false;
        if (playback.Track is { } track)
        {
            Caption("当前歌曲");
            var p = c.PreferenceFor(track);
            Label("当前歌词");
            float buttons = ImGui.CalcTextSize("切换版本重新获取").X + 4 * ImGui.GetStyle().FramePadding.X + Gap;
            float right = ImGui.GetCursorPosX() + W - buttons;
            float width = W - buttons - Gap;
            ImGui.TextUnformatted(Fit(source, width));
            Hint(source);
            ImGui.SameLine(right);
            if (ImGui.Button("切换版本"))
            {
                StopVersionSearch();
                versions = new(library, track, playback.Duration, Sources.From(c));
                ImGui.OpenPopup("选版");
            }
            ImGui.SameLine();
            ImGui.BeginDisabled(cacheClear != null);
            if (ImGui.Button("重新获取"))
            {
                cacheClear = Task.Run(() => ClearCache(track, playback.Duration));
            }
            ImGui.EndDisabled();
            Hint("清除本曲缓存后重新获取，保留选版和偏移");
            if (ImGui.BeginPopup("选版"))
            {
                if (versions is { } search && search.Track == track)
                {
                    bool close = false;
                    if (p.Provider.Length > 0 && ImGui.Button("恢复自动匹配"))
                    {
                        p = p with { Provider = "", Id = "" };
                        c.Remember(track, p);
                        choose(null);
                        changed = close = true;
                    }
                    while (search.Incoming.TryDequeue(out var result)) search.Results.Add(result);
                    if (!search.Work.IsCompleted) ImGui.TextDisabled("正在搜索已启用的来源，找到的版本可直接选用…");
                    else if (search.Work.IsFaulted) ImGui.TextWrapped("未能完成搜索，请稍后重试。");
                    else if (search.Results.Count == 0) ImGui.TextWrapped("没有找到可用版本，请检查歌词来源或本地 LRC。");
                    else if (search.Work.IsCompletedSuccessfully && search.Work.Result > 0) ImGui.TextDisabled("部分来源暂不可用。");

                    if (search.Results.Count > 0)
                    {
                        if (ImGui.BeginChild("##WorldLyricsVersions", new Vector2(28 * E, 13 * E)))
                        {
                            for (int i = 0; i < search.Results.Count; i++)
                            {
                                var v = search.Results[i];
                                bool selected = v.Provider == p.Provider && v.Id == p.Id;
                                ImGui.PushID(i);
                                if (ImGui.SmallButton(selected ? "重用" : "选用"))
                                {
                                    p = p with { Provider = v.Provider, Id = v.Id };
                                    c.Remember(track, p);
                                    choose(v);
                                    close = true;
                                    changed = true;
                                }
                                ImGui.SameLine();
                                string kind = v.Sheet.Instrumental ? "纯音乐" : v.Sheet.HasTranslation ? "双语" : "原文";
                                ImGui.TextUnformatted($"{v.Provider}  ·  {kind}  ·  {v.Sheet.Lines.Length} 行  {v.Id}");
                                ImGui.TextWrapped(v.Preview);
                                ImGui.Separator();
                                ImGui.PopID();
                            }
                        }
                        ImGui.EndChild();
                    }

                    if (close) ImGui.CloseCurrentPopup();
                }
                else ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
            else StopVersionSearch();

            int offset = p.OffsetMs;
            Label("本曲校准");
            bool adjusted = false;
            if (ImGui.Button("推迟 100")) { offset -= 100; adjusted = true; }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(7 * E);
            adjusted |= ImGui.DragInt("##offset", ref offset, 1, -5000, 5000, "%d ms", ImGuiSliderFlags.AlwaysClamp);
            ImGui.SameLine();
            if (ImGui.Button("提前 100")) { offset += 100; adjusted = true; }
            ImGui.SameLine();
            if (ImGui.Button("归零")) { offset = 0; adjusted = true; }
            if (adjusted) { c.Remember(track, p with { OffsetMs = Math.Clamp(offset, -5000, 5000) }); changed = true; }
            int total = c.OffsetFor(track);
            int line = sheet?.At(playback.Position + total / 1000d) ?? -1;
            if (line >= 0)
            {
                var lyric = sheet!.Lines[line];
                ImGui.TextUnformatted(Fit(lyric.Original.Replace('\n', ' '), W));
                if (c.Translation && lyric.Translation.Length > 0) ImGui.TextDisabled(Fit(lyric.Translation.Replace('\n', ' '), W));
            }
            if (c.OffsetMs != 0) ImGui.TextDisabled($"合计 {total:+0;-0;0} ms");
        }
        else
        {
            if (ImGui.TreeNode("没有识别到歌曲？"))
            {
                ImGui.TextWrapped("请确认播放器支持系统媒体控制。网易云 PC 客户端无法识别时，可尝试网页版或启用 SMTC 插件。");
                ImGui.TreePop();
            }
        }

        Caption("歌词偏好");
        Label("歌词来源");
        int active = (c.UseLrclib ? 1 : 0) + (c.UseNetEase ? 1 : 0) + (c.UseQqMusic ? 1 : 0);
        if (ImGui.Button(active > 0 ? $"自动匹配    ·    {active} 个在线来源     ·    管理" : "仅本地 LRC     ·    管理", new Vector2(W - 1, H)))
            ImGui.OpenPopup("管理来源");
        if (ImGui.BeginPopup("管理来源"))
        {
            ImGui.TextUnformatted("本地 LRC 优先");
            ImGui.SetNextItemWidth(23 * E);
            changed |= ImGui.InputTextWithHint("##lrc", "默认目录", ref c.LrcDirectory, 512);
            EditingLrcDirectory = ImGui.IsItemActive();
            Hint(c.LrcDirectory == "" ? library.DefaultDirectory : c.LrcDirectory);
            if (c.LrcDirectory != "" && ImGui.Button("恢复默认目录")) { c.LrcDirectory = ""; changed = true; }
            ImGui.Separator();
            changed |= ImGui.Checkbox("LRCLIB", ref c.UseLrclib);
            changed |= ImGui.Checkbox("网易云音乐", ref c.UseNetEase);
            changed |= ImGui.Checkbox("QQ 音乐", ref c.UseQqMusic);
            ImGui.TextDisabled("勾选的平台会收到歌曲信息。全部取消后仅查本地。");
            ImGui.EndPopup();
        }
        if (Toggle("双语歌词", ref c.Translation, "自动匹配时尝试补全译文，本地 LRC 和指定版本保留原样"))
        {
            if (c.Translation) c.PreferBilingual = true;
            changed = true;
        }
        if (ImGui.TreeNode("全局同步与缓存"))
        {
            changed |= Count("全局偏移", ref c.OffsetMs, -5000, 5000, " ms");
            ImGui.BeginDisabled(cacheClear != null);
            if (ImGui.Button("清空歌词缓存")) ImGui.OpenPopup("确认清空");
            ImGui.EndDisabled();
            if (ImGui.BeginPopup("确认清空"))
            {
                ImGui.TextUnformatted("保留本地 LRC、指定版本和偏移。");
                if (ImGui.Button("确认清空")) { cacheClear = Task.Run(() => ClearCache()); ImGui.CloseCurrentPopup(); }
                ImGui.SameLine();
                if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
            ImGui.TreePop();
        }
        if (cacheClear != null) ImGui.TextUnformatted("正在清理缓存…");
        else if (Environment.TickCount64 < cacheStatusUntil) ImGui.TextWrapped(cacheStatus);
        return DrawInstrumental(playback.Track) || changed;
    }

    private bool DrawInstrumental(Track? track)
    {
        Caption("无同步歌词时");
        int mode = c.Atmosphere ? (int)c.InstrumentalDisplay + 1 : 0;
        bool changed = Tabs("instrumental", ref mode, ["关闭", "仅曲名", "仅图案", "曲名与图案"]);
        if (changed)
        {
            c.Atmosphere = mode != 0;
            if (mode > 0) c.InstrumentalDisplay = (InstrumentalMode)(mode - 1);
        }
        if (c.ShowsTitles)
        {
            Label("标题格式");
            var sample = Plugin.FormatTitle(c.TitleFormat, track ?? new Track("", "曲名", "艺术家", "专辑")).TrimStart('♪', ' ');
            if (ImGui.Button(Fit(sample, W - 2 * E) + "###format", new Vector2(W - 1, H))) ImGui.OpenPopup("编辑标题");
            if (ImGui.BeginPopup("编辑标题"))
            {
                ImGui.SetNextItemWidth(23 * E);
                changed |= ImGui.InputText("##title", ref c.TitleFormat, 256);
                foreach (var (name, token) in new[] { ("曲名", "{title}"), ("艺术家", "{artist}"), ("专辑", "{album}") })
                {
                    if (ImGui.Button(name)) { c.TitleFormat += token; changed = true; }
                    ImGui.SameLine();
                }
                if (ImGui.Button("重置")) { c.TitleFormat = "♪ {title} — {artist}"; changed = true; }
                ImGui.EndPopup();
            }
            if (ImGui.TreeNode("标题重现"))
            {
                changed |= Toggle("重复显示", ref c.Repeat);
                if (c.Repeat)
                {
                    changed |= Range("时间间隔", ref c.RepeatSeconds, 5, 180, "%.1f s");
                    changed |= Range("移动距离", ref c.RepeatMeters, 0, 500, "%.1f m");
                    Hint("时间或距离任一达到即重现。距离设为 0 时只按时间触发");
                }
                ImGui.TreePop();
            }
        }
        if (c.ShowsPatterns)
        {
            int source = (int)c.PatternSource;
            if (Select("图案来源", ref source, ["跟随歌词粒子", "随机几何图案", "指定图案", "本地 PNG"]))
            {
                c.PatternSource = (PatternSource)source;
                changed = true;
            }
            if (c.PatternSource == PatternSource.BuiltIn)
            {
                bool enabled = true;
                changed |= ShapeGrid(ref c.PatternShape, ref enabled, false);
            }
            if (c.PatternSource == PatternSource.LocalPng) changed |= ChooseTexture(ref c.PatternTexture);
            changed |= Range("生成间隔", ref c.PatternInterval, 1.5f, 30, "%.1f s");
            changed |= Range("图案尺寸", ref c.PatternScale, .6f, 3, "%.2f x");
        }
        return changed;
    }
}
