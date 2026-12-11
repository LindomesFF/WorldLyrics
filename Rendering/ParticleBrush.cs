using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;

namespace WorldLyrics.Rendering;

internal readonly record struct ParticleBrush(ParticleShape Shape, Vector3 Color, Vector3 Halo, float Scale,
                                              IDalamudTextureWrap? Texture)
{
    internal static ParticleBrush Resolve(DynamicStyle style, Ink ink, ParticleCatalog? catalog)
    {
        var shape = style.Shape;
        var name = style.ParticleTexture;
        var texture = shape == ParticleShape.CustomPng && !string.IsNullOrEmpty(name) ? catalog?.Get(name) : null;
        if ((uint)shape > (uint)ParticleShape.Clover || (shape == ParticleShape.CustomPng && texture == null))
            shape = ParticleShape.SoftDot;
        return new(shape, style.FollowGlow ? ink.Face : style.ParticleColor,
                   style.FollowGlow ? ink.Halo : style.ParticleColor, style.ParticleSize, texture);
    }

    // Three pixels at 14 m on a 1080p viewport, with a readable floor for distant planes.
    internal static float BaseRadius(float depth, float halfHeight) =>
        Math.Clamp(42f / depth, 1.65f, 6.5f) * Math.Clamp(halfHeight / 540f, 0.75f, 2);

    internal void Draw(ImDrawListPtr list, Vector2 screen, float radius, float alpha) =>
        DrawShape(list, screen, radius, alpha, Shape, Texture);

    private void DrawShape(ImDrawListPtr list, Vector2 screen, float radius, float alpha, ParticleShape shape, IDalamudTextureWrap? texture)
    {
        if (alpha < 1f / 255) return;
        float r = radius * Scale;
        uint tint = ImGui.ColorConvertFloat4ToU32(new Vector4(Color, alpha));
        if (texture != null)
        {
            var size = new Vector2(texture.Width, texture.Height);
            var half = size * (2*r / Math.Max(texture.Width, texture.Height));
            list.AddImage(texture.Handle, screen-half, screen+half, Vector2.Zero, Vector2.One, tint);
            return;
        }
        if (shape != ParticleShape.SoftDot)
        {
            list.AddCircleFilled(screen, r * 3.1f, ImGui.ColorConvertFloat4ToU32(new Vector4(Halo, alpha * 0.09f)), 12);
            list.AddCircleFilled(screen, r * 2.1f, ImGui.ColorConvertFloat4ToU32(new Vector4(Halo, alpha * 0.16f)), 12);
        }
        Vector2 At(float x, float y) => screen + new Vector2(x, y) * r;
        switch (shape)
        {
            case ParticleShape.Diamond:
                list.AddQuad(At(0,-2.35f), At(1.4f,0), At(0,2.35f), At(-1.4f,0), tint, Math.Max(0.65f, 0.20f*r));
                list.AddQuadFilled(At(0,-1.22f), At(0.73f,0), At(0,1.22f), At(-0.73f,0), tint);
                break;
            case ParticleShape.Filament:
            {
                var head = At(-1.05f,1.08f);
                var tip = At(2.06f,-2.12f);
                for (int i = 0; i < 4; i++)
                {
                    float t = i / 4f;
                    list.AddLine(Vector2.Lerp(head,tip,t), Vector2.Lerp(head,tip,(i+1)/4f),
                        PerspectivePlane.ScaleAlpha(tint, 0.9f - 0.82f*t), Math.Max(0.55f, (0.52f - 0.40f*t)*r));
                }
                DrawSparkle(list, head, 1.03f*r, 0.22f*r, tint);
                break;
            }
            case ParticleShape.Shard:
            {
                // Follow the lit rim from the lower-right horn to the upper-left horn.
                const int segments = 6;
                var last = At(1.52f,1.23f);
                for (int i = 1; i <= segments; i++)
                {
                    float t = (float)i / segments;
                    float angle = (39f + 224.4f*t) * (MathF.PI / 180f);
                    var (sin, cos) = MathF.SinCos(angle);
                    float radiusAt = 1.95f - 0.54f * MathF.Sin(MathF.PI*t);
                    var next = At(cos * radiusAt, sin * radiusAt);
                    float width = 1.15f * r * MathF.Sin(MathF.PI * (i-0.5f) / segments);
                    list.AddLine(last, next, tint, Math.Max(0.55f, width));
                    last = next;
                }
                break;
            }
            case ParticleShape.Star:
                DrawSparkle(list, screen, 2.4f*r, 0.32f*r, tint);
                break;
            case ParticleShape.Halo:
                list.AddCircleFilled(At(-0.86f,-0.62f), 1.05f*r, tint, 12);
                list.AddCircleFilled(At(0.86f,-0.62f), 1.05f*r, tint, 12);
                list.AddTriangleFilled(At(-1.76f,-0.12f), At(1.76f,-0.12f), At(0,2.13f), tint);
                break;
            case ParticleShape.Paw:
                for (int i = 0; i < 12; i++)
                {
                    var (sin, cos) = MathF.SinCos(i * MathF.Tau / 12);
                    list.PathLineTo(At(1.23f*cos, 0.84f + 0.96f*sin));
                }
                list.PathFillConvex(tint);
                list.AddCircleFilled(At(-1.5f,-0.40f), 0.47f*r, tint, 10);
                list.AddCircleFilled(At(-0.55f,-1.32f), 0.51f*r, tint, 10);
                list.AddCircleFilled(At(0.55f,-1.32f), 0.51f*r, tint, 10);
                list.AddCircleFilled(At(1.5f,-0.40f), 0.47f*r, tint, 10);
                break;
            case ParticleShape.Note:
                list.AddCircleFilled(At(-1.15f,1.38f), 0.61f*r, tint, 12);
                list.AddCircleFilled(At(0.84f,0.96f), 0.61f*r, tint, 12);
                float stem = Math.Max(0.70f, 0.28f*r);
                list.AddLine(At(-0.66f,1.35f), At(-0.66f,-1.32f), tint, stem);
                list.AddLine(At(1.34f,0.93f), At(1.34f,-1.82f), tint, stem);
                list.AddQuadFilled(At(-0.79f,-1.45f), At(1.47f,-2.0f), At(1.47f,-1.43f), At(-0.79f,-0.88f), tint);
                break;
            case ParticleShape.Bubble:
                list.AddCircle(screen, 2.05f*r, tint, 20, Math.Max(0.65f, 0.18f*r));
                list.PathArcTo(screen, 1.38f*r, 200f*MathF.PI/180, 254f*MathF.PI/180, 4);
                list.PathStroke(tint, ImDrawFlags.None, Math.Max(0.75f, 0.26f*r));
                break;
            case ParticleShape.Snowflake:
                list.AddNgon(screen, 0.55f*r, tint, 6, Math.Max(0.6f, 0.13f*r));
                for (int arm = 0; arm < 6; arm++)
                {
                    var (sin, cos) = MathF.SinCos(arm * MathF.Tau / 6);
                    var axis = new Vector2(cos, sin) * r;
                    var side = new Vector2(-axis.Y, axis.X);
                    list.AddLine(screen + 0.55f*axis, screen + 2.25f*axis, tint, Math.Max(0.65f, 0.15f*r));
                    float stroke = Math.Max(0.55f, 0.12f*r);
                    list.AddLine(screen + 1.1f*axis, screen + 1.6f*axis - 0.50f*side, tint, stroke);
                    list.AddLine(screen + 1.1f*axis, screen + 1.6f*axis + 0.50f*side, tint, stroke);
                    list.AddLine(screen + 1.7f*axis, screen + 2.05f*axis - 0.35f*side, tint, stroke);
                    list.AddLine(screen + 1.7f*axis, screen + 2.05f*axis + 0.35f*side, tint, stroke);
                }
                break;
            case ParticleShape.Lightning:
                list.AddTriangleFilled(At(0.4f,-2.35f), At(0.13f,0.16f), At(-1.35f,0.16f), tint);
                list.AddTriangleFilled(At(-0.13f,-0.26f), At(1.35f,-0.26f), At(-0.55f,2.35f), tint);
                break;
            case ParticleShape.Clover:
                list.AddCircleFilled(At(-0.88f,-0.88f), 0.98f*r, tint, 12);
                list.AddCircleFilled(At(0.88f,-0.88f), 0.98f*r, tint, 12);
                list.AddCircleFilled(At(0.88f,0.88f), 0.98f*r, tint, 12);
                list.AddCircleFilled(At(-0.88f,0.88f), 0.98f*r, tint, 12);
                break;
            default:
                list.AddCircleFilled(screen, 2.15f*r, ImGui.ColorConvertFloat4ToU32(new Vector4(Halo, alpha * 0.12f)), 16);
                list.AddCircleFilled(screen, 1.50f*r, PerspectivePlane.ScaleAlpha(tint, 0.38f), 16);
                list.AddCircleFilled(screen, 0.92f*r, PerspectivePlane.ScaleAlpha(tint, 0.80f), 16);
                list.AddCircleFilled(screen, 0.69f*r, tint, 12);
                break;
        }
    }

    private static void DrawSparkle(ImDrawListPtr list, Vector2 center, float reach, float waist, uint tint)
    {
        for (int arm = 0; arm < 4; arm++)
        {
            var axis = arm switch { 0 => Vector2.UnitX, 1 => Vector2.UnitY, 2 => -Vector2.UnitX, _ => -Vector2.UnitY };
            var edge = new Vector2(-axis.Y, axis.X) * waist;
            list.AddTriangleFilled(center + axis*reach, center + edge, center - edge, tint);
        }
    }
}
