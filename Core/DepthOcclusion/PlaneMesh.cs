using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using WorldLyrics.Rendering;

namespace WorldLyrics.Core.DepthOcclusion;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DepthVertex(Vector3 Position, Vector2 Uv, uint Color);
internal readonly record struct PixelRect(int X, int Y, int Width, int Height);
internal readonly record struct DepthBatch(nint Texture, int StartVertex, int VertexCount, PixelRect Scissor);

internal sealed unsafe class PlaneMesh : IDisposable
{
    internal readonly List<DepthVertex> Vertices = new();
    internal readonly List<DepthBatch> Batches = new();
    private readonly DepthCapture capture = new();
    private CameraFrame camera;
    private DepthMapping depth;
    private ImDrawListPtr scratch;

    public void Dispose()
    {
        if (scratch.Handle != null) scratch.Destroy();
        scratch = default;
    }

    internal PixelRect Build(in ImagePlane plane, in CameraFrame frame, DepthMapping mapping)
    {
        var copy = plane;
        return Build(frame, mapping, frame.Clip(plane.Center).Z, (list, cam) => copy.Draw(list, cam));
    }

    internal PixelRect Build(in CameraFrame frame, DepthMapping mapping, float fallbackClipZ,
        Action<ImDrawListPtr, CameraFrame> draw)
    {
        camera = frame;
        depth = mapping;
        var viewportSize = frame.HalfSize * 2f;
        var origin = frame.ScreenCenter - frame.HalfSize;
        var min = viewportSize;
        var max = Vector2.Zero;
        Vertices.Clear();
        Batches.Clear();

        if (scratch.Handle == null) scratch = ImGui.ImDrawList(ImGui.GetDrawListSharedData());
        scratch._ResetForNewFrame();
        if (ImGui.GetFontTexIdWhitePixel().Handle == 0)
            scratch.Flags &= ~ImDrawListFlags.AntiAliasedLinesUseTex;
        scratch.PushClipRect(origin, frame.ScreenCenter + frame.HalfSize);
        scratch.PushTextureID(ImGui.GetFontTexIdWhitePixel());
        capture.Begin(scratch, frame, fallbackClipZ);
        ReadOnlySpan<float> invW;
        try
        {
            draw(scratch, frame);
            invW = capture.Complete(scratch.VtxBuffer.Size);
        }
        catch
        {
            capture.Cancel();
            throw;
        }

        int vtxCount = scratch.VtxBuffer.Size;
        int idxCount = scratch.IdxBuffer.Size;
        int cmdCount = scratch.CmdBuffer.Size;
        for (int c = 0; c < cmdCount; c++)
        {
            var cmd = scratch.CmdBuffer[c];
            if (cmd.ElemCount == 0 || cmd.UserCallback != null) continue;
            var clipMin = Vector2.Clamp(new Vector2(cmd.ClipRect.X, cmd.ClipRect.Y) - origin, Vector2.Zero, viewportSize);
            var clipMax = Vector2.Clamp(new Vector2(cmd.ClipRect.Z, cmd.ClipRect.W) - origin, Vector2.Zero, viewportSize);
            int sx = (int)clipMin.X, sy = (int)clipMin.Y;
            int sr = (int)clipMax.X, sb = (int)clipMax.Y;
            if (sr <= sx || sb <= sy) continue;
            var scissor = new PixelRect(sx, sy, sr - sx, sb - sy);

            int batchStart = Vertices.Count;
            var cmdMin = viewportSize;
            var cmdMax = Vector2.Zero;
            int baseIdx = (int)cmd.IdxOffset;
            int baseVtx = (int)cmd.VtxOffset;
            for (int e = 0; e + 2 < (int)cmd.ElemCount && baseIdx + e + 2 < idxCount; e += 3)
            {
                int i0 = baseVtx + scratch.IdxBuffer[baseIdx + e];
                int i1 = baseVtx + scratch.IdxBuffer[baseIdx + e + 1];
                int i2 = baseVtx + scratch.IdxBuffer[baseIdx + e + 2];
                if ((uint)i0 >= (uint)vtxCount || (uint)i1 >= (uint)vtxCount || (uint)i2 >= (uint)vtxCount) continue;
                var v0 = Project(scratch.VtxBuffer[i0], invW[i0], origin, ref cmdMin, ref cmdMax);
                var v1 = Project(scratch.VtxBuffer[i1], invW[i1], origin, ref cmdMin, ref cmdMax);
                var v2 = Project(scratch.VtxBuffer[i2], invW[i2], origin, ref cmdMin, ref cmdMax);
                if (v0.Position == v1.Position || v1.Position == v2.Position || v0.Position == v2.Position) continue;
                Vertices.Add(v0);
                Vertices.Add(v1);
                Vertices.Add(v2);
            }

            int count = Vertices.Count - batchStart;
            if (count == 0) continue;
            var bLo = Vector2.Max(cmdMin, new Vector2(sx, sy));
            var bHi = Vector2.Min(cmdMax, new Vector2(sr, sb));
            if (bHi.X > bLo.X && bHi.Y > bLo.Y)
            {
                min = Vector2.Min(min, bLo);
                max = Vector2.Max(max, bHi);
            }
            nint tex = (nint)cmd.GetTexID().Handle;
            if (Batches.Count > 0 && Batches[^1] is { } last && last.Texture == tex && last.Scissor == scissor &&
                last.StartVertex + last.VertexCount == batchStart)
                Batches[^1] = last with { VertexCount = last.VertexCount + count };
            else
                Batches.Add(new(tex, batchStart, count, scissor));
        }

        if (max.X <= min.X || max.Y <= min.Y) return default;
        var lo = Vector2.Clamp(min, Vector2.Zero, viewportSize);
        var hi = Vector2.Clamp(max, Vector2.Zero, viewportSize);
        int x = (int)MathF.Floor(lo.X), y = (int)MathF.Floor(lo.Y);
        return new(x, y, Math.Max(0, (int)MathF.Ceiling(hi.X) - x), Math.Max(0, (int)MathF.Ceiling(hi.Y) - y));
    }

    private DepthVertex Project(ImDrawVert vertex, float reciprocalW, Vector2 origin, ref Vector2 min, ref Vector2 max)
    {
        var pixel = vertex.Pos - origin;
        min = Vector2.Min(min, pixel);
        max = Vector2.Max(max, pixel);
        var ndc = (vertex.Pos - camera.ScreenCenter) / camera.HalfSize;
        ndc.Y = -ndc.Y;
        float z = depth.A + depth.B * reciprocalW;
        if (!float.IsFinite(z)) throw new InvalidOperationException("世界图元深度无效");
        return new(new(ndc, z), vertex.Uv, vertex.Col);
    }
}
