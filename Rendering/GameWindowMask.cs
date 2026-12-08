using Dalamud.Interface.Utility;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace WorldLyrics.Rendering;

internal readonly record struct ScreenRect(Vector2 Min, Vector2 Max)
{
    public float Area => (Max.X - Min.X) * (Max.Y - Min.Y);
    public bool HasArea => Min.X < Max.X && Min.Y < Max.Y;
    public ScreenRect Intersect(ScreenRect other) => new(Vector2.Max(Min, other.Min), Vector2.Min(Max, other.Max));
}

internal sealed class GameWindowMask
{
    private const int Limit = 24;
    private readonly List<ScreenRect> visible = new(Limit);
    private readonly List<ScreenRect> pieces = new(4 * Limit);
    public IReadOnlyList<ScreenRect> Visible => visible;

    // The caller draws once, without a clip override, when this returns false.
    public unsafe bool TryRead()
    {
        visible.Clear();
        try
        {
            if (!ReadLocal(AtkStage.StaticAddressPointers.ppInstance, out nint stage) || stage == 0 ||
                !ReadLocal(&((AtkStage*)stage)->RaptureAtkUnitManager, out nint manager) || manager == 0 ||
                !ReadLocal(&((RaptureAtkUnitManager*)manager)->AllLoadedUnitsList, out AtkUnitList units)) return false;
            var entries = units.Entries;
            int count = units.Count;
            if (count == 0 || count > entries.Length) return false;
            var view = ImGuiHelpers.MainViewport;
            var screen = new ScreenRect(view.Pos, view.Pos + view.Size);
            if (!screen.HasArea) return false;
            bool masked = false;
            for (int i = 0; i < count; ++i)
            {
                AtkUnitBase* unit = entries[i].Value;
                if (!TryWindow(unit, screen, out var window)) continue;
                if (!masked) visible.Add(screen);
                masked = true;
                Subtract(window);
                if (visible.Count == 0) break;
            }
            return masked;
        }
        catch (Exception)
        {
            // During UI teardown even the interop function bindings may be unavailable.
            visible.Clear();
            return false;
        }
    }

    // A failed self-process copy is recoverable even if a node was freed during teardown.
    // Every game pointer is copied before inspecting it. No native method is called on a live node.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int ReadProcessMemory(nint process, void* address, void* buffer, nuint size, out nuint read);

    private static unsafe bool ReadLocal<T>(void* address, out T value) where T : unmanaged
    {
        T copy = default;
        bool ok = address != null && ReadProcessMemory(-1, address, &copy, (nuint)sizeof(T), out var read) != 0 &&
                  read == (nuint)sizeof(T);
        value = copy;
        return ok;
    }

    internal static unsafe bool TryWindow(AtkUnitBase* address, ScreenRect screen, out ScreenRect rect)
    {
        rect = default;
        if (!ReadLocal(address, out AtkUnitBase unit) || !unit.IsReady || !unit.IsVisible || unit.Alpha == 0 ||
            unit.UiFlagsHideCount != 0 || unit.WindowNode == null || unit.RootNode == null) return false;
        ReadOnlySpan<byte> name = unit.Name;
        if (name.IsEmpty || name[0] == 0) return false;
        if (name[0] == (byte)'_') name = name[1..];
        if (IsHud(name) || !ReadLocal(unit.RootNode, out AtkResNode root) ||
            (root.NodeFlags & NodeFlags.Visible) == 0 || root.Color.A == 0) return false;

        if (!ReadLocal(unit.WindowNode, out AtkComponentNode frame) || !HasVisibleFrame(&frame) ||
            !ReadLocal(frame.Component, out AtkComponentBase component) || component.UldManager.NodeListCount == 0 ||
            component.UldManager.NodeList == null) return false;
        return FrameBounds(frame.AtkResNode, screen, out rect);
    }

    internal static bool FrameBounds(in AtkResNode frame, ScreenRect screen, out ScreenRect rect)
    {
        // The node carries its accumulated 2D transform and screen-space origin.
        var origin = screen.Min + new Vector2(frame.ScreenX, frame.ScreenY);
        var matrix = frame.Transform;
        var x = new Vector2(matrix.M11, matrix.M12) * frame.Width;
        var y = new Vector2(matrix.M21, matrix.M22) * frame.Height;
        var lo = origin + Vector2.Min(x, Vector2.Zero) + Vector2.Min(y, Vector2.Zero);
        var hi = origin + Vector2.Max(x, Vector2.Zero) + Vector2.Max(y, Vector2.Zero);
        var size = screen.Max - screen.Min;
        var extent = hi-lo;
        rect = default;
        if (!float.IsFinite(lo.LengthSquared()) || !float.IsFinite(hi.LengthSquared()) ||
            extent.X < 12 || extent.Y < 12 || extent.X > size.X * 3 || extent.Y > size.Y * 3) return false;
        rect = screen.Intersect(new(lo + Vector2.One, hi - Vector2.One));
        return rect.HasArea;
    }

