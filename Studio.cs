using Dalamud.Bindings.ImGui;

namespace WorldLyrics;

// All dimensions follow the current Dalamud font size. Keep theme changes local to settings.
internal static class Studio
{
    internal static float E => ImGui.GetFontSize();
    internal static float W => ImGui.GetContentRegionAvail().X;
    internal static float H => ImGui.GetFrameHeight();
    internal static float Gap => ImGui.GetStyle().ItemSpacing.X;
    internal static uint Hex(int rgb, float alpha = 1) =>
        ImGui.GetColorU32(new Vector4((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha));
    internal const int Coral = 0xff887e, Muted = 0xb8bac4, Line = 0x41444d, Fill = 0x292b33;
    private static readonly (ImGuiCol Key, int Rgb)[] Palette =
    [
        (ImGuiCol.WindowBg,0x17181e), (ImGuiCol.PopupBg,0x212229), (ImGuiCol.Text,0xf3f1f3),
        (ImGuiCol.TextDisabled,Muted), (ImGuiCol.TitleBg,0x422227), (ImGuiCol.TitleBgActive,0x582227),
        (ImGuiCol.FrameBg,Fill), (ImGuiCol.FrameBgHovered,0x3b3d46), (ImGuiCol.FrameBgActive,0x504048),
        (ImGuiCol.Button,0x30323a), (ImGuiCol.ButtonHovered,0x47424a), (ImGuiCol.ButtonActive,0x764447),
        (ImGuiCol.CheckMark,Coral), (ImGuiCol.Header,0x663a40), (ImGuiCol.HeaderHovered,0x554047),
        (ImGuiCol.HeaderActive,0x7b494c), (ImGuiCol.Separator,Line), (ImGuiCol.Border,Line),
        (ImGuiCol.ScrollbarBg,0x17181e), (ImGuiCol.ScrollbarGrab,0x474854), (ImGuiCol.ResizeGrip,0x643c42),
    ];
    internal readonly struct Theme : IDisposable
    {
        public Theme()
        {
            foreach (var (key, rgb) in Palette)
                ImGui.PushStyleColor(key, new Vector4((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(E, E * .8f));
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(.6f, .38f) * E);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(.55f, .48f) * E);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, E * .32f);
            ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, E * .4f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, E * .48f);
            ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, E * .65f);
        }
        public void Dispose() { ImGui.PopStyleVar(7); ImGui.PopStyleColor(Palette.Length); }
    }

    internal static void Hint(string tip)
    {
        if (tip.Length == 0 || !ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(25 * E);
        ImGui.TextUnformatted(tip);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    internal static void Caption(string name)
    {
        ImGui.Spacing();
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        float w = W, y = p.Y + E * .7f;
        dl.AddRectFilled(p + new Vector2(0, E * .13f), p + new Vector2(E * .21f, 1.27f * E), Hex(Coral), E * .1f);
        dl.AddText(p + new Vector2(E * .7f, E * .18f), Hex(0xffeee9), name);
        dl.AddLine(new(p.X + ImGui.CalcTextSize(name).X + 1.5f * E, y), new(p.X + w, y), Hex(Line));
        ImGui.Dummy(new(w, E * 1.42f));
    }

    internal static void Label(string text, float width = 8f)
    {
        float x = ImGui.GetCursorPosX();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        ImGui.SameLine(x + E * width);
    }

    internal static string Fit(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width) return text;
        int a = 0, b = text.Length;
        width -= ImGui.CalcTextSize("…").X;
        while (a + 1 < b)
        {
            int i = (a + b) / 2;
            if (ImGui.CalcTextSize(text[..i]).X > width) b = i;
            else a = i;
        }
        if (a > 0 && char.IsHighSurrogate(text[a - 1])) a--;
        return text[..a] + "…";
    }

    internal static bool Toggle(string name, ref bool value, string tip = "", float width = 0)
    {
        var p = ImGui.GetCursorScreenPos();
        float h = H, r = E * .63f, w = width > 0 ? width : W;
        bool pressed = ImGui.InvisibleButton("##switch" + name, new Vector2(w, h));
        if (pressed) value = !value;
        var dl = ImGui.GetWindowDrawList();
        dl.AddText(p + new Vector2(0, (h - E) * .5f), Hex(0xf5f4f4), name);
        Vector2 center = p + new Vector2(w - 2 * r, h * .5f);
        var half = new Vector2(2 * r, r);
        bool hot = ImGui.IsItemHovered();
        dl.AddRectFilled(center - half, center + half, Hex(value ? (hot ? 0xffa49a : Coral) : (hot ? 0x636675 : Line)), r);
        dl.AddCircleFilled(center + new Vector2(value ? r : -r, 0), r * .77f, Hex(0xfffaf8), 20);
        Hint(tip);
        return pressed;
    }

    internal static bool Tabs(string id, ref int index, string[] labels, bool nav = false, float width = 0, bool icons = false)
    {
        ImGui.PushID(id);
        bool changed = false;
        float h = nav ? 2.45f * E : 2.02f * E, g = nav ? 0 : 2;
        float w = ((width > 0 ? width : W) - g * (labels.Length - 1)) / labels.Length;
        var dl = ImGui.GetWindowDrawList();
        for (int i = 0; i < labels.Length; i++)
        {
            if (i > 0) ImGui.SameLine(0, g);
            var p = ImGui.GetCursorScreenPos();
            if (ImGui.InvisibleButton(labels[i], new Vector2(w, h))) { changed = i != index; index = i; }
            bool active = index == i;
            if (!nav || ImGui.IsItemHovered())
                dl.AddRectFilled(p, p + new Vector2(w, h), Hex(ImGui.IsItemHovered() ? 0x43353c : active ? 0x523439 : Fill), E * .22f);
            if (nav)
                dl.AddLine(p + new Vector2(0, h - 1), p + new Vector2(w, h - 1), Hex(active ? Coral : Line), active ? .18f * E : 1);
            else if (active)
                dl.AddRect(p, p + new Vector2(w, h), Hex(Coral, .7f), E * .22f);
            uint tint = Hex(active ? 0xffa299 : nav ? 0xedeef3 : 0xd7d7df);
            if (icons)
            {
                Vector2 center = p + new Vector2(w, h) * .5f;
                if (id == "drift") { DriftIcon(dl, center, i, tint); Hint(labels[i]); }
                else
                {
                    var textSize = ImGui.CalcTextSize(labels[i]);
                    var at = center - new Vector2(textSize.X * .5f + E * .92f, 0);
                    if (id == "frame")
                    {
                        Vector2 half = new Vector2(.74f, .52f) * E;
                        dl.AddRectFilled(at - half, at + half, Hex(Coral, .35f), .12f * E);
                        if (i == 0) dl.AddTriangleFilled(at - half, at + new Vector2(-half.X, half.Y), at + half, tint);
                        if (i == 1) dl.AddRect(at - half, at + half, tint, .12f * E, ImDrawFlags.None, 2);
                        Hint(i == 0 ? "透明图片无框，矩形图片加细框" : labels[i]);
                    }
                    else if (i == 1 || i == 3) DriftIcon(dl, at, i == 1 ? 0 : 5, tint);
                    else if (i == 2)
                    {
                        dl.AddRect(at - new Vector2(.25f * E), at + new Vector2(.25f * E), tint);
                        dl.AddRect(at - new Vector2(.55f * E), at + new Vector2(.55f * E), tint);
                    }
                    else for (int k = -2; k <= 2; k++)
                        dl.AddLine(at + new Vector2(k * .22f, -.45f) * E, at + new Vector2(k * .22f, .45f) * E, Hex(active ? Coral : Muted, .18f * (k + 3)), .15f * E);
                    dl.AddText(center - textSize * .5f + new Vector2(E * .97f, 0), tint, labels[i]);
                }
            }
            else dl.AddText(p + (new Vector2(w, h) - ImGui.CalcTextSize(labels[i])) * .5f, tint, labels[i]);
        }
        ImGui.PopID();
        return changed;
    }

    private static void DriftIcon(ImDrawListPtr dl, Vector2 p, int kind, uint tint)
    {
        float r = E * .55f;
        void Arrow(Vector2 start, Vector2 d)
        {
            var tip = start + d;
            var wing = new Vector2(-d.Y, d.X) * .3f;
            dl.AddLine(start, tip, tint, 1.7f);
            dl.AddLine(tip, tip - d * .34f + wing, tint, 1.7f);
            dl.AddLine(tip, tip - d * .34f - wing, tint, 1.7f);
        }
        if (kind is 0 or 1 or 5)
        {
            Vector2 d = (kind == 5 ? Vector2.UnitX : kind == 1 ? Vector2.UnitY : -Vector2.UnitY) * r;
            Arrow(p - d, d * 2);
        }
        else if (kind == 2)
        {
            dl.AddCircle(p, r, tint, 20, 1.5f);
            dl.AddCircleFilled(p - new Vector2(r, 0), r * .31f, tint);
            dl.AddCircleFilled(p + new Vector2(r, 0), r * .31f, tint);
        }
        else if (kind == 3)
        {
            for (int i = 0; i < 4; i++)
            {
                Vector2 d = new((i & 1) == 0 ? 1 : -1, i < 2 ? 1 : -1);
                Arrow(p + d * r * .18f, d * r * .72f);
            }
        }
        else
        {
            for (int i = -1; i <= 1; i++)
            {
                var end = p + new Vector2(i == 0 ? 1 : .44f, i * .58f) * r;
                dl.AddLine(p + new Vector2(-1, i * .58f) * r, end, tint, 1.5f);
                dl.AddCircleFilled(end, r * .12f, tint);
            }
        }
    }

    internal static bool Select(string name, ref int value, string[] options, float width = 0, float caption = 8)
    {
        Label(name, caption);
        ImGui.SetNextItemWidth(width > 0 ? width : -1);
        return ImGui.Combo("##" + name, ref value, options, options.Length);
    }

    internal static bool Color(string name, ref Vector3 color)
    {
        Label(name);
        ImGui.SetNextItemWidth(-1);
        bool changed = ImGui.ColorEdit3("##" + name, ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel);
        ImGui.SameLine();
        ImGui.TextDisabled($"#{(int)Math.Round(color.X * 255):X2}{(int)Math.Round(color.Y * 255):X2}{(int)Math.Round(color.Z * 255):X2}");
        return changed;
    }

    internal static bool Range(string name, ref float v, float min, float max, string format = "%.2f", float width = 0, float caption = 8)
    {
        float w = width > 0 ? width : W;
        float box = (format.Length > 6 ? 6.8f : 5.6f) * E;
        ImGui.PushID(name);
        Label(name, caption);
        float track = Math.Max(2 * E, w - caption * E - box - Gap);
        ImGui.SetNextItemWidth(track);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0f);
        bool changed = ImGui.SliderFloat("##track", ref v, min, max, format, ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.NoInput);
        ImGui.PopStyleVar();
        var p = ImGui.GetItemRectMin();
        var dl = ImGui.GetWindowDrawList();
        float r = .35f * E;
        Vector2 a = p + new Vector2(r, H / 2), b = p + new Vector2(track - r, H / 2);
        Vector2 m = Vector2.Lerp(a, b, Math.Clamp((v - min) / (max - min), 0f, 1f));
        dl.AddLine(a, b, Hex(0x50515d), .18f * E);
        dl.AddLine(a, m, Hex(Coral), .18f * E);
        if (ImGui.IsItemHovered() || ImGui.IsItemActive()) dl.AddCircleFilled(m, r * 1.8f, Hex(Coral, .25f), 20);
        dl.AddCircleFilled(m, r, Hex(0xfff8f5), 20);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(box);
        changed |= ImGui.DragFloat("##value", ref v, (max - min) / 350, min, max, format, ImGuiSliderFlags.AlwaysClamp);
        Hint("拖动微调，按住 Ctrl 点击可直接输入");
        ImGui.PopID();
        return changed;
    }

    internal static bool Count(string name, ref int v, int min, int max, string unit = "", float width = 0, float caption = 8)
    {
        float x = v;
        if (!Range(name, ref x, min, max, "%.0f" + unit, width, caption)) return false;
        v = (int)MathF.Round(x);
        return true;
    }

    internal static bool Scenes(ref bool duty, ref bool cutscene, ref bool combat)
    {
        bool changed = false;
        Label("自动隐藏场景");
        string summary = string.Join("、", new[] { duty ? "副本" : "", cutscene ? "过场与对话" : "", combat ? "战斗" : "" }.Where(s => s.Length > 0));
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##hide", summary == "" ? "无" : summary))
        {
            changed |= ImGui.Checkbox("副本内", ref duty);
            changed |= ImGui.Checkbox("过场动画与对话", ref cutscene);
            changed |= ImGui.Checkbox("战斗中", ref combat);
            ImGui.EndCombo();
        }
        return changed;
    }

    internal static bool Timing(ref float enter, ref float hold, ref float exit, float minHold, float maxHold)
    {
        float w = W, height = 2.7f * E, sum = enter + hold + exit;
        var p = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        float a = Math.Clamp(enter / sum, .065f, .44f), b = 1 - Math.Clamp(exit / sum, .065f, .44f);
        Vector2 x = p + new Vector2(0, height), y = p + new Vector2(w * a, E * .35f),
            z = p + new Vector2(w * b, E * .35f), t = p + new Vector2(w, height);
        dl.AddQuadFilled(x, y, z, t, Hex(Coral, .16f));
        dl.AddLine(x, y, Hex(Coral), 2); dl.AddLine(y, z, Hex(Coral), 2); dl.AddLine(z, t, Hex(Coral), 2);
        dl.AddCircleFilled(y, .23f * E, Hex(0xffeeea)); dl.AddCircleFilled(z, .23f * E, Hex(0xffeeea));
        ImGui.Dummy(new(w, height));
        w = (w - 2 * Gap) / 3;
        bool Field(string label, ref float value, float low, float high)
        {
            Label(label, 3);
            ImGui.SetNextItemWidth(w - 3 * E);
            return ImGui.DragFloat("##" + label, ref value, .01f, low, high, "%.2f s", ImGuiSliderFlags.AlwaysClamp);
        }
        bool change = Field("淡入", ref enter, .05f, 3);
        ImGui.SameLine(); change |= Field("停留", ref hold, minHold, maxHold);
        ImGui.SameLine(); change |= Field("淡出", ref exit, .05f, 3);
        return change;
    }

    internal static bool SpatialControls(int mode, ref float distance, ref float height, ref float size, ref int count,
        ref float arc, ref float spread, ref float vertical, int capacity, bool images = false)
    {
        float w = W, controls = w * .60f;
        var p = ImGui.GetCursorScreenPos();
        ImGui.BeginGroup();
        bool changed = Range(mode is 3 or 5 ? "环绕半径" : "基准距离", ref distance, images ? 2.5f : 3, 35, "%.2f m", controls, 5.3f);
        changed |= Range("离地高度", ref height, .2f, 8, "%.2f m", controls, 5.3f);
        changed |= Range(images ? "图片高度" : "字号", ref size, images ? .4f : .2f, images ? 6 : 2, "%.2f m", controls, 5.3f);
        changed |= Count("最多同屏", ref count, 1, capacity, images ? " 张" : " 句", controls, 5.3f);
        ImGui.EndGroup();
        float h = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0, w - controls - w * .37f);
        LayoutSketch(p + new Vector2(w * .63f, 0), new Vector2(w * .37f, h), mode, distance, height, size, count, arc, spread, vertical);
        ImGui.Dummy(new(w * .37f, h));
        if (mode is 2 or 3)
        {
            bool expanded = ImGui.TreeNode(mode == 2 ? "扇形与随机范围" : "随机范围");
            ImGui.SameLine();
            ImGui.TextDisabled((mode == 2 ? $"左右 {arc:0.#}°    " : "") + $"距离 ±{spread:0.##} m    高度 ±{vertical:0.##} m");
            if (expanded)
            {
                if (mode == 2) changed |= Range("左右半角", ref arc, 10, 180, "%.1f°");
                changed |= Range("距离浮动", ref spread, 0, 12, "%.2f m");
                changed |= Range("高度浮动", ref vertical, 0, 4, "%.2f m");
                ImGui.TreePop();
            }
        }
        return changed;
    }

    private static void LayoutSketch(Vector2 p, Vector2 size, int mode, float dist, float height, float scale,
        int count, float arc, float spread, float vertical)
    {
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p, p + size, Hex(0x1d1f27), .4f * E);
        dl.PushClipRect(p, p + size, true);
        bool ring = mode is 3 or 5 || (mode == 2 && arc > 100);
        Vector2 origin = p + size * new Vector2(.5f, ring ? .59f : .85f);
        for (int i = -6; i <= 6; i++) dl.AddLine(p + new Vector2(size.X * (.5f + i * .062f), 0), p + size * new Vector2(.5f + i * .19f, 1), Hex(Line, .44f));
        for (int i = 1; i < 9; i++)
        {
            var a = p + new Vector2(0, size.Y * i * i / 81);
            dl.AddLine(a, a + new Vector2(size.X, 0), Hex(Line, .44f));
        }
        float angle = mode is 3 or 5 ? MathF.PI : mode == 2 ? arc * MathF.PI / 180 : .19f;
        Vector2 Point(float x, float r = 1) => origin + size * new Vector2(MathF.Sin(x * angle) * .4f, -MathF.Cos(x * angle) * (ring ? .36f : .59f)) * r;
        for (int i = -32; i < 32; i++)
        {
            Vector2 a = Point(i / 32f), b = Point((i + 1) / 32f);
            if (mode != 4) dl.AddTriangleFilled(origin, a, b, Hex(Coral, .135f));
            if (mode != 4) dl.AddLine(a, b, Hex(Coral, .8f), 1.2f);
        }
        int n = mode <= 1 ? 1 : Math.Min(count, ring ? 6 : mode == 4 ? 4 : 3);
        for (int i = 0; i < n; i++)
        {
            float x = n == 1 ? 0 : (i - (n - 1) * .5f) * (ring ? 2f / n : 1.35f / (n - 1));
            float depth = .58f + .35f * dist / 35;
            if (mode is 2 or 3) depth += spread / 60 * (i % 2 == 0 ? -1 : 1);
            var foot = mode == 4 ? origin + size * new Vector2(i % 2 == 0 ? -.24f : .24f, -.12f - .16f * i) : Point(x, depth);
            float rise = .8f + .19f * height + (mode is 2 or 3 ? vertical * (i % 2 == 0 ? .14f : -.14f) : 0);
            var card = foot - new Vector2(0, rise * E);
            var half = new Vector2(1, .46f) * E * (.74f + Math.Min(scale, .95f) * .42f);
            dl.AddLine(foot, card, Hex(Coral, .85f)); dl.AddCircleFilled(foot, E * .1f, Hex(Coral));
            dl.AddRectFilled(card - half, card + half, Hex(0x613f45), E * .14f);
            dl.AddRect(card - half, card + half, Hex(0xffab9d), E * .14f);
            dl.AddLine(card - half * .6f, card + half * new Vector2(.65f, -.6f), Hex(0xffddd5));
            dl.AddLine(card + half * new Vector2(-.6f, .18f), card + half * .18f, Hex(0xffddd5));
        }
        dl.AddCircleFilled(origin, E * .87f, Hex(0x202129));
        dl.AddCircle(origin, E * .87f, Hex(Muted, .7f));
        dl.AddTriangleFilled(origin + new Vector2(0, -.55f * E), origin + new Vector2(.45f, .34f) * E, origin + new Vector2(-.45f, .34f) * E, Hex(0xfff5ee));
        dl.PopClipRect();
        dl.AddRect(p, p + size, Hex(Line), .4f * E);
    }
}
