using Dalamud.Bindings.ImGui;
using WorldLyrics.Rendering;
#if WORLDLYRICS_DEPTH
using System.Runtime.InteropServices;
using Dalamud.Interface.Textures.TextureWraps;
#endif

namespace WorldLyrics.Core.DepthOcclusion;

internal readonly record struct OccludedImage(ImTextureID Texture, Vector2 Min, Vector2 Max, Vector2 UvMax)
{
    internal void Draw(ImDrawListPtr list)
    {
        if (Min != Max) list.AddImage(Texture, Min, Max, Vector2.Zero, UvMax);
    }
}

#if WORLDLYRICS_DEPTH
internal delegate bool ReadSceneDepth(in CameraFrame camera, out SceneDepth source, out string reason);

internal sealed class DepthOcclusionRenderer(Func<nint> getDevice, Action<string> warn,
    Func<IDalamudTextureWrap, ImTextureID>? acquireFrameHandle = null, ReadSceneDepth? readDepth = null,
    Func<CameraFrame?>? readCamera = null) : IDisposable
{
    private readonly Func<IDalamudTextureWrap, ImTextureID> frameHandle = acquireFrameHandle ?? AcquireDalamudFrameHandle;
    private readonly ReadSceneDepth readSceneDepth = readDepth ?? SceneDepth.TryRead;
    private readonly Func<CameraFrame?> readRenderCamera = readCamera ?? LocalMemory.ReadCamera;

    private static ImTextureID AcquireDalamudFrameHandle(IDalamudTextureWrap target)
    {
        using var lease = target.CreateWrapSharingLowLevelResource();
        return lease.Handle;
    }

    internal static bool Included => true;
    private static readonly string[] KnownModules = ["lyrics", "gallery", "board"];
    private readonly record struct ModuleStats(int Submitted, int Rendered, int BudgetFallback);
    private readonly object gate = new();
    private readonly PlaneMesh mesh = new();
    private readonly Dictionary<string, ModuleStats> frameStats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> moduleStatus = new(StringComparer.Ordinal);
    private DepthPipeline? pipeline;
    private DepthMapping mapping;
    private CameraFrame sceneCamera;
    private nint device;
    private bool enabled, disposed, rendered, failed, skipped, cameraChanged;
    private string skipStatus = "";
    private long retryAt, logAt;
    internal string Status { get; private set; } = "已关闭";
    internal int PooledOutputs { get { lock (gate) return pipeline?.PooledOutputCount ?? 0; } }

    internal string StatusFor(string moduleId)
    {
        lock (gate)
            return moduleStatus.TryGetValue(moduleId, out var text) ? text : Status;
    }

    internal void BeginBatch(int itemCount)
    {
        lock (gate) pipeline?.BeginBatch(itemCount);
    }

    internal void EndBatch()
    {
        lock (gate)
        {
            try { pipeline?.EndBatch(); }
            catch (Exception ex) { HandleDeviceException(ex); }
        }
    }

    internal CameraFrame? PrepareFrame(bool requested, bool available, CameraFrame? currentCamera, bool mayDraw = true)
    {
        lock (gate)
        {
            if (disposed) return currentCamera;
            if (requested != enabled)
            {
                Reset();
                enabled = requested;
                Status = enabled ? "等待可见的 3D 世界内容" : "已关闭";
                moduleStatus.Clear();
                foreach (var id in KnownModules) moduleStatus[id] = Status;
            }
            frameStats.Clear();
            rendered = false;
            failed = false;
            skipped = false;
            cameraChanged = false;
            skipStatus = "";
            if (pipeline?.HasScene == true) pipeline.EndScene(trimOutputs: false);
            if (!enabled || !mayDraw || !available || currentCamera is not { } camera || Environment.TickCount64 < retryAt)
                return currentCamera;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                CaptureScene(camera);
                if (!HasSceneFor(camera)) return camera;
                var afterCopy = readRenderCamera();
                if (afterCopy == camera) return camera;
                pipeline!.EndScene(trimOutputs: false);
                if (afterCopy is not { } next) break;
                camera = next;
                currentCamera = next;
            }
            skipped = cameraChanged = true;
            skipStatus = "相机在深度采样期间切换，本帧暂停遮挡图元";
            return currentCamera;
        }
    }

    private void CaptureScene(in CameraFrame camera)
    {
        try
        {
            var viewport = ImGui.GetMainViewport();
            if (viewport.Size != camera.HalfSize * 2 || ImGui.GetIO().DisplayFramebufferScale != Vector2.One ||
                viewport.Pos != camera.ScreenCenter - camera.HalfSize)
            {
                skipped = true;
                skipStatus = "ImGui 视口与游戏渲染尺寸不一致，已自动暂退";
                return;
            }
            if (camera.RenderDepth == null)
            {
                skipped = true;
                skipStatus = camera.DepthUnavailableReason ?? "当前帧缺少渲染相机深度映射";
                return;
            }
            var current = getDevice();
            if (current != device) Reset();
            device = current;
            pipeline ??= new DepthPipeline(device);
            if (!readSceneDepth(camera, out var source, out var reason))
            {
                skipped = true;
                skipStatus = reason;
                return;
            }
            if (!pipeline.TryBeginScene(source, out var formatReason))
            {
                skipped = true;
                skipStatus = formatReason;
                return;
            }
            mapping = source.Mapping;
            sceneCamera = source.Camera;
        }
        catch (Exception ex)
        {
            HandleDeviceException(ex);
        }
    }

    private bool HasSceneFor(in CameraFrame camera) =>
        pipeline?.HasScene == true && !skipped && !failed && sceneCamera == camera;

    private bool UnpairedCamera(in CameraFrame camera) =>
        cameraChanged || (pipeline?.HasScene == true && sceneCamera != camera);

    internal OccludedImage? TryRender(CameraFrame camera, ImagePlane plane, string moduleId = "gallery") =>
        TryRender(moduleId, camera, camera.Clip(plane.Center).Z, (list, cam) => plane.Draw(list, cam));

    internal unsafe OccludedImage? TryRender(string moduleId, CameraFrame camera, float fallbackClipZ, Action<ImDrawListPtr, CameraFrame> draw)
    {
        lock (gate)
        {
            if (UnpairedCamera(camera)) return default(OccludedImage);
            if (!HasSceneFor(camera)) return null;
            try
            {
                var bounds = mesh.Build(camera, mapping, fallbackClipZ, draw);
                if (bounds.Width <= 0 || bounds.Height <= 0 || mesh.Batches.Count == 0) return default(OccludedImage);
                var stats = frameStats.GetValueOrDefault(moduleId);
                stats = stats with { Submitted = stats.Submitted + 1 };
                var target = pipeline!.Render(CollectionsMarshal.AsSpan(mesh.Vertices),
                    CollectionsMarshal.AsSpan(mesh.Batches), bounds);
                if (target == null)
                {
                    frameStats[moduleId] = stats with { BudgetFallback = stats.BudgetFallback + 1 };
                    return null;
                }
                frameStats[moduleId] = stats with { Rendered = stats.Rendered + 1 };
                var handle = frameHandle(target);
                var min = camera.ScreenCenter - camera.HalfSize + new Vector2(bounds.X, bounds.Y);
                var size = new Vector2(bounds.Width, bounds.Height);
                rendered = true;
                return new(handle, min, min + size, size / new Vector2(target.Width, target.Height));
            }
            catch (Exception ex)
            {
                HandleDeviceException(ex);
                return null;
            }
        }
    }

    private string ActiveFormatStatus() =>
        $"已生效（{pipeline!.Format.ToString().Replace("DXGI_FORMAT_", "")}，反向 Z）";

    private void HandleDeviceException(Exception ex)
    {
        if (pipeline?.DeviceRemoved == true) Reset();
        else pipeline?.ResetTargets();
        failed = true;
        long now = Environment.TickCount64;
        retryAt = now + 2000;
        Status = "深度缓冲不可用，已自动回退";
        if (now >= logAt)
        {
            logAt = now + 15000;
            warn($"3D 深度遮挡已回退：{ex.Message}");
        }
    }

    internal void EndFrame()
    {
        lock (gate)
        {
            mesh.Dispose();
            bool normalFrame = enabled && !skipped && !failed && Environment.TickCount64 >= retryAt;
            pipeline?.EndScene(trimOutputs: normalFrame);
            if (!enabled)
            {
                Status = "已关闭";
                foreach (var id in KnownModules) moduleStatus[id] = "已关闭";
                return;
            }
            if (failed || Environment.TickCount64 < retryAt)
            {
                Status = "深度缓冲不可用，已自动回退";
                foreach (var id in KnownModules) moduleStatus[id] = Status;
                return;
            }
            if (skipped)
            {
                Status = skipStatus;
                foreach (var id in KnownModules) moduleStatus[id] = skipStatus;
                return;
            }

            string activeText = pipeline != null && rendered ? ActiveFormatStatus() : "等待可见的 3D 世界内容";
            int totalRendered = 0, totalBudgetFallback = 0;
            foreach (var (_, s) in frameStats)
            {
                totalRendered += s.Rendered;
                totalBudgetFallback += s.BudgetFallback;
            }
            Status = totalRendered > 0 && totalBudgetFallback > 0
                ? $"部分生效（{totalRendered} 项已遮挡，{totalBudgetFallback} 项超出显存预算已回退）"
                : totalBudgetFallback > 0 ? "图元尺寸超出离屏预算，已自动回退"
                : totalRendered > 0 ? activeText : "等待可见的 3D 世界内容";

            foreach (var id in KnownModules)
            {
                var s = frameStats.GetValueOrDefault(id);
                moduleStatus[id] = s.Rendered > 0 && s.BudgetFallback > 0
                    ? $"部分生效（{s.Rendered} 项已遮挡，{s.BudgetFallback} 项超出显存预算已回退）"
                    : s.BudgetFallback > 0 ? "图元尺寸超出离屏预算，已自动回退"
                    : s.Rendered > 0 && pipeline != null ? activeText
                    : "等待可见的 3D 世界内容";
            }
        }
    }

    internal void Resize()
    {
        lock (gate)
        {
            if (!enabled || disposed) return;
            pipeline?.ResetTargets();
            retryAt = 0;
            skipped = true;
            skipStatus = "正在同步窗口尺寸…";
            Status = skipStatus;
            foreach (var id in KnownModules) moduleStatus[id] = skipStatus;
        }
    }

    private void Reset()
    {
        mesh.Dispose();
        pipeline?.Dispose();
        pipeline = null;
        device = 0;
        retryAt = 0;
        sceneCamera = default;
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Reset(); }
    }
}
#else
internal sealed class DepthOcclusionRenderer : IDisposable
{
    internal static bool Included => false;
    internal string Status => "此构建已禁用实验性 3D 深度遮挡";
    internal int PooledOutputs => 0;
    internal DepthOcclusionRenderer(Func<nint> getDevice, Action<string> warn) { }
    internal string StatusFor(string moduleId) => Status;
    internal CameraFrame? PrepareFrame(bool requested, bool available, CameraFrame? currentCamera, bool mayDraw = true) => currentCamera;
    internal void BeginBatch(int itemCount) { }
    internal void EndBatch() { }
    internal OccludedImage? TryRender(CameraFrame camera, ImagePlane plane, string moduleId = "gallery") => null;
    internal OccludedImage? TryRender(string moduleId, CameraFrame camera, float fallbackClipZ, Action<ImDrawListPtr, CameraFrame> draw) => null;
    internal void EndFrame() { }
    internal void Resize() { }
    public void Dispose() { }
}
#endif
