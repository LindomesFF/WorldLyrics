using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

internal static class PerspectivePlane
{
    internal static bool IsBackFacing(Vector3 eye, Vector3 center, Vector3 normal) => Vector3.Dot(eye - center, normal) < 0;

    internal const float Near = 1.30f;
    internal const float FadeRange = 1.45f;
    internal const int CurvedColumns = 24;
    internal const float RevealWidth = 0.12f; // Fraction of the reading width occupied by the feather.
    internal readonly record struct Vertex(Vector3 Clip, Vector2 Uv, float Ring = 0);

    private static float Smooth(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3f - 2f * t); }

    internal static float LensFade(float clipZ) => Smooth((clipZ - Near) / FadeRange);

    internal static uint ScaleAlpha(uint tint, float factor)
    {
        if (factor <= 0.002f) return 0;
        uint baseAlpha = (tint >> 24) & 0xFFu;
        uint scaled = (uint)Math.Clamp(baseAlpha * factor, 0f, 255f);
        return scaled == 0 ? 0 : (tint & 0x00FFFFFFu) | (scaled << 24);
    }

    internal static Vertex GridVertex(Vector3 origin, Vector3 dx, Vector3 dy, Vector3 normal, Vector3 shiftX, Vector3 shiftY,
        Vector2 uvMin, Vector2 uvMax, RippleField wave, bool flip, float x, float y)
    {
        var sample = wave.Active ? wave.Sample(flip ? 1-x : x, y) : default;
        return new(origin + dx*x + dy*y + normal*sample.Depth + shiftX*sample.Shift.X + shiftY*sample.Shift.Y,
            uvMin + (uvMax-uvMin)*new Vector2(x,y), sample.Ring);
    }

    public static void DrawPlane(ImDrawListPtr list, in CameraFrame camera, ImTextureID texture,
                                 Vector3 center, Vector3 right, Vector3 up,
                                 Vector2 uvMin, Vector2 uvMax, uint tint, RippleField wave = default,
                                 Vector3 waveAxis = default, bool ring = false, bool flip = false, float reveal = 1,
                                 SweepDirection direction = SweepDirection.LeftToRight, MeteorWipe wipe = default,
                                 GlyphLighting lighting = default)
    {
        if (((tint >> 24) & 0xFFu) == 0 || reveal <= 0) return;
        float edge = reveal * (1 + RevealWidth);
        var origin = camera.Clip(center - right + up);
        var dx = camera.ClipDirection(2f * right);
        var dy = camera.ClipDirection(-2f * up);
        var end = origin + dx + dy;
        var b = origin + dx;
        var d = origin + dy;


        var displacement = camera.ClipDirection(waveAxis);
        var shiftX = wave.Active ? dx * ((flip ? -1 : 1) / Math.Max(0.0001f, wave.Size.X)) : default;
        var shiftY = wave.Active ? dy / Math.Max(0.0001f, wave.Size.Y) : default;
        // Test the whole deformed envelope against this menu scissor before subdividing.
        var margin = wave.Active ? Vector3.Abs(displacement)*(0.24f + Math.Abs(wave.Bend(0))) + (Vector3.Abs(shiftX)+Vector3.Abs(shiftY))*0.036f : default;
        float zMax = MathF.Max(MathF.Max(origin.Z, end.Z), MathF.Max(b.Z, d.Z));
        if (zMax + margin.Z <= Near + 0.02f) return;
        var lo = (list.GetClipRectMin() - camera.ScreenCenter) / camera.HalfSize;
        var hi = (list.GetClipRectMax() - camera.ScreenCenter) / camera.HalfSize;
        if (OutsideBound(origin.X,b.X,end.X,d.X,lo.X,margin.X) ||
            OutsideBound(-origin.X,-b.X,-end.X,-d.X,-hi.X,margin.X) ||
            OutsideBound(-origin.Y,-b.Y,-end.Y,-d.Y,lo.Y,margin.Y) ||
            OutsideBound(origin.Y,b.Y,end.Y,d.Y,-hi.Y,margin.Y)) return;
        bool OutsideBound(float x0, float x1, float x2, float x3, float bound, float pad)
        {
            float reach = pad + Math.Abs(bound)*margin.Z;
            return x0+reach < bound*origin.Z && x1+reach < bound*b.Z &&
                   x2+reach < bound*end.Z && x3+reach < bound*d.Z;
        }
        int nx = Math.Max(lighting.Columns, wave.Curvature == 0 ? 1 : CurvedColumns);
        int ny = 1;
        if (wave.FishingBite)
        {
            nx = Math.Max(nx, 32);
            ny = Math.Max(ny, 12);
        }
        if (wave.HasImpact)
        {
            nx = Math.Max(nx, Math.Clamp((int)MathF.Ceiling(wave.Size.X * wave.Frequency * 5), 32, 64));
            ny = Math.Max(ny, Math.Clamp((int)MathF.Ceiling(wave.Size.Y * wave.Frequency * 5), 12, 20));
        }
        if (wipe.Active)
        {
            nx = Math.Max(nx, 40);
            ring = true; // Interpolate the wipe's per-vertex opacity through projection and near clipping.
        }
        // Smaller projected cells keep ImGui's affine UV interpolation close to the perspective mapping.
        float zMin = MathF.Max(Near, MathF.Min(MathF.Min(origin.Z, end.Z), MathF.Min(b.Z, d.Z)));
        float depthRatio = zMax / zMin;
        if (depthRatio > 1.03f)
        {
            int perspX = Math.Clamp((int)MathF.Ceiling((depthRatio - 1f) * 18f), 6, 16);
            float zRowMin = MathF.Max(Near, MathF.Min(origin.Z, d.Z));
            float zRowMax = MathF.Max(origin.Z, d.Z);
            nx = Math.Max(nx, perspX);
            ny = Math.Max(ny, zRowMax / zRowMin > 1.08f ? 2 : 1);
        }
        Vertex Grid(float x, float y)
        {
            var vertex = GridVertex(origin, dx, dy, displacement, shiftX, shiftY, uvMin, uvMax, wave, flip, x, y);
            return wipe.Active ? vertex with { Ring = wipe.Weight(flip ? 1 - x : x) } : vertex;
        }

        int firstVertex = list.VtxBuffer.Size;
        Span<Vertex> previous = stackalloc Vertex[nx+1];
        Span<Vertex> current = stackalloc Vertex[nx+1];
        for (int x = 0; x <= nx; x++) previous[x] = Grid((float)x/nx, 0);
        for (int y = 0; y < ny; ++y)
        {
            for (int x = 0; x <= nx; x++) current[x] = Grid((float)x/nx, (float)(y+1)/ny);
            for (int x = 0; x < nx; ++x)
            {
                var a = previous[x];
                var tr = previous[x+1];
                var c = current[x+1];
                var bl = current[x];

                if (wave.Active && Outside(a.Clip, tr.Clip, c.Clip, bl.Clip)) continue;
                float cellMaxZ = MathF.Max(MathF.Max(a.Clip.Z, c.Clip.Z), MathF.Max(tr.Clip.Z, bl.Clip.Z));
                if (cellMaxZ <= Near + 0.02f) continue;

                float cellCenterZ = 0.25f * (a.Clip.Z + c.Clip.Z + tr.Clip.Z + bl.Clip.Z);
                uint cellTint = ScaleAlpha(tint, LensFade(MathF.Max(Near, cellCenterZ)));
                if (ring && Math.Max(Math.Max(a.Ring, c.Ring), Math.Max(tr.Ring, bl.Ring)) < 0.002f) continue;
                if (cellTint == 0) continue;

                if (a.Clip.Z >= Near && tr.Clip.Z >= Near && c.Clip.Z >= Near && bl.Clip.Z >= Near)
                {
                    var sa = camera.Screen(a.Clip);
                    var sb = camera.Screen(tr.Clip);
                    var sc = camera.Screen(c.Clip);
                    var sd = camera.Screen(bl.Clip);
                    if (SafeScreen(camera, sa) && SafeScreen(camera, sb) && SafeScreen(camera, sc) && SafeScreen(camera, sd))
                    {
                        DrawFaceQuad(list, texture, a, tr, c, bl, sa, sb, sc, sd, cellTint, ring, edge, direction);
                    }
                }
                else
                {
                    if (wave.Active)
                    {
                        DrawClipped(list, camera, texture, [a, tr, c], cellTint, ring, edge, direction);
                        DrawClipped(list, camera, texture, [a, c, bl], cellTint, ring, edge, direction);
                    }
                    else DrawClipped(list, camera, texture, [a, tr, c, bl], cellTint, ring, edge, direction);
                }
            }
            var swap = previous; previous = current; current = swap;
        }
        if (lighting.Cue == LifestyleCue.Poor)
        {
            // Shade the final, clipped vertices. Each extrusion slice has the same face UVs.
            for (int i = firstVertex; i < list.VtxBuffer.Size; i++)
            {
                var vertex = list.VtxBuffer[i];
                float shade = lighting.Shade((vertex.Uv.X - uvMin.X) / (uvMax.X - uvMin.X));
                uint c = vertex.Col;
                vertex.Col = (c & 0xFF000000u) | ((uint)(((c >> 16) & 255) * shade) << 16) |
                    ((uint)(((c >> 8) & 255) * shade) << 8) | (uint)((c & 255) * shade);
                list.VtxBuffer[i] = vertex;
            }
        }
    }

    internal static bool SafeScreen(in CameraFrame camera, Vector2 pt)
    {
        if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y)) return false;
        var delta = pt - camera.ScreenCenter;
        return MathF.Abs(delta.X) <= camera.HalfSize.X * 5.5f && MathF.Abs(delta.Y) <= camera.HalfSize.Y * 5.5f;
    }

    // ImGui interpolates texture coordinates in screen space. Cut the band from the actual
    // face triangles so it stays on the glyphs even on oblique, flipped or near-clipped planes.
    public static void DrawSweep(ImDrawListPtr list, ImTextureID texture, int firstFaceVertex, int endFaceVertex,
                                 float progress, uint tint, DynamicStyle style)
    {
        if (!(progress > 0 && progress < 1) || (tint >> 24) == 0) return;
        float radius = style.SweepWidth;
        bool split = style.SweepDirection == SweepDirection.CenterOut;
        float peak = Motion.SweepPeak(progress, radius, style.SweepDirection);
        for (int i = 0; i < (split ? 2 : 1); i++)
        {
            float crest = split ? 0.5f + (i == 0 ? -peak : peak) : peak;
            float min = split && i == 1 ? 0.5f : 0;
            float max = split && i == 0 ? 0.5f : 1;
            DrawLightBand(list, texture, firstFaceVertex, endFaceVertex, crest, radius, min, max, tint);
        }
    }

    internal static void DrawRevealLight(ImDrawListPtr list, ImTextureID texture, int start, int end, float reveal, uint tint,
                                         SweepDirection direction = SweepDirection.LeftToRight)
    {
        float radius = RevealWidth * 0.5f;
        float crest = reveal * (1 + RevealWidth) - radius;
        if (direction == SweepDirection.CenterOut)
        {
            DrawLightBand(list, texture, start, end, 0.5f - crest * 0.5f, radius * 0.5f, 0, 0.5f, tint);
            DrawLightBand(list, texture, start, end, 0.5f + crest * 0.5f, radius * 0.5f, 0.5f, 1, tint);
        }
        else DrawLightBand(list, texture, start, end, direction == SweepDirection.RightToLeft ? 1 - crest : crest,
                           radius, 0, 1, tint);
    }

    private static void DrawLightBand(ImDrawListPtr list, ImTextureID texture, int start, int end,
                                      float crest, float radius, float min, float max, uint tint)
    {
        if ((tint >> 24) == 0) return;
        for (int side = 0; side < 2; side++)
        {
            float left = Math.Max(min, side == 0 ? crest - radius : crest);
            float right = Math.Min(max, side == 0 ? crest : crest + radius);
            if (right <= left) continue;
            float from = Motion.SweepWeight(left, crest, radius, SweepDirection.LeftToRight);
            float to = Motion.SweepWeight(right, crest, radius, SweepDirection.LeftToRight);
            for (int v = start; v < end; v += 4)
            {
                var a = list.VtxBuffer[v];
                var b = list.VtxBuffer[v+1];
                var c = list.VtxBuffer[v+2];
                var d = list.VtxBuffer[v+3];
                bool hasDepth = DepthCapture.TryGetQuadInvW(list, v, out float wa, out float wb, out float wc, out float wd);
                DrawBandTriangle(list, texture, a,b,c, left,right, from,to, tint, TextRaster.FaceUvMax.Y, hasDepth, wa, wb, wc);
                if (c.Pos != d.Pos)
                    DrawBandTriangle(list, texture, a,c,d, left,right, from,to, tint, TextRaster.FaceUvMax.Y, hasDepth, wa, wc, wd);
            }
        }
    }

    private static void DrawFaceQuad(ImDrawListPtr list, ImTextureID texture, Vertex a, Vertex b, Vertex c, Vertex d,
                                     Vector2 sa, Vector2 sb, Vector2 sc, Vector2 sd, uint tint, bool ring, float edge, SweepDirection direction)
    {
        float minU = Math.Min(Math.Min(a.Uv.X, b.Uv.X), Math.Min(c.Uv.X, d.Uv.X));
        float maxU = Math.Max(Math.Max(a.Uv.X, b.Uv.X), Math.Max(c.Uv.X, d.Uv.X));
        // Distance from the reading origin runs 0..1 in each chosen direction.
        var (near, far) = direction switch
        {
            SweepDirection.CenterOut => (Math.Max(0, Math.Max(1 - 2 * maxU, 2 * minU - 1)),
                                         Math.Max(1 - 2 * minU, 2 * maxU - 1)),
            SweepDirection.RightToLeft => (1 - maxU, 1 - minU),
            _ => (minU, maxU),
        };
        if (near >= edge) return;
        if (far + RevealWidth <= edge)
        {
            int quadStart = list.VtxBuffer.Size;
            list.AddImageQuad(texture, sa,sb,sc,sd, a.Uv,b.Uv,c.Uv,d.Uv, tint);
            DepthCapture.RecordQuad(list, quadStart, a.Clip.Z, b.Clip.Z, c.Clip.Z, d.Clip.Z);
            if (ring) FeatherRing(list, a.Ring,b.Ring,c.Ring,d.Ring);
            return;
        }

        ImDrawVert Projected(Vertex v, Vector2 pos) => new()
        { Pos = pos, Uv = v.Uv, Col = ring ? ScaleAlpha(tint, v.Ring) : tint };
        var pa = Projected(a,sa);
        var pb = Projected(b,sb);
        var pc = Projected(c,sc);
        var pd = Projected(d,sd);
        bool captureDepth = DepthCapture.ActiveFor(list);
        float wa = captureDepth ? DepthCapture.Reciprocal(a.Clip.Z) : 0f;
        float wb = captureDepth ? DepthCapture.Reciprocal(b.Clip.Z) : 0f;
        float wc = captureDepth ? DepthCapture.Reciprocal(c.Clip.Z) : 0f;
        float wd = captureDepth ? DepthCapture.Reciprocal(d.Clip.Z) : 0f;
        // Clip the same screen-space triangles ImGui uses for the fully visible face.
        // Three linear spans approximate smoothstep while preserving the original glyph UVs.
        float solid = edge - RevealWidth;
        float shoulder = solid + 0.25f * RevealWidth;
        float toe = solid + 0.75f * RevealWidth;
        Strip(0, solid, 1, 1);
        Strip(solid, shoulder, 1, 0.84375f);
        Strip(shoulder, toe, 0.84375f, 0.15625f);
        Strip(toe, edge, 0.15625f, 0);

        void Strip(float left, float right, float from, float to)
        {
            if (right <= left || right <= 0 || left >= 1) return;
            float lo = Math.Max(0, left), hi = Math.Min(1, right);
            float a0 = float.Lerp(from, to, (lo - left) / (right - left));
            float a1 = float.Lerp(from, to, (hi - left) / (right - left));
            if (direction == SweepDirection.CenterOut)
            {
                Band((1 - hi) * 0.5f, (1 - lo) * 0.5f, a1, a0);
                Band((1 + lo) * 0.5f, (1 + hi) * 0.5f, a0, a1);
            }
            else if (direction == SweepDirection.RightToLeft) Band(1 - hi, 1 - lo, a1, a0);
            else Band(lo, hi, a0, a1);
        }

        void Band(float left, float right, float from, float to)
        {
            if (right <= left) return;
            uint color = tint | 0xFF000000u; // Source alpha already includes lens fade and ripple weight.
            DrawBandTriangle(list, texture, pa,pb,pc, left,right, from,to, color, 0, captureDepth, wa, wb, wc);
            if (sc != sd) DrawBandTriangle(list, texture, pa,pc,pd, left,right, from,to, color, 0, captureDepth, wa, wc, wd);
        }
    }

    private struct BandVert(ImDrawVert vert, float invW)
    {
        public ImDrawVert Vert = vert;
        public float InvW = invW;
    }

    private static void DrawBandTriangle(ImDrawListPtr list, ImTextureID texture, ImDrawVert a, ImDrawVert b,
        ImDrawVert c, float left, float right, float from, float to, uint tint, float vOffset = 0,
        bool hasDepth = false, float wa = 0, float wb = 0, float wc = 0)
    {
        if (MathF.Max(a.Uv.X, MathF.Max(b.Uv.X,c.Uv.X)) <= left ||
            MathF.Min(a.Uv.X, MathF.Min(b.Uv.X,c.Uv.X)) >= right) return;
        Span<BandVert> half = stackalloc BandVert[4];
        Span<BandVert> band = stackalloc BandVert[5];
        int n = ClipU([new(a, wa), new(b, wb), new(c, wc)], half, left, keepGreater: true);
        if (n < 3) return;
        n = ClipU(half[..n], band, right, keepGreater: false);
        for (int i = 0; i < n; i++)
        {
            ref var v = ref band[i].Vert;
            float weight = float.Lerp(from, to, Math.Clamp((v.Uv.X - left) / (right - left), 0, 1));
            v.Col = (tint & 0x00FFFFFFu) | ScaleAlpha(tint, (v.Col >> 24) / 255f * weight);
            v.Uv.Y += vOffset;
        }
        for (int i = 2; i < n; i++)
        {
            var p = band[0]; var q = band[i-1]; var r = band[i];
            if (((p.Vert.Col | q.Vert.Col | r.Vert.Col) >> 24) == 0) continue;
            int start = list.VtxBuffer.Size;
            list.AddImageQuad(texture, p.Vert.Pos,q.Vert.Pos,r.Vert.Pos,r.Vert.Pos, p.Vert.Uv,q.Vert.Uv,r.Vert.Uv,r.Vert.Uv, tint);
            list.VtxBuffer[start] = p.Vert;
            list.VtxBuffer[start+1] = q.Vert;
            list.VtxBuffer[start+2] = r.Vert;
            list.VtxBuffer[start+3] = r.Vert;
            if (hasDepth) DepthCapture.RecordQuadInvW(list, start, p.InvW, q.InvW, r.InvW, r.InvW);
        }
    }

    private static int ClipU(ReadOnlySpan<BandVert> input, Span<BandVert> output, float edge, bool keepGreater)
    {
        int count = 0;
        var prev = input[^1];
        foreach (var current in input)
        {
            float from = prev.Vert.Uv.X - edge, to = current.Vert.Uv.X - edge;
            if (from * to < 0)
            {
                float t = from / (from - to);
                output[count++] = new(new ImDrawVert { Pos = Vector2.Lerp(prev.Vert.Pos, current.Vert.Pos, t),
                    Uv = new(edge, float.Lerp(prev.Vert.Uv.Y, current.Vert.Uv.Y, t)),
                    Col = (uint)MathF.Round(float.Lerp(prev.Vert.Col >> 24, current.Vert.Col >> 24, t)) << 24 },
                    float.Lerp(prev.InvW, current.InvW, t));
            }
            if (keepGreater ? to >= 0 : to <= 0) output[count++] = current;
            prev = current;
        }
        return count;
    }
    private static bool Outside(Vector3 a, Vector3 b, Vector3 c, Vector3 d) =>
        (a.X < -a.Z && b.X < -b.Z && c.X < -c.Z && d.X < -d.Z) ||
        (a.X > a.Z && b.X > b.Z && c.X > c.Z && d.X > d.Z) ||
        (a.Y < -a.Z && b.Y < -b.Z && c.Y < -c.Z && d.Y < -d.Z) ||
        (a.Y > a.Z && b.Y > b.Z && c.Y > c.Z && d.Y > d.Z);

    private static void DrawClipped(ImDrawListPtr list, in CameraFrame camera, ImTextureID texture,
                                    ReadOnlySpan<Vertex> cell, uint tint, bool ring, float edge, SweepDirection direction)
    {
        Span<Vertex> clipped = stackalloc Vertex[5];
        int count = ClipNear(cell, clipped);
        if (count < 3) return;
        var s0 = camera.Screen(clipped[0].Clip);
        if (!SafeScreen(camera, s0)) return;
        for (int i = 2; i < count; i++)
        {
            var prev = clipped[i - 1];
            var last = clipped[i];
            var s1 = camera.Screen(prev.Clip);
            var tip = camera.Screen(last.Clip);
            if (!SafeScreen(camera, s1) || !SafeScreen(camera, tip)) continue;
            DrawFaceQuad(list, texture, clipped[0], prev, last, last, s0, s1, tip, tip, tint, ring, edge, direction);
        }
    }

    private static void FeatherRing(ImDrawListPtr list, float a, float b, float c, float d)
    {
        ReadOnlySpan<float> weights = [a, b, c, d];
        ref var vertices = ref list.VtxBuffer;
        for (int i = 0; i < 4; i++)
        {
            int index = vertices.Size - 4 + i;
            var vertex = vertices[index];
            vertex.Col = ScaleAlpha(vertex.Col, weights[i]);
            vertices[index] = vertex;
        }
    }

    // A screen-space particle has one depth across its entire brush footprint.
    internal static bool ClipNear(Vector3 point) => point.Z >= Near;

    internal static int ClipNear(ReadOnlySpan<Vertex> cell, Span<Vertex> output)
    {
        int count = 0;
        var previous = cell[^1];
        foreach (var vertex in cell)
        {
            if ((previous.Clip.Z < Near && vertex.Clip.Z > Near) || (previous.Clip.Z > Near && vertex.Clip.Z < Near))
            {
                float t = (Near - previous.Clip.Z) / (vertex.Clip.Z - previous.Clip.Z);
                var clip = Vector3.Lerp(previous.Clip, vertex.Clip, t);
                clip.Z = Near;
                output[count++] = new(clip, Vector2.Lerp(previous.Uv, vertex.Uv, t), float.Lerp(previous.Ring, vertex.Ring, t));
            }
            if (ClipNear(vertex.Clip)) output[count++] = vertex;
            previous = vertex;
        }
        return count;
    }
}