    internal static unsafe bool HasVisibleFrame(AtkComponentNode* frame) =>
        frame != null && frame->Component != null && frame->Width > 0 && frame->Height > 0 &&
        (frame->NodeFlags & NodeFlags.Visible) != 0 && frame->Color.A != 0;

    private static bool IsHud(ReadOnlySpan<byte> name) =>
        name.StartsWith("NamePlate"u8) || name.StartsWith("FlyText"u8) || name.StartsWith("BattleTalk"u8) ||
        name.StartsWith("PopUpText"u8) || name.StartsWith("ScreenText"u8) || name.StartsWith("NaviMap"u8) ||
        name.StartsWith("ActionBar"u8) || name.StartsWith("ActionCross"u8) || name.StartsWith("ActionDoubleCross"u8) ||
        name.StartsWith("JobHud"u8) || name.StartsWith("TargetInfo"u8) || name.StartsWith("FocusTargetInfo"u8) ||
        name.StartsWith("PartyList"u8) || name.StartsWith("AllianceList"u8) || name.StartsWith("EnemyList"u8) ||
        name.StartsWith("ToDoList"u8) || name.StartsWith("ScenarioTree"u8) || name.StartsWith("ParameterWidget"u8) ||
        name.StartsWith("StatusCustom"u8) || name.StartsWith("Status\0"u8) || name.StartsWith("Exp\0"u8) ||
        name.StartsWith("DTR"u8) || name.StartsWith("MainCommand\0"u8) || name.StartsWith("ChatLog\0"u8) ||
        name.StartsWith("ChatLogPanel"u8) || name.StartsWith("LimitBreak"u8) || name.StartsWith("CastBar"u8) ||
        name.StartsWith("Filter\0"u8) || name.StartsWith("FadeMiddle"u8) || name.StartsWith("FadeBack"u8) ||
        name.StartsWith("FadeFront"u8) || name.StartsWith("BagWidget"u8) || name.StartsWith("Money\0"u8);

    internal void Subtract(ScreenRect window)
    {
        pieces.Clear();
        foreach (var r in visible)
        {
            var cut = r.Intersect(window);
            if (!cut.HasArea) { pieces.Add(r); continue; }
            if (r.Min.Y < cut.Min.Y) pieces.Add(new(r.Min, new(r.Max.X, cut.Min.Y)));
            if (cut.Max.Y < r.Max.Y) pieces.Add(new(new(r.Min.X, cut.Max.Y), r.Max));
            if (r.Min.X < cut.Min.X) pieces.Add(new(new(r.Min.X, cut.Min.Y), new(cut.Min.X, cut.Max.Y)));
            if (cut.Max.X < r.Max.X) pieces.Add(new(new(cut.Max.X, cut.Min.Y), new(r.Max.X, cut.Max.Y)));
        }
        // Join only complete shared edges. At the limit discard small visible islands;
        // expanding a clip across an occluder would draw on the native window.
        for (int i = 0; i < pieces.Count; ++i)
        for (int j = pieces.Count - 1; j > i; --j)
        {
            var a = pieces[i];
            var b = pieces[j];
            if ((a.Min.X == b.Min.X && a.Max.X == b.Max.X && (a.Max.Y == b.Min.Y || b.Max.Y == a.Min.Y)) ||
                (a.Min.Y == b.Min.Y && a.Max.Y == b.Max.Y && (a.Max.X == b.Min.X || b.Max.X == a.Min.X)))
            {
                pieces[i] = new(Vector2.Min(a.Min, b.Min), Vector2.Max(a.Max, b.Max));
                pieces.RemoveAt(j);
                j = pieces.Count;
            }
        }
        if (pieces.Count > Limit)
        {
            pieces.Sort(static (a, b) => b.Area.CompareTo(a.Area));
            pieces.RemoveRange(Limit, pieces.Count - Limit);
        }
        visible.Clear();
        visible.AddRange(pieces);
    }
}
