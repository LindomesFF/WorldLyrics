using Dalamud.Bindings.ImGui;
using WorldLyrics.Core.DepthOcclusion;

namespace WorldLyrics.Rendering;

internal sealed class WorldDrawList(DepthOcclusionRenderer? depthRenderer = null)
{
    private readonly record struct Item(float Depth, int Sequence, Action<ImDrawListPtr> Draw, bool Masked);
    private readonly List<Item> items = new(48);
    private int depthItemCount;
    private readonly List<Action> release = new(4);
    private readonly GameWindowMask mask = new();

    public void Add(float depth, Action<ImDrawListPtr> draw, bool masked = true)
    {
        if (float.IsFinite(depth)) items.Add(new(depth, items.Count, draw, masked));
    }

    internal void Add(string moduleId, float depth, CameraFrame camera, Action<ImDrawListPtr, CameraFrame> draw,
        bool masked = true, bool depthOccluded = true)
    {
        if (!depthOccluded || depthRenderer == null)
        {
            Add(depth, list => draw(list, camera), masked);
            return;
        }
        bool prepared = false;
        OccludedImage? image = null;
        if (float.IsFinite(depth)) depthItemCount++;
        Add(depth, list =>
        {
            if (!prepared)
            {
                prepared = true;
                image = depthRenderer.TryRender(moduleId, camera, depth, draw);
            }
            if (image is { } result) result.Draw(list);
            else draw(list, camera);
        }, masked);
    }

    internal void AddPlane(float depth, CameraFrame camera, Func<ImagePlane?> prepare, bool masked,
        bool depthOccluded = true, string moduleId = "gallery")
    {
        bool prepared = false;
        ImagePlane? plane = null;
        OccludedImage? image = null;
        if (depthOccluded && depthRenderer != null && float.IsFinite(depth)) depthItemCount++;
        Add(depth, list =>
        {
            if (!prepared)
            {
                prepared = true;
                plane = prepare();
                if (plane is { } surface && depthOccluded && depthRenderer != null)
                    image = depthRenderer.TryRender(camera, surface, moduleId);
            }
            if (image is { } result) result.Draw(list);
            else plane?.Draw(list, camera);
        }, masked);
    }

    public void AfterFrame(Action cleanup) => release.Add(cleanup);

    public void Draw()
    {
        if (items.Count > 0)
            Flush(ImGui.GetBackgroundDrawList(), () => mask.TryRead() ? mask.Visible : null);
    }

    internal void Flush(ImDrawListPtr list, Func<IReadOnlyList<ScreenRect>?> readMask)
    {
        items.Sort(static (a, b) =>
        {
            int order = b.Depth.CompareTo(a.Depth);
            return order != 0 ? order : a.Sequence.CompareTo(b.Sequence);
        });
        var clips = items.Exists(static item => item.Masked) ? readMask() : null;
        depthRenderer?.BeginBatch(depthItemCount);
        try { DrawItems(list, clips); }
        finally { depthRenderer?.EndBatch(); }
    }

    private void DrawItems(ImDrawListPtr list, IReadOnlyList<ScreenRect>? clips)
    {
        foreach (var item in items)
        {
            if (item.Masked && clips is { Count: 0 }) continue;
            if (!item.Masked || clips == null)
            {
                item.Draw(list);
                continue;
            }
            foreach (var clip in clips)
            {
                list.PushClipRect(clip.Min, clip.Max, true);
                try { item.Draw(list); }
                finally { list.PopClipRect(); }
            }
        }
    }

    public void EndFrame()
    {
        Exception? failure = null;
        try
        {
            foreach (var cleanup in release)
            {
                try { cleanup(); }
                catch (Exception ex) { failure ??= ex; }
            }
        }
        finally { items.Clear(); release.Clear(); depthItemCount = 0; }
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
