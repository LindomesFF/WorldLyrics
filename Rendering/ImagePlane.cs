using Dalamud.Bindings.ImGui;

namespace WorldLyrics.Rendering;

internal readonly record struct ImagePlane(ImTextureID Texture, Vector3 Center, Vector3 Right, Vector3 Up,
    uint Tint, RippleField Wave, Vector3 WaveAxis, float Reveal)
{
    internal void Draw(ImDrawListPtr list, in CameraFrame camera) =>
        PerspectivePlane.DrawPlane(list, camera, Texture, Center, Right, Up, Vector2.Zero, Vector2.One, Tint,
            Wave, WaveAxis, reveal: Reveal);
}
