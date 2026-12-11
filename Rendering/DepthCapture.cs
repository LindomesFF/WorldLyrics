using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

// Records 1/W (reciprocal forward clip depth) alongside a scratch ImDrawList when 3D depth
// occlusion is rasterizing a multi-primitive world submission. Inactive during normal 2D draws.
internal sealed unsafe class DepthCapture
{
    [ThreadStatic] private static DepthCapture? current;
    private ImDrawList* target;
    private CameraFrame camera;
    private float fallbackInvW;
    private readonly List<float> invW = new(256);

    internal static bool ActiveFor(ImDrawListPtr list) =>
        current is { } active && active.target != null && active.target == list.Handle;

    internal void Begin(ImDrawListPtr list, in CameraFrame frame, float fallbackClipZ)
    {
        target = list.Handle;
        camera = frame;
        fallbackInvW = Reciprocal(fallbackClipZ);
        invW.Clear();
        current = this;
    }

    internal ReadOnlySpan<float> Complete(int vertexCount)
    {
        PadTo(vertexCount);
        target = null;
        if (ReferenceEquals(current, this)) current = null;
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(invW);
    }

    internal void Cancel()
    {
        target = null;
        if (ReferenceEquals(current, this)) current = null;
    }

    internal static float Reciprocal(float clipZ) =>
        1f / MathF.Max(0.05f, float.IsFinite(clipZ) ? clipZ : PerspectivePlane.Near);

    private void PadTo(int count)
    {
        while (invW.Count < count) invW.Add(fallbackInvW);
        if (invW.Count > count) invW.RemoveRange(count, invW.Count - count);
    }

    internal static void RecordQuad(ImDrawListPtr list, int start, float z0, float z1, float z2, float z3)
    {
        if (current is not { } active || active.target != list.Handle) return;
        int end = list.VtxBuffer.Size;
        if (end < start + 4) return;
        active.PadTo(start);
        active.invW.Add(Reciprocal(z0));
        active.invW.Add(Reciprocal(z1));
        active.invW.Add(Reciprocal(z2));
        active.invW.Add(Reciprocal(z3));
        active.PadTo(end);
    }

    internal static void RecordQuadInvW(ImDrawListPtr list, int start, float w0, float w1, float w2, float w3)
    {
        if (current is not { } active || active.target != list.Handle) return;
        int end = list.VtxBuffer.Size;
        if (end < start + 4) return;
        active.PadTo(start);
        active.invW.Add(SanitizeInvW(w0, active.fallbackInvW));
        active.invW.Add(SanitizeInvW(w1, active.fallbackInvW));
        active.invW.Add(SanitizeInvW(w2, active.fallbackInvW));
        active.invW.Add(SanitizeInvW(w3, active.fallbackInvW));
        active.PadTo(end);
    }

    internal static void RecordUniform(ImDrawListPtr list, int start, float clipZ)
    {
        if (current is not { } active || active.target != list.Handle) return;
        int end = list.VtxBuffer.Size;
        if (end <= start) return;
        active.PadTo(start);
        float w = Reciprocal(clipZ);
        for (int i = start; i < end; i++) active.invW.Add(w);
    }

    internal static void RecordSegment(ImDrawListPtr list, int start, Vector2 from, float fromZ, Vector2 to, float toZ)
    {
        if (current is not { } active || active.target != list.Handle) return;
        int end = list.VtxBuffer.Size;
        if (end <= start) return;
        active.PadTo(start);
        float w0 = Reciprocal(fromZ), w1 = Reciprocal(toZ);
        var ab = to - from;
        float lenSq = ab.LengthSquared();
        for (int i = start; i < end; i++)
        {
            float t = lenSq > 1e-6f ? Math.Clamp(Vector2.Dot(list.VtxBuffer[i].Pos - from, ab) / lenSq, 0f, 1f) : 0.5f;
            active.invW.Add(float.Lerp(w0, w1, t));
        }
    }

    internal static bool TryGetQuadInvW(ImDrawListPtr list, int v, out float w0, out float w1, out float w2, out float w3)
    {
        w0 = w1 = w2 = w3 = 0f;
        if (current is not { } active || active.target != list.Handle || v < 0 || v + 3 >= active.invW.Count)
            return false;
        w0 = active.invW[v];
        w1 = active.invW[v + 1];
        w2 = active.invW[v + 2];
        w3 = active.invW[v + 3];
        return true;
    }

    private static float SanitizeInvW(float w, float fallback) =>
        float.IsFinite(w) && w > 1e-5f ? MathF.Min(w, 20f) : fallback;
}
