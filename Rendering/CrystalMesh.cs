using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

internal sealed class CrystalMesh
{
    private const int MaxBlocks = 24;
    private readonly record struct Edge(Vector3 Top, Vector3 Seam, Vector3 Bottom, float U);
    private readonly record struct Block(Vector3 Center, Vector3 Velocity, Vector3 Axis, float Spin, float Delay);
    private readonly record struct Spark(Vector3 Start, Vector3 Velocity, float Radius, float Life);
    private readonly Edge[] edges = new Edge[PerspectivePlane.CurvedColumns + 1];
    private readonly Block[] blocks = new Block[MaxBlocks * 2];
    private readonly Spark[] sparks = new Spark[20];
    private int columns, across;
    private float split;
    private Vector3 vertical;
    private bool mirrored;
    internal int Count { get; private set; }

    // Curved blocks keep the intact face's tessellation. Adjacent blocks share the same edge.
    internal int FirstColumn(int block) => (block * columns + across / 2) / across;

    internal void Start(PlanePose pose, float halfWidth, float halfHeight, Vector3 contact, Vector3 velocity,
                        float strength, Random random, Vector3 up, float curvature, bool mirrorUv, float rowSplit = 0)
    {
        across = Math.Clamp((int)MathF.Round(halfWidth / halfHeight * 1.45f), 10, 14);
        split = rowSplit is > 0 and < 1 ? rowSplit : 0;
        Count = across * (split > 0 ? 2 : 1);
        columns = curvature == 0 ? across : PerspectivePlane.CurvedColumns;
        vertical = up;
        mirrored = mirrorUv;
        var surface = new RippleField { Size = new(2 * halfWidth, 2 * halfHeight), Curvature = curvature };
        for (int i = 0; i <= columns; i++)
        {
            float u = (float)i / columns;
            var middle = pose.Center + pose.Right * ((2*u - 1) * halfWidth) + pose.Normal * surface.Bend(u);
            edges[i] = new(middle + pose.Up * halfHeight, middle + pose.Up * ((1 - 2 * split) * halfHeight),
                           middle - pose.Up * halfHeight, mirrorUv ? 1-u : u);
        }

        Span<Vector3> centers = stackalloc Vector3[Count];
        Span<float> distances = stackalloc float[Count];
        float nearest = float.PositiveInfinity, farthest = 0;
        for (int i = 0; i < Count; i++)
        {
            int strip = i % across;
            var left = edges[FirstColumn(strip)];
            var right = edges[FirstColumn(strip+1)];
            centers[i] = (Top(left, i) + Bottom(left, i) + Top(right, i) + Bottom(right, i)) * 0.25f;
            distances[i] = Vector3.Distance(centers[i], contact);
            nearest = Math.Min(nearest, distances[i]);
            farthest = Math.Max(farthest, distances[i]);
        }

        var run = velocity - up * Vector3.Dot(velocity, up);
        run *= Math.Min(1, 12 / Math.Max(0.01f, run.Length()));
        float Signed() => random.NextSingle() * 2 - 1;
        for (int i = 0; i < Count; i++)
        {
            var center = centers[i];
            float travel = (distances[i] - nearest) / Math.Max(0.00001f, farthest - nearest);
            float impact = (1 - travel) * (1 - travel);
            var radial = (center - contact) / Math.Max(0.001f, distances[i]);
            var impulse = run * (0.035f + 0.46f * impact)
                        + radial * (0.28f + 2.3f * impact)
                        + up * (0.16f + 1.30f * impact)
                        + pose.Normal * (Signed() * (0.14f + 0.42f * impact));
            var axis = Vector3.Normalize(pose.Right * Signed() + pose.Up * (0.25f + random.NextSingle()) + pose.Normal * Signed());
            float spin = (0.75f + 8.5f * impact) * (0.9f + 0.2f * random.NextSingle());
            blocks[i] = new(center, impulse * strength, axis, (Signed() < 0 ? -spin : spin) * MathF.Sqrt(strength), 0.10f * travel);
        }

        float spread = Math.Min(0.06f, 0.25f * halfHeight);
        for (int i = 0; i < sparks.Length; i++)
        {
            var offset = pose.Right * Signed() + pose.Up * Signed();
            var drift = offset * (0.8f + random.NextSingle()) + pose.Normal * Signed() + up * 0.65f + run * 0.14f;
            sparks[i] = new(contact + spread * offset, drift * strength, 0.23f + 0.18f * random.NextSingle(),
                            0.25f + 0.23f * random.NextSingle());
        }
    }

    private Vector3 Top(Edge edge, int block) => block < across ? edge.Top : edge.Seam;
    private Vector3 Bottom(Edge edge, int block) => split > 0 && block < across ? edge.Seam : edge.Bottom;

