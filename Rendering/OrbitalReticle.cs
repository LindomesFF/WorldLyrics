using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

internal static class OrbitalReticle
{
    internal const int Dial = 384, Star = 96, Width = 2 * Dial + Star, Height = 3 * Dial;
    internal enum Tile { Open, Closure, Jewel }
    internal enum Layer { Etch, Body, Core }

    internal static (Vector2 Min, Vector2 Max) Region(Tile tile, Layer layer)
    {
        int x = (int)tile * Dial, y = (int)layer * Dial;
        int size = tile == Tile.Jewel ? Star : Dial;
        return (new((x + 0.5f) / Width, (y + 0.5f) / Height),
            new((x + size - 0.5f) / Width, (y + size - 0.5f) / Height));
    }

    internal static Pixels Make()
    {
        var rgba = new byte[Width * Height * 4];
        for (int y = 0; y < Dial; y++)
        for (int x = 0; x < Dial; x++)
        {
            float dx = x + 0.5f - Dial / 2, dy = y + 0.5f - Dial / 2;
            float r = MathF.Sqrt(dx * dx + dy * dy);
            if (r is < 142 or > 179) continue;
            float a = MathF.Atan2(dy, dx);
            float inner = Math.Abs(r - 161), outer = Math.Abs(r - 174);
            float gapInner = Gap(a, MathF.PI, 0.15f);
            float gapOuter = Gap(a, -2.62f, 0.66f);
            float tick = MathF.Round(a * 96 / MathF.Tau);
            float along = Math.Abs(a - tick * MathF.Tau / 96) * r;
            bool major = (int)tick % 8 == 0;
            float marks = Line(along, major ? 0.78f : 0.48f) * Line(Math.Abs(r - (major ? 152 : 156)), major ? 4.4f : 0.85f);
            float innerLine = Line(inner, 0.85f), outerLine = Line(outer, 0.62f);
            float pin = Line(Math.Abs(r - 174), 2.15f) * Line(Math.Abs(MathF.IEEERemainder(a + 0.73f, 2.14f)) * r, 1.50f);
            WriteRing(Tile.Open, 1 - gapInner, 1 - gapOuter, marks * (1 - gapInner), pin);
            WriteRing(Tile.Closure, gapInner, gapOuter, 0, 0);

            void WriteRing(Tile tile, float innerWeight, float outerWeight, float ticks, float glint)
            {
                float body = Math.Min(1f, 1.30f * Math.Max(ticks * 0.86f, Math.Max(innerLine * innerWeight, outerLine * outerWeight)));
                float etch = Math.Max(ticks * 0.75f, Math.Max(Line(inner, 1.85f) * innerWeight, Line(outer, 1.50f) * outerWeight));
                float light = Math.Max(glint, innerLine * innerWeight * (0.24f + 0.10f * MathF.Cos(a + 1)));
                Write(tile, Layer.Etch, x, y, Vector3.One, etch);
                var metal = inner < outer ? Vector3.One : new Vector3(0.66f, 0.80f, 1);
                Write(tile, Layer.Body, x, y, metal, body);
                Write(tile, Layer.Core, x, y, Vector3.One, light);
            }
        }
        for (int y = 0; y < Star; y++)
        for (int x = 0; x < Star; x++)
        {
            float dx = (x + 0.5f - Star / 2) / (Star / 2), dy = (y + 0.5f - Star / 2) / (Star / 2);
            float r = MathF.Sqrt(dx * dx + dy * dy);
            float facet = MathF.Pow(Math.Abs(dx) / 0.72f, 0.62f) + MathF.Pow(Math.Abs(dy) / 0.91f, 0.62f);
            float cut = Math.Clamp((1 - facet) * 23 + 0.5f, 0, 1);
            float value = (dx * dy > 0) == (Math.Abs(dx) > Math.Abs(dy)) ? 0.72f : 1;
            float halo = MathF.Exp(-12 * r * r) * Math.Clamp((1 - r) * 4, 0, 1);
            float bezel = Math.Clamp(1 - Math.Abs(r - 0.56f) * 50, 0, 1) * 0.4f;
            Write(Tile.Jewel, Layer.Etch, x, y, Vector3.One, Math.Clamp((1.09f - facet) * 16, 0, 1));
            Write(Tile.Jewel, Layer.Body, x, y, new(value), Math.Max(cut, bezel));
            Write(Tile.Jewel, Layer.Core, x, y, Vector3.One, Math.Max(halo * 0.5f, cut * value * value * value));
        }
        return new(Width, Height, new(Dial, Dial), rgba);

        void Write(Tile tile, Layer layer, int x, int y, Vector3 rgb, float alpha)
        {
            if (alpha <= 0) return;
            int i = 4 * (((int)layer * Dial + y) * Width + (int)tile * Dial + x);
            rgba[i] = Byte(rgb.X);
            rgba[i + 1] = Byte(rgb.Y);
            rgba[i + 2] = Byte(rgb.Z);
            rgba[i + 3] = Byte(alpha);
        }
    }

