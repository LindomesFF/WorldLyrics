using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace WorldLyrics.Gallery;

internal sealed class ImageTextureCache(
    Func<DecodedImage, IDalamudTextureWrap> upload,
    Action<Exception> reportFailure,
    Func<string, ImageStyle, CancellationToken, DecodedImage>? decode = null) : IDisposable
{
    public ImageTextureCache(ITextureProvider provider, IPluginLog log)
        : this(img => provider.CreateFromRaw(RawImageSpecification.Rgba32(img.Width, img.Height), img.Rgba, "WorldLyrics image"),
               ex => log.Warning("Local image decode or upload failed ({ErrorType}).", ex.GetType().Name))
    { }

    internal ImageTextureCache CreatePreviewCache() => new(upload, reportFailure, decoder);

    internal const long ByteBudget = 48L * 1024 * 1024;
    internal const int MaxEntries = 16;
    internal const long HardByteLimit = 96L * 1024 * 1024;
    internal const int HardEntryLimit = 24;

    internal readonly record struct Key(string FullPath, long Length, long LastWriteUtcTicks, ImageStyle Style)
    {
        internal static Key For(ImageItem item, ImageStyle style) =>
            new(item.FullPath, item.Length, item.LastWriteUtcTicks, style);
    }

    private sealed class Entry(Task<DecodedImage> job, LinkedListNode<Key> node)
    {
        public Task<DecodedImage>? Job = job;
        public IDalamudTextureWrap? Texture;
        public float AspectRatio = 1f;
        public bool Failed;
        public int Pins;
        public readonly LinkedListNode<Key> Node = node;
    }

    private readonly Func<string, ImageStyle, CancellationToken, DecodedImage> decoder = decode ?? ImageDecoder.DecodeFile;
    private readonly LinkedList<Key> recent = new();
    private readonly Dictionary<Key, Entry> entries = [];
    private CancellationTokenSource generation = new();
    private int workers;
    private long bytes;
    private bool disposed;

    public long ResidentBytes => bytes;
    public int ResidentCount => entries.Values.Count(static e => e.Texture != null);

    public IDalamudTextureWrap? Get(Key key, out float aspectRatio, out bool failed)
    {
        aspectRatio = 1f;
        failed = false;
        if (disposed) return null;
        if (!entries.TryGetValue(key, out var entry))
        {
            if (Volatile.Read(ref workers) >= 2 || entries.Count >= HardEntryLimit && entries.Values.All(e => e.Pins > 0)) return null;
            QueueDecode(key);
            return null;
        }

        recent.Remove(entry.Node);
        recent.AddFirst(entry.Node);

        if (entry.Job is { IsCompleted: true } completed)
        {
            entry.Job = null;
            try
            {
                var decoded = completed.GetAwaiter().GetResult();
                if (!Trim(decoded.Rgba.Length, entry))
                {
                    for (int level = 0; level < 2 && bytes + decoded.Rgba.Length > ByteBudget &&
                        Math.Max(decoded.Width, decoded.Height) > 512; level++)
                        decoded = HalfSize(decoded);
                    if (bytes + decoded.Rgba.Length > HardByteLimit || entries.Count > HardEntryLimit)
                    {
                        Remove(key, entry);
                        return null;
                    }
                }
                entry.Texture = upload(decoded);
                entry.AspectRatio = decoded.AspectRatio;
                bytes += decoded.Rgba.Length;
            }
            catch (Exception ex)
            {
                entry.Failed = true;
                reportFailure(ex);
            }
        }

        failed = entry.Failed;
        aspectRatio = entry.AspectRatio;
        return entry.Texture;
    }

    private static DecodedImage HalfSize(DecodedImage image)
    {
        int width = (image.Width + 1) / 2, height = (image.Height + 1) / 2;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int top = y * 2 * image.Width * 4, bottom = Math.Min(2 * y + 1, image.Height - 1) * image.Width * 4;
            for (int x = 0; x < width; x++)
            {
                int left = x * 8, right = Math.Min(2 * x + 1, image.Width - 1) * 4;
                for (int c = 0; c < 4; c++)
                    pixels[(y * width + x) * 4 + c] = (byte)((image.Rgba[top + left + c] + image.Rgba[top + right + c] +
                        image.Rgba[bottom + left + c] + image.Rgba[bottom + right + c] + 2) / 4);
            }
        }
        return image with { Width = width, Height = height, Rgba = pixels };
    }

    private void QueueDecode(Key key)
    {
        var token = generation.Token;
        Interlocked.Increment(ref workers);
        var job = Task.Run(() =>
        {
            try { return decoder(key.FullPath, key.Style, token); }
            finally { Interlocked.Decrement(ref workers); }
        });
        _ = job.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                             TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        entries.Add(key, new(job, recent.AddFirst(key)));
        Trim(uploading: entries[key]);
    }

    public void Pin(Key key)
    {
        if (entries.TryGetValue(key, out var entry)) entry.Pins++;
    }

    public void Unpin(Key key)
    {
        if (entries.TryGetValue(key, out var entry) && entry.Pins > 0)
            entry.Pins--;
    }

    private void Remove(Key key, Entry entry)
    {
        entries.Remove(key);
        recent.Remove(entry.Node);
        if (entry.Texture is not { } texture) return;
        bytes -= (long)texture.Width * texture.Height * 4;
        texture.Dispose();
    }

    private bool Trim(long incoming = 0, Entry? uploading = null)
    {
        while (entries.Count > MaxEntries || bytes + incoming > ByteBudget)
        {
            var node = recent.Last;
            while (node != null && (entries[node.Value].Pins > 0 || entries[node.Value] == uploading))
                node = node.Previous;
            if (node == null) return false;
            var key = node.Value;
            Remove(key, entries[key]);
        }
        return true;
    }

    public void ClearFailed()
    {
        List<Key>? failedKeys = null;
        foreach (var (key, entry) in entries)
        {
            bool jobFailed = entry.Job is { IsFaulted: true } or { IsCanceled: true };
            if (entry.Job is { IsFaulted: true } faulted) _ = faulted.Exception;
            if (!entry.Failed && !jobFailed) continue;
            failedKeys ??= [];
            failedKeys.Add(key);
        }
        if (failedKeys == null) return;
        foreach (var key in failedKeys)
            if (entries.TryGetValue(key, out var entry))
                Remove(key, entry);
    }

    public void Clear()
    {
        if (disposed) return;
        generation.Cancel();
        generation.Dispose();
        generation = new();
        foreach (var entry in entries.Values) entry.Texture?.Dispose();
        entries.Clear();
        recent.Clear();
        bytes = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        Clear();
        disposed = true;
        generation.Dispose();
    }
}