    internal void Sample(int index, float age, in CameraFrame camera, Span<PerspectivePlane.Vertex> quad, int cell = 0)
    {
        var block = blocks[index];
        float t = Math.Max(0, age - block.Delay);
        var rotation = Quaternion.CreateFromAxisAngle(block.Axis, block.Spin * t);
        var center = block.Center + block.Velocity * t - vertical * (2.8f * t * t);
        Vector3 Move(Vector3 point) => t == 0 ? point : center + Vector3.Transform(point - block.Center, rotation);

        int column = FirstColumn(index % across) + cell;
        var left = edges[mirrored ? column+1 : column];
        var right = edges[mirrored ? column : column+1];
        float topV = index < across ? 0 : split * TextRaster.FaceUvMax.Y;
        float bottomV = split > 0 && index < across ? split * TextRaster.FaceUvMax.Y : TextRaster.FaceUvMax.Y;
        quad[0] = new(camera.Clip(Move(Top(left, index))), new(left.U, topV));
        quad[1] = new(camera.Clip(Move(Top(right, index))), new(right.U, topV));
        quad[2] = new(camera.Clip(Move(Bottom(right, index))), new(right.U, bottomV));
        quad[3] = new(camera.Clip(Move(Bottom(left, index))), new(left.U, bottomV));
    }

    private static float Fade(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return 1 - t*t*(3 - 2*t);
    }

    internal void Draw(ImDrawListPtr list, in CameraFrame camera, ImTextureID texture, float age, float opacity, in ParticleBrush brush)
    {
        if (!float.IsFinite(age) || age < 0 || age >= ShatterEffect.Lifetime) return;
        Span<PerspectivePlane.Vertex> quad = stackalloc PerspectivePlane.Vertex[4];
        Span<PerspectivePlane.Vertex> clipped = stackalloc PerspectivePlane.Vertex[6];
        Span<Vector2> screen = stackalloc Vector2[6];
        for (int i = 0; i < Count; i++)
        {
            float fadeStart = 0.45f + blocks[i].Delay;
            float fade = Fade((age - fadeStart) / (ShatterEffect.Lifetime - fadeStart));
            int strip = i % across;
            int cells = FirstColumn(strip+1) - FirstColumn(strip);
            for (int cell = 0; cell < cells; cell++)
            {
                Sample(i, age, camera, quad, cell);
                int count = PerspectivePlane.ClipNear(quad, clipped);
                if (count < 3) continue;
                float depth = 0;
                bool safe = true;
                for (int j = 0; j < count; j++)
                {
                    screen[j] = camera.Screen(clipped[j].Clip);
                    safe &= PerspectivePlane.SafeScreen(camera, screen[j]);
                    depth += clipped[j].Clip.Z;
                }
                if (!safe) continue;
                uint tint = PerspectivePlane.ScaleAlpha(0xFFFFFFFF, opacity * fade * PerspectivePlane.LensFade(depth / count));
                if (tint == 0) continue;
                if (count == 4)
                {
                    int start = list.VtxBuffer.Size;
                    list.AddImageQuad(texture, screen[0], screen[1], screen[2], screen[3],
                        clipped[0].Uv, clipped[1].Uv, clipped[2].Uv, clipped[3].Uv, tint);
                    DepthCapture.RecordQuad(list, start, clipped[0].Clip.Z, clipped[1].Clip.Z, clipped[2].Clip.Z, clipped[3].Clip.Z);
                }
                else
                    for (int j = 2; j < count; j++)
                    {
                        int start = list.VtxBuffer.Size;
                        list.AddImageQuad(texture, screen[0], screen[j-1], screen[j], screen[j],
                            clipped[0].Uv, clipped[j-1].Uv, clipped[j].Uv, clipped[j].Uv, tint);
                        DepthCapture.RecordQuad(list, start, clipped[0].Clip.Z, clipped[j-1].Clip.Z, clipped[j].Clip.Z, clipped[j].Clip.Z);
                    }
            }
        }

        foreach (ref readonly var spark in sparks.AsSpan())
        {
            if (age >= spark.Life) continue;
            var clip = camera.Clip(spark.Start + spark.Velocity * age - vertical * (2.2f * age * age));
            if (!PerspectivePlane.ClipNear(clip)) continue;
            float alpha = 0.58f * opacity * Fade(age / spark.Life) * PerspectivePlane.LensFade(clip.Z);
            if (alpha < 1f / 255) continue;
            var point = camera.Screen(clip);
            float radius = ParticleBrush.BaseRadius(clip.Z, camera.HalfSize.Y) * spark.Radius;
            // Include the brush halo and anti-alias fringe in the screen guard.
            var extent = new Vector2(3.2f * radius * brush.Scale + 2);
            if (PerspectivePlane.SafeScreen(camera, point - extent) && PerspectivePlane.SafeScreen(camera, point + extent))
            {
                int start = list.VtxBuffer.Size;
                brush.Draw(list, point, radius, alpha);
                DepthCapture.RecordUniform(list, start, clip.Z);
            }
        }
    }
}
