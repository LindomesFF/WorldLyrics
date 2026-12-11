using System.Runtime.InteropServices;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using WorldLyrics.Rendering;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using SceneCameras = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
#if WORLDLYRICS_DEPTH
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
#endif

namespace WorldLyrics;

internal static class LocalMemory
{
    // Snapshot our own process. A disappearing UI node or event handler is a failed read.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int ReadProcessMemory(nint process, void* address, void* buffer, nuint size, out nuint read);

    private static unsafe bool ValidRange(void* address, nuint size) =>
        (nint)address > 0 && size > 0 && size - 1 <= (nuint)nint.MaxValue - (nuint)address;

    internal static unsafe bool ReadField<T>(void* owner, void* field, out T value) where T : unmanaged
    {
        value = default;
        return (nint)owner > 0 && (nuint)field >= (nuint)owner && ReadLocal(field, out value);
    }

    internal const int MaxSnapshotBytes = 8192;

    internal static unsafe bool ReadLocal<T>(void* address, out T value) where T : unmanaged
    {
        value = default;
        nuint size = (nuint)sizeof(T);
        if (size > MaxSnapshotBytes || !ValidRange(address, size)) return false;
        fixed (T* destination = &value)
        {
            if (ReadProcessMemory(-1, address, destination, size, out var read) != 0 && read == size)
                return true;
        }
        value = default;
        return false;
    }

    internal static unsafe bool ReadBytes(void* address, Span<byte> destination)
    {
        if (!ValidRange(address, (nuint)destination.Length)) return false;
        fixed (byte* buffer = destination)
            return ReadProcessMemory(-1, address, buffer, (nuint)destination.Length, out var read) != 0 &&
                   read == (nuint)destination.Length;
    }

    internal static bool Matrix4x4IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    internal static unsafe bool ReadElement<T>(T* start, int count, int index, out T value) where T : unmanaged
    {
        value = default;
        if (start == null || (nint)start <= 0 || index < 0 || index >= count) return false;
        nuint extent = (nuint)count * (nuint)sizeof(T);
        if (extent > (nuint)nint.MaxValue - (nuint)start) return false;
        return ReadLocal(start + index, out value);
    }

#if WORLDLYRICS_DEPTH
    internal static bool TryExtractRenderCamera(in RenderCamera renderCamera, Vector2 screenCenter, Vector2 halfSize, out CameraFrame frame)
    {
        frame = default;
        Matrix4x4 view = renderCamera.ViewMatrix;
        view.M14 = view.M24 = view.M34 = 0;
        view.M44 = 1;
        Matrix4x4 projection = renderCamera.ProjectionMatrix;
        if (renderCamera.IsOrtho || !Matrix4x4IsFinite(view) || !Matrix4x4IsFinite(projection) ||
            MathF.Abs(MathF.Abs(projection.M34) - 1f) > 0.0001f ||
            MathF.Abs(projection.M44) > 0.00001f ||
            !Matrix4x4.Invert(view, out var inverseView))
            return false;
        var vp = view * projection;
        if (!Matrix4x4IsFinite(vp)) return false;
        var eye = new Vector3(inverseView.M41, inverseView.M42, inverseView.M43);
        var forward = new Vector3(vp.M14, vp.M24, vp.M34);
        if (!float.IsFinite(eye.LengthSquared()) || !float.IsFinite(forward.LengthSquared()) || forward.LengthSquared() <= 0.25f)
            return false;
        frame = new(eye, Vector3.Normalize(forward), vp, screenCenter, halfSize);
        if (renderCamera.StandardZ)
            frame = frame with { DepthUnavailableReason = "渲染相机使用标准 Z 投影" };
        else if (Core.DepthOcclusion.DepthMapping.TryCreate(projection,
                renderCamera.NearPlane, renderCamera.FarPlane, renderCamera.FiniteFarPlane, out var mapping))
            frame = frame with { RenderDepth = mapping };
        else
            frame = frame with { DepthUnavailableReason = renderCamera.FiniteFarPlane
                ? "渲染投影与有限远平面的反向 Z 参数不匹配"
                : "渲染投影与无限远平面的反向 Z 参数不匹配" };
        return true;
    }
#endif

    internal static CameraFrame? ReadCamera() => TryReadCamera(out var frame) ? frame : null;

    internal static unsafe bool TryReadCamera(out CameraFrame frame)
    {
        frame = default;
        try
        {
            if (!ReadLocal(Device.StaticAddressPointers.ppInstance, out nint device) || device == 0 ||
                !ReadField((void*)device, &((Device*)device)->Width, out uint width) || width == 0 ||
                !ReadField((void*)device, &((Device*)device)->Height, out uint height) || height == 0) return false;
            var half = new Vector2(width, height) * 0.5f;
            var screenCenter = ImGuiHelpers.MainViewport.Pos + half;

            if (!ReadLocal(SceneCameras.StaticAddressPointers.ppInstance, out nint manager) ||
                !ReadLocal((void*)manager, out SceneCameras cameras) ||
                (uint)cameras.CameraIndex >= (uint)cameras.Cameras.Length) return false;
            var camera = cameras.Cameras[cameras.CameraIndex].Value;
            return TryReadActiveCamera(camera, Control.StaticAddressPointers.pInstance, screenCenter, half, out frame);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static unsafe bool TryReadActiveCamera(SceneCamera* camera, Control* control,
        Vector2 screenCenter, Vector2 half, out CameraFrame frame)
    {
        frame = default;
        if (camera == null) return false;
#if WORLDLYRICS_DEPTH
        if (ReadField(camera, &camera->RenderCamera, out nint renderAddress) && renderAddress != 0 &&
            ReadLocal((void*)renderAddress, out RenderCamera renderCamera) &&
            TryExtractRenderCamera(renderCamera, screenCenter, half, out frame))
            return true;
#endif
        if (control == null ||
            !ReadField(control, &control->ViewProjectionMatrix, out Matrix4x4 vp) ||
            !Matrix4x4IsFinite(vp) ||
            !ReadField(camera, &camera->Position, out Vector3 eye)) return false;
        var forward = new Vector3(vp.M14, vp.M24, vp.M34);
        if (!float.IsFinite(eye.LengthSquared()) || !float.IsFinite(forward.LengthSquared()) || forward.LengthSquared() <= 0.0001f) return false;
        frame = new(eye, Vector3.Normalize(forward), vp, screenCenter, half);
#if WORLDLYRICS_DEPTH
        frame = frame with { DepthUnavailableReason = "渲染相机不可用，当前使用 Control 的二维投影" };
#endif
        return true;
    }
}
