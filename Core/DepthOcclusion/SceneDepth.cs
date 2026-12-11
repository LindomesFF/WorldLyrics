using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using WorldLyrics.Rendering;
using static WorldLyrics.LocalMemory;

namespace WorldLyrics.Core.DepthOcclusion;

// With clip W as forward distance, a perspective projection has NDC depth A + B/W.
internal readonly record struct DepthMapping(float A, float B)
{
    internal static bool TryCreate(Matrix4x4 p, float near, float far, bool finiteFar, out DepthMapping mapping)
    {
        mapping = default;
        if (!Matrix4x4IsFinite(p) || !(near > 0) || !float.IsFinite(near) ||
            MathF.Abs(MathF.Abs(p.M34) - 1) > 0.0001f || MathF.Abs(p.M44) > 0.00001f ||
            MathF.Abs(p.M13) + MathF.Abs(p.M23) + MathF.Abs(p.M14) + MathF.Abs(p.M24) > 0.00001f)
            return false;
        float a = p.M33 / p.M34, b = p.M43;
        if (!(b > 0) || MathF.Abs(a + b / near - 1) > 0.002f ||
            (finiteFar && (!float.IsFinite(far) || far <= near)) ||
            MathF.Abs(finiteFar ? a + b / far : a) > 0.002f) return false;
        mapping = new(a, b);
        return true;
    }
}

internal readonly record struct SceneDepth(nint Texture, uint Width, uint Height, DepthMapping Mapping, CameraFrame Camera = default)
{
    internal static unsafe bool TryRead(in CameraFrame frame, out SceneDepth result, out string reason) =>
        TryRead(frame, RenderTargetManager.StaticAddressPointers.ppInstance,
            Device.StaticAddressPointers.ppInstance, out result, out reason);

    internal static unsafe bool TryRead(in CameraFrame frame, RenderTargetManager** ppTargets,
        Device** ppDevice, out SceneDepth result, out string reason)
    {
        result = default;
        if (frame.RenderDepth is not { } mapping)
        {
            reason = frame.DepthUnavailableReason ?? "当前帧缺少渲染相机深度映射";
            return false;
        }
        if (!ReadLocal(ppTargets, out nint manager) || manager == 0)
        {
            reason = "场景深度纹理不可用，或渲染尺寸与窗口不一致";
            return false;
        }
        var targets = (RenderTargetManager*)manager;
        if (!ReadField(targets, &targets->DepthStencil, out nint depthAddress) || depthAddress == 0 ||
            !ReadField(targets, &targets->RenderHeight, out ushort renderHeight))
        {
            reason = "场景深度纹理不可用，或渲染尺寸与窗口不一致";
            return false;
        }
        var depthTexture = (Texture*)depthAddress;
        if (!ReadField(depthTexture, &depthTexture->D3D11Texture2D, out nint d3dTexture) || d3dTexture == 0 ||
            !ReadField(depthTexture, &depthTexture->ActualWidth, out uint actualWidth) ||
            !ReadField(depthTexture, &depthTexture->ActualHeight, out uint actualHeight) ||
            !ReadLocal(ppDevice, out nint kernel) || kernel == 0)
        {
            reason = "场景深度纹理不可用，或渲染尺寸与窗口不一致";
            return false;
        }
        var device = (Device*)kernel;
        if (!ReadField(device, &device->RequestResolutionChange, out byte resolutionChanging) || resolutionChanging != 0 ||
            !ReadField(device, &device->Width, out uint width) ||
            !ReadField(device, &device->Height, out uint height) ||
            width != frame.HalfSize.X * 2 || height != frame.HalfSize.Y * 2 ||
            actualWidth != width || actualHeight != height ||
            renderHeight != height)
        {
            reason = "场景深度纹理不可用，或渲染尺寸与窗口不一致";
            return false;
        }

        reason = "";
        result = new(d3dTexture, width, height, mapping, frame);
        return true;
    }
}