    private static byte Byte(float value) => (byte)Math.Clamp((int)(255 * value + 0.5f), 0, 255);
    private static float Line(float distance, float halfWidth) => Math.Clamp(halfWidth + 0.5f - distance, 0, 1);
    private static float Gap(float angle, float middle, float width) =>
        Math.Clamp((width - Math.Abs(MathF.IEEERemainder(angle - middle, MathF.Tau))) * 50 + 0.5f, 0, 1);

    internal static void Draw(ImDrawListPtr list, CameraFrame camera, ImTextureID atlas, CompanionBoard board,
        BoardOptions options, Vector3 center, Vector3 right, float radius, float alpha)
    {
        var state = board.Optics;
        var up = board.Up;
        float angle = board.DialAngle;
        var x = right * MathF.Cos(angle) + up * MathF.Sin(angle);
        var y = up * MathF.Cos(angle) - right * MathF.Sin(angle);
        if (options.LeftShoulder) x = -x;
        radius *= board.Breathing * state.ScalePulse;
        var jewel = center - x * (radius * 161 / (Dial / 2));
        DrawTile(Tile.Open, center, radius, alpha * options.RingOpacity);
        DrawTile(Tile.Closure, center, radius, alpha * options.RingOpacity * board.Closure);
        float starSize = radius * 0.145f;
        float jewelAlpha = alpha * 0.94f;
        DrawTile(Tile.Jewel, jewel, starSize, jewelAlpha);
        float speed = board.Velocity.Length();
        if (speed <= 0.18f) return;
        var trail = board.Velocity / speed * Math.Min(speed * 0.05f, radius * 0.16f);
        for (int i = 1; i <= 3; ++i)
            DrawTile(Tile.Jewel, jewel - trail * i, starSize * (0.19f - 0.035f * i),
                jewelAlpha * Math.Min(speed - 0.18f, 1) * (0.40f - 0.085f * i));

        void DrawTile(Tile tile, Vector3 point, float size, float opacity)
        {
            if (opacity < 0.003f) return;
            float etchAlpha = state.Mode == SideOrnament.VisualMode.PoorDim
                ? state.EtchAlpha
                : Math.Max(state.EtchAlpha, 0.72f);
            Paint(Layer.Etch, new Vector3(0.10f, 0.12f, 0.16f), etchAlpha);
            Paint(Layer.Body, tile == Tile.Jewel ? state.CoreColor : state.BodyColor, state.BodyAlpha);
            Paint(Layer.Core, state.CoreColor, state.CoreAlpha);

            void Paint(Layer layer, Vector3 color, float strength)
            {
                var (lo, hi) = Region(tile, layer);
                bool opal = state.Mode == SideOrnament.VisualMode.RainbowFlow && layer != Layer.Etch;
                int strips = opal && tile != Tile.Jewel ? 8 : 1;
                for (int i = 0; i < strips; i++)
                {
                    float top = (float)i / strips, bottom = (float)(i + 1) / strips;
                    var uv0 = new Vector2(lo.X, float.Lerp(lo.Y, hi.Y, top));
                    var uv1 = new Vector2(hi.X, float.Lerp(lo.Y, hi.Y, bottom));
                    int start = list.VtxBuffer.Size;
                    PerspectivePlane.DrawPlane(list, camera, atlas, point + y * (size * (1 - top - bottom)),
                        x * size, y * (size / strips), uv0, uv1, ImGui.ColorConvertFloat4ToU32(new(color, opacity * strength)));
                    if (!opal) continue;
                    for (int v = start; v < list.VtxBuffer.Size; v++)
                    {
                        var vertex = list.VtxBuffer[v];
                        float t = (vertex.Uv.Y - lo.Y) / (hi.Y - lo.Y);
                        var baseColor = tile == Tile.Jewel || layer == Layer.Core ? options.CoreColor : options.RingColor;
                        var hue = Vector3.Lerp(baseColor, SideOrnament.SampleOpalSpectrum(state.Phase + 0.85f * t), state.PulseWeight);
                        vertex.Col = ImGui.ColorConvertFloat4ToU32(new(hue, (vertex.Col >> 24) / 255f));
                        list.VtxBuffer[v] = vertex;
                    }
                }
            }
        }
    }
}
