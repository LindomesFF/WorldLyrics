using System.Drawing;
using System.Drawing.Drawing2D;

namespace WorldLyrics.Rendering;

internal static class PatternRaster
{
    // The painted motif spans one em. Transparent margins accommodate the same outline, shadow and glow as lyrics.
    private const int Body = 96, Pad = 32, Side = Body + 2 * Pad;

    internal static Pixels Make(ParticleShape shape, ParticleCatalog.Image? image, Ink ink, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var alpha = new byte[Side * Side];
        byte[]? rgb = null;
        if (shape == ParticleShape.CustomPng && image != null)
        {
            rgb = new byte[alpha.Length * 3];
            float scale = (float)Body / Math.Max(image.Width, image.Height);
            int width = Math.Max(1, (int)MathF.Round(image.Width * scale));
            int height = Math.Max(1, (int)MathF.Round(image.Height * scale));
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int src = (y * image.Height / height * image.Width + x * image.Width / width) * 4;
                int dst = ((Side - height) / 2 + y) * Side + (Side - width) / 2 + x;
                alpha[dst] = image.Pixels[src + 3];
                image.Pixels.AsSpan(src, 3).CopyTo(rgb.AsSpan(dst * 3, 3));
            }
        }
        else
        {
            using var bitmap = new Bitmap(Side, Side);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TranslateTransform(Side / 2f, Side / 2f);
                g.ScaleTransform(Body / 2f, Body / 2f);
                DrawShape(g, shape);
            }
            for (int y = Pad-1; y <= Side-Pad; y++)
            for (int x = Pad-1; x <= Side-Pad; x++)
                alpha[y * Side + x] = bitmap.GetPixel(x,y).A;
        }
        float units = (float)TextRaster.Em / Body;
        var bounds = new RectangleF(Pad * units, Pad * units, TextRaster.Em, TextRaster.Em);
        var layout = new GlyphLayout(Side, Side, new Vector2(Side * units), bounds, new(alpha, bounds), null);
        return TextRaster.Paint(layout, ink, token, rgb, pattern: true);
    }

    private static void DrawSparkle(Graphics g, float cx, float cy, float rx, float ry, float pinch)
    {
        float x = rx * pinch, y = ry * pinch;
        using var path = new GraphicsPath();
        path.AddBezier(cx, cy-ry, cx+x, cy-y, cx+x, cy-y, cx+rx, cy);
        path.AddBezier(cx+rx, cy, cx+x, cy+y, cx+x, cy+y, cx, cy+ry);
        path.AddBezier(cx, cy+ry, cx-x, cy+y, cx-x, cy+y, cx-rx, cy);
        path.AddBezier(cx-rx, cy, cx-x, cy-y, cx-x, cy-y, cx, cy-ry);
        path.CloseFigure();
        g.FillPath(Brushes.White, path);
    }

    private static void FillTiltedEllipse(Graphics g, float cx, float cy, float rx, float ry, float deg)
    {
        var state = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(deg);
        g.FillEllipse(Brushes.White, -rx, -ry, 2*rx, 2*ry);
        g.Restore(state);
    }

    private static void DrawShape(Graphics g, ParticleShape shape)
    {
        var white = Brushes.White;
        switch (shape)
        {
            case ParticleShape.Diamond:
            {
                PointF[] outer = [new(0,-0.94f), new(0.56f,0), new(0,0.94f), new(-0.56f,0)];
                PointF[] inner = [new(0,-0.52f), new(0.31f,0), new(0,0.52f), new(-0.31f,0)];
                using var pen = new Pen(Color.White, 0.065f) { LineJoin = LineJoin.Miter };
                g.DrawPolygon(pen, outer);
                g.FillPolygon(white, inner);
                break;
            }
            case ParticleShape.Filament:
            {
                using var tail = new GraphicsPath();
                tail.AddBezier(-0.46f,0.44f, -0.14f,0.04f, 0.26f,-0.38f, 0.84f,-0.86f);
                tail.AddBezier(0.84f,-0.86f, 0.32f,-0.26f, -0.04f,0.18f, -0.34f,0.56f);
                tail.CloseFigure();
                using var fade = new LinearGradientBrush(new PointF(-0.42f,0.48f), new PointF(0.86f,-0.86f),
                    Color.FromArgb(250, Color.White), Color.FromArgb(30, Color.White));
                g.FillPath(fade, tail);
                DrawSparkle(g, -0.44f, 0.48f, 0.34f, 0.36f, 0.17f);
                break;
            }
            case ParticleShape.Shard:
                g.FillEllipse(white, -0.78f, -0.78f, 1.56f, 1.56f);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.FillEllipse(Brushes.Transparent, -0.34f, -0.96f, 1.48f, 1.48f);
                g.CompositingMode = CompositingMode.SourceOver;
                break;
            case ParticleShape.Star:
                DrawSparkle(g, 0, 0, 0.86f, 0.96f, 0.14f);
                break;
            case ParticleShape.Halo:
            {
                using var heart = new GraphicsPath();
                heart.AddBezier(0,-0.42f, 0.18f,-0.84f, 0.84f,-0.84f, 0.84f,-0.22f);
                heart.AddBezier(0.84f,-0.22f, 0.84f,0.24f, 0.36f,0.56f, 0,0.86f);
                heart.AddBezier(0,0.86f, -0.36f,0.56f, -0.84f,0.24f, -0.84f,-0.22f);
                heart.AddBezier(-0.84f,-0.22f, -0.84f,-0.84f, -0.18f,-0.84f, 0,-0.42f);
                heart.CloseFigure();
                g.FillPath(white, heart);
                break;
            }
            case ParticleShape.Paw:
            {
                using var pad = new GraphicsPath();
                pad.AddBezier(0,-0.06f, 0.24f,-0.06f, 0.52f,0.26f, 0.48f,0.56f);
                pad.AddBezier(0.48f,0.56f, 0.44f,0.80f, 0.16f,0.78f, 0,0.67f);
                pad.AddBezier(0,0.67f, -0.16f,0.78f, -0.44f,0.80f, -0.48f,0.56f);
                pad.AddBezier(-0.48f,0.56f, -0.52f,0.26f, -0.24f,-0.06f, 0,-0.06f);
                pad.CloseFigure();
                g.FillPath(white, pad);
                FillTiltedEllipse(g, -0.60f, -0.14f, 0.145f, 0.23f, -26);
                FillTiltedEllipse(g, -0.22f, -0.50f, 0.155f, 0.25f, -9);
                FillTiltedEllipse(g, 0.22f, -0.50f, 0.155f, 0.25f, 9);
                FillTiltedEllipse(g, 0.60f, -0.14f, 0.145f, 0.23f, 26);
                break;
            }
            case ParticleShape.Note:
            {
                FillTiltedEllipse(g, -0.46f, 0.58f, 0.24f, 0.175f, -22);
                FillTiltedEllipse(g, 0.34f, 0.40f, 0.24f, 0.175f, -22);
                using var stem = new Pen(Color.White, 0.085f);
                g.DrawLine(stem, -0.25f, 0.52f, -0.25f, -0.52f);
                g.DrawLine(stem, 0.55f, 0.34f, 0.55f, -0.72f);
                PointF[] beam = [new(-0.292f,-0.58f), new(0.592f,-0.78f), new(0.592f,-0.59f), new(-0.292f,-0.39f)];
                g.FillPolygon(white, beam);
                break;
            }
            case ParticleShape.Bubble:
            {
                using var ring = new Pen(Color.White, 0.062f);
                using var highlight = new Pen(Color.White, 0.085f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var reflection = new Pen(Color.FromArgb(135, Color.White), 0.048f);
                g.DrawEllipse(ring, -0.84f, -0.84f, 1.68f, 1.68f);
                g.DrawArc(highlight, -0.58f, -0.58f, 1.16f, 1.16f, 200, 54);
                g.DrawArc(reflection, -0.64f, -0.64f, 1.28f, 1.28f, 26, 44);
                g.FillEllipse(white, -0.56f, 0.11f, 0.13f, 0.13f);
                break;
            }
            case ParticleShape.Snowflake:
            {
                using var hub = new Pen(Color.White, 0.052f);
                using var spoke = new Pen(Color.White, 0.056f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var branch = new Pen(Color.White, 0.046f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                var hex = new PointF[6];
                for (int i = 0; i < hex.Length; i++)
                {
                    var (sin, cos) = MathF.SinCos(i * MathF.Tau / 6);
                    hex[i] = new(0.22f * cos, 0.22f * sin);
                }
                g.DrawPolygon(hub, hex);
                var state = g.Save();
                for (int i = 0; i < 6; i++)
                {
                    g.DrawLine(spoke, 0.22f, 0, 0.90f, 0);
                    g.DrawLine(branch, 0.44f, 0, 0.64f, -0.20f);
                    g.DrawLine(branch, 0.44f, 0, 0.64f, 0.20f);
                    g.DrawLine(branch, 0.68f, 0, 0.82f, -0.14f);
                    g.DrawLine(branch, 0.68f, 0, 0.82f, 0.14f);
                    g.RotateTransform(60);
                }
                g.Restore(state);
                break;
            }
            case ParticleShape.Lightning:
            {
                PointF[] bolt = [new(0.16f,-0.94f), new(-0.52f,0.06f), new(-0.04f,0.06f),
                                 new(-0.22f,0.94f), new(0.54f,-0.10f), new(0.04f,-0.10f)];
                g.FillPolygon(white, bolt);
                break;
            }
            case ParticleShape.Clover:
            {
                using var leaf = new GraphicsPath();
                leaf.AddBezier(0,-0.06f, 0.38f,-0.26f, 0.46f,-0.82f, 0.16f,-0.90f);
                leaf.AddBezier(0.16f,-0.90f, 0.04f,-0.92f, 0.01f,-0.80f, 0,-0.71f);
                leaf.AddBezier(0,-0.71f, -0.01f,-0.80f, -0.04f,-0.92f, -0.16f,-0.90f);
                leaf.AddBezier(-0.16f,-0.90f, -0.46f,-0.82f, -0.38f,-0.26f, 0,-0.06f);
                leaf.CloseFigure();
                for (int i = 0; i < 4; i++)
                {
                    var state = g.Save();
                    g.RotateTransform(i * 90 + 45);
                    g.FillPath(white, leaf);
                    g.Restore(state);
                }
                break;
            }
            default:
            {
                using var disk = new GraphicsPath();
                disk.AddEllipse(-0.84f, -0.84f, 1.68f, 1.68f);
                using var light = new PathGradientBrush(disk)
                {
                    InterpolationColors = new ColorBlend
                    {
                        Positions = [0, 0.35f, 0.65f, 0.85f, 1],
                        Colors = [Color.FromArgb(0, Color.White), Color.FromArgb(26, Color.White),
                                  Color.FromArgb(120, Color.White), Color.FromArgb(235, Color.White), Color.White],
                    }
                };
                g.FillPath(light, disk);
                g.FillEllipse(white, -0.30f, -0.30f, 0.60f, 0.60f);
                break;
            }
        }
    }
}
