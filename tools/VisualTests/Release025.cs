using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using WorldLyrics;
using WorldLyrics.Rendering;

internal static class Release025
{
    private static readonly PlanePose Face = new(new(0, 0, -8), Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
    private static readonly CameraFrame Camera = Release022.Camera(Vector3.Zero);
    private static readonly Vector3 RunVelocity = new(0, 0, 8);

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    internal static void Run(ImDrawListPtr list)
    {
        var config = new Configuration();
        foreach (var (mode, text) in new[] {
            (WorldAnchorMode.World, "字幕留在生成时的原地，走开后会甩在身后，回头穿过去可触发碰撞。"),
            (WorldAnchorMode.Elastic, "字幕会带一点轻柔弹性跟着角色一起移动，不会走丢。"),
            (WorldAnchorMode.Stage, "锁定一个地面点位后，无论人走到哪，新字幕都只围绕该点位生成（切图自动清除）。") })
        {
            config.WorldAnchor = mode;
            config.Placement = SpawnMode.CameraFront;
            Check(SettingsUi.AnchorHint(config) == text, "selected anchor hint");
            foreach (var trail in new[] { SpawnMode.TrailPath, SpawnMode.WakeTrail })
            {
                config.Placement = trail;
                Check(SettingsUi.AnchorHint(config) == "路侧广告牌固定在世界坐标，走过后仍留在原地。", "forced roadside world anchor hint");
            }
        }
        Check((int)InteractionMode.Crystal == 3, "legacy collision wire value");
        Console.WriteLine("PASS  Selected anchor hint, roadside world anchor and Crystal = 3");

        Layout();
        Propagation();
        DrawGeometry(list);
    }

    private static void Layout()
    {
        var mesh = new CrystalMesh();
        Span<PerspectivePlane.Vertex> quad = stackalloc PerspectivePlane.Vertex[4];
        foreach (var (ratio, count) in new[] { (2f,10), (7.5f,11), (8f,12), (9f,13), (39f,14) })
        foreach (float curvature in new[] { -0.8f, 0, 0.65f })
        foreach (bool mirror in new[] { false, true })
        {
            const float halfHeight = 0.5f;
            float halfWidth = ratio * halfHeight;
            mesh.Start(Face,halfWidth,halfHeight,Face.Center,RunVelocity,1,new Random(42),Face.Up,curvature,mirror);
            Check(mesh.Count == count, "adaptive block count " + ratio);
            var surface = new RippleField { Size = new(ratio,1), Curvature = curvature };
            int columns = curvature == 0 ? count : PerspectivePlane.CurvedColumns;
            PerspectivePlane.Vertex? previousTop = null, previousBottom = null;
            int seen = 0;
            for (int i = 0; i < count; i++)
            {
                int cells = mesh.FirstColumn(i+1) - mesh.FirstColumn(i);
                Check(cells >= 1, "non-empty rigid block");
                for (int cell = 0; cell < cells; cell++, seen++)
                {
                    mesh.Sample(i,0,Camera,quad,cell);
                    int left = mirror ? 1 : 0, right = 1-left;
                    Check(previousTop == null || (previousTop == quad[left] && previousBottom == quad[3-left]), "shared full-height seam");
                    previousTop = quad[right];
                    previousBottom = quad[3-right];
                    for (int j = 0; j < 4; j++)
                    {
                        bool isLeft = j == left || j == 3-left;
                        float u = (float)(seen + (isLeft ? 0 : 1)) / columns;
                        bool top = j < 2;
                        var world = Face.Center + Face.Right*((2*u-1)*halfWidth) + Face.Normal*surface.Bend(u)
                                    + Face.Up*(top ? halfHeight : -halfHeight);
                        Check(quad[j].Clip == Camera.Clip(world) &&
                              quad[j].Uv == new Vector2(mirror ? 1-u : u, top ? 0 : 0.5f), "intact curved face and mirrored atlas UV");
                    }
                }
            }
            Check(seen == columns, "complete face including both outer ends");
        }
        Console.WriteLine("PASS  10-14 adaptive full-height blocks, exact shared seams, signed curvature and backface UVs");
    }

    private static void Propagation()
    {
        const int hit = 3, count = 14;
        var mesh = new CrystalMesh();
        var contact = Face.Center + (13f * ((hit + 0.5f) / count - 0.5f)) * Face.Right;
        mesh.Start(Face,6.5f,0.5f,contact,RunVelocity,1,new Random(753),Face.Up,0,false);
        Check(mesh.Count == count, "impact chain spans all 14 blocks");
        Span<PerspectivePlane.Vertex> rest = stackalloc PerspectivePlane.Vertex[4];
        Span<PerspectivePlane.Vertex> moving = stackalloc PerspectivePlane.Vertex[4];
        Vector3 pushAtHit = default, pushAtEdge = default;
        float spinAtHit = 0, spinAtEdge = 0;
        for (int i = 0; i < mesh.Count; i++)
        {
            float delay = 0.1f * Math.Abs(i - hit) / (count - 1 - hit);
            mesh.Sample(i,0,Camera,rest);
            mesh.Sample(i,Math.Max(0,delay-0.0001f),Camera,moving);
            Check(rest.SequenceEqual(moving), "stationary before wave arrives at " + i);
            mesh.Sample(i,delay+0.0001f,Camera,moving);
            Check(!rest.SequenceEqual(moving), "wave arrival at " + i);
            mesh.Sample(i,delay+0.1f,Camera,moving);
            var displacement = (moving[0].Clip + moving[2].Clip - rest[0].Clip - rest[2].Clip) * 0.5f;
            var tilt = ((moving[0].Clip-moving[3].Clip) - (rest[0].Clip-rest[3].Clip)).Length();
            if (i == hit) { pushAtHit = displacement; spinAtHit = tilt; }
            if (i == count - 1) { pushAtEdge = displacement; spinAtEdge = tilt; }
            if (Math.Abs(i - hit) == 1)
                Check(Math.Sign(displacement.X) == Math.Sign(i - hit), "radial motion on both sides");
        }
        Check(pushAtHit.Z < 4*pushAtEdge.Z && pushAtHit.Y > pushAtEdge.Y && spinAtHit > 2*spinAtEdge,
            "stronger running impulse, lift and tumble near contact");
        Console.WriteLine("PASS  Off-centre 0-100 ms impact chain, radial separation, stronger lift, forward push and spin at contact");
    }

    private static void DrawGeometry(ImDrawListPtr list)
    {
        var mesh = new CrystalMesh();
        var texture = DispatchProxy.Create<IDalamudTextureWrap,Release023.Wrap>();
        // A red textured brush emits one identifiable image quad per spark.
        var brush = new ParticleBrush(ParticleShape.CustomPng,Vector3.UnitX,Vector3.UnitX,1,texture);
        var atlas = new ImTextureID(11UL);
        void Start(PlanePose pose, int seed = 431) =>
            mesh.Start(pose,4,0.4f,pose.Center,RunVelocity,1,new Random(seed),Face.Up,0,false);
        ImDrawVert[] Draw(float age)
        {
            int start = list.VtxBuffer.Size;
            mesh.Draw(list,Camera,atlas,age,1,brush);
            var result = Enumerable.Range(start,list.VtxBuffer.Size-start).Select(i => list.VtxBuffer[i]).ToArray();
            Check(result.All(v => PerspectivePlane.SafeScreen(Camera,v.Pos) && float.IsFinite(v.Uv.LengthSquared())), "safe ImGui submission");
            return result;
        }
        static bool Spark(ImDrawVert v) => (v.Col & 0x00FFFFFFu) == 0x000000FFu;
        static bool Same(ImDrawVert[] a, ImDrawVert[] b) => a.Length == b.Length &&
            a.Zip(b).All(p => p.First.Pos == p.Second.Pos && p.First.Uv == p.Second.Uv && p.First.Col == p.Second.Col);

        Start(Face);
        var first = Draw(0);
        var glyphs = first.Where(v => !Spark(v)).ToArray();
        var sparks = first.Where(Spark).ToArray();
        Check(glyphs.Length == mesh.Count*4 && glyphs.Chunk(4).All(q => q.All(v => v.Col == uint.MaxValue) &&
              q[0].Uv.Y == 0 && q[1].Uv.Y == 0 && q[2].Uv.Y == 0.5f && q[3].Uv.Y == 0.5f &&
              q[1].Uv.X > q[0].Uv.X), "exactly one textured quad per flat block, no outline geometry");
        var contact = Camera.Screen(Camera.Clip(Face.Center));
        Check(sparks.Length == 20*4 && sparks.All(v => Vector2.Distance(v.Pos,contact) < 12), "twenty brush sparks localized at contact");
        var active = Draw(0.18f);
        Check(active.Any(Spark) && !Same(first,active) && !Draw(0.5f).Any(Spark), "brief animated sparks");
        Start(Face);
        Check(Same(active,Draw(0.18f)), "same seed recreates glyph and brush geometry");
        Start(Face,432);
        var other = Draw(0.18f);
        Check(!Same(other.Where(Spark).ToArray(),active.Where(Spark).ToArray()) &&
              !Same(other.Where(v=>!Spark(v)).ToArray(),active.Where(v=>!Spark(v)).ToArray()), "seed affects both paths");
        var fading = Draw(1.1f);
        Check(fading.Length > 0 && fading.All(v => v.Col>>24 is > 0 and < 255) && Draw(ShatterEffect.Lifetime).Length == 0,
            "glyph fade and expiry");

        Start(Face with { Center = new(0,0,-2) });
        var near = Draw(0);
        uint ExpectedAlpha(float factor) => (uint)MathF.Round(255 * factor * PerspectivePlane.LensFade(2));
        Check(near.Length == first.Length && near.All(v => Math.Abs((long)(v.Col>>24) - ExpectedAlpha(Spark(v) ? 0.58f : 1)) <= 1),
            "lens fade attenuates both textures");
        Start(Face with { Center = new(0,0,-1) });
        Check(Draw(0).Length == 0, "all glyphs and sparks behind near plane");
        Start(Face with { Center = new(1000,0,-8) });
        Check(Draw(0).Length == 0, "all glyphs and sparks outside safe bounds");
        var right = Vector3.Normalize(new Vector3(1,0,0.75f));
        // Cut three quarters into the first block right of centre so the clipped face survives lens fade.
        float cutDepth = PerspectivePlane.Near + 0.75f * (8f / mesh.Count) * right.Z;
        Start(new(new(0,0,-cutDepth),right,Face.Up,Vector3.Cross(right,Face.Up)));
        var cut = Draw(0).Where(v => !Spark(v)).ToArray();
        float cutU = 0.5f + 0.75f / mesh.Count;
        Check(cut.Any(v => Math.Abs(v.Uv.X - cutU) < 1e-5f),
            "actual near-clipped edge has interpolated atlas UVs");
        Console.WriteLine("PASS  Borderless ImGui draw geometry, 20 seeded brush sparks, interpolated near cuts, SafeScreen, LensFade and fade-out");
    }
}
