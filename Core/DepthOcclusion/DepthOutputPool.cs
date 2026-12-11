using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace WorldLyrics.Core.DepthOcclusion;

internal sealed unsafe class DepthOutputPool : IDisposable
{
    internal const int PoolIdleFrames = 90;
    internal const long OutputBudget = 64L * 1024 * 1024;
    internal sealed class Output(ColorTarget target)
    {
        internal readonly ColorTarget Target = target;
        internal long Bytes => (long)Target.Width * Target.Height * 4;
        internal int IdleFrames;
        internal int LastWidth = target.Width, LastHeight = target.Height;
    }
    private readonly List<Output> outputs = [];
    private long poolBytes, usedBytes;
    private int used;
    internal int Count => outputs.Count;
    internal long Bytes => poolBytes;

    internal void EndFrame(bool trimOutputs)
    {
        if (trimOutputs)
        {
            int expired = -1;
            for (int i = used; i < outputs.Count; i++)
                if (++outputs[i].IdleFrames >= PoolIdleFrames && expired < 0) expired = i;
            if (expired >= 0) ReleaseOutput(expired);
        }
        used = 0;
        usedBytes = 0;
    }

    private void ReleaseOutput(int index)
    {
        var slot = outputs[index];
        poolBytes -= slot.Bytes;
        slot.Target.Dispose();
        outputs.RemoveAt(index);
    }

    private static int Bucket(int size)
    {
        int step = Math.Clamp((int)BitOperations.RoundUpToPowerOf2((uint)size) / 8, 64, 256);
        return (size + step - 1) & -step;
    }

    internal Output? Acquire(ID3D11Device* device, PixelRect crop, long reserveBytes)
    {
        int tightWidth = (crop.Width + 63) & ~63, tightHeight = (crop.Height + 63) & ~63;
        long tightBytes = (long)tightWidth * tightHeight * 4;
        long available = OutputBudget - usedBytes;
        if (tightBytes > available) return null;
        long maxBytes = Math.Max(tightBytes, available - reserveBytes);
        int best = -1;
        for (int i = used; i < outputs.Count; i++)
        {
            var slot = outputs[i];
            if (slot.Target.Width >= crop.Width && slot.Target.Height >= crop.Height && slot.Bytes <= maxBytes &&
                (best < 0 || slot.Bytes < outputs[best].Bytes)) best = i;
        }
        if (best < 0)
        {
            int width = Bucket(crop.Width), height = Bucket(crop.Height);
            long bytes = (long)width * height * 4;
            if (bytes > maxBytes) { width = tightWidth; height = tightHeight; bytes = tightBytes; }
            while (poolBytes + bytes > OutputBudget)
            {
                int oldest = used;
                for (int i = used + 1; i < outputs.Count; i++)
                    if (outputs[i].IdleFrames > outputs[oldest].IdleFrames) oldest = i;
                ReleaseOutput(oldest);
            }
            best = outputs.Count;
            outputs.Add(new(new ColorTarget(device, width, height, DXGI_FORMAT_R8G8B8A8_UNORM)));
            poolBytes += bytes;
        }
        var selected = outputs[best];
        outputs[best] = outputs[used];
        outputs[used++] = selected;
        selected.IdleFrames = 0;
        usedBytes += selected.Bytes;
        return selected;
    }

    public void Dispose()
    {
        foreach (var slot in outputs) slot.Target.Dispose();
        outputs.Clear();
        used = 0;
        usedBytes = poolBytes = 0;
    }
}
