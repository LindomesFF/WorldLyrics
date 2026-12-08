using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace WorldLyrics.Rendering;

internal sealed class TextureCache(Func<Pixels, IDalamudTextureWrap> upload, Action<Exception> reportFailure, FontCatalog fonts) : IDisposable
{
    public TextureCache(ITextureProvider provider, IPluginLog log, FontCatalog fonts)
        : this(p => provider.CreateFromRaw(RawImageSpecification.Rgba32(p.Width, p.Height), p.Rgba, "WorldLyrics card"),
               ex => log.Warning(ex, "Could not create a WorldLyrics card texture."), fonts) { }

    internal const int ByteBudget = 32 * 1024 * 1024;
    // ParticleCatalog can lazily upload at most 32 small RGBA images alongside card textures.
    internal const int CardBudget = ByteBudget - ParticleCatalog.Limit * ParticleCatalog.MaxSide * ParticleCatalog.MaxSide * 4;
    internal readonly record struct Key(string Text, string? Translation, Ink Style,
                                        ParticleShape? Shape = null, ParticleCatalog.Image? Image = null)
    {
        internal static Key For(WorldScene.Plane plane, Ink style, ParticleCatalog? particles)
        {
            if (plane.Pattern is not { } card) return new(plane.Text, plane.Translation, style);
            var image = card.Shape == ParticleShape.CustomPng ? particles?.FindImage(card.Texture) : null;
            var shape = card.Shape == ParticleShape.CustomPng && image == null ? ParticleShape.SoftDot : card.Shape;
            return new("", null, style, shape, image);
        }
    }
    private sealed class Entry(Task<Pixels> job, LinkedListNode<Key> node)
    {
        public Task<Pixels>? Job = job;
        public IDalamudTextureWrap? Texture;
        public Vector2 GlyphSize;
        public float RowSplit;
        public int Pins;
        public readonly LinkedListNode<Key> Node = node;
    }
    private readonly LinkedList<Key> recent = new();
    private readonly Dictionary<Key, Entry> entries = [];
    private CancellationTokenSource generation = new();
    private int workers;
    private long bytes;

    // All cache and GPU operations take place on the draw thread. Worker tasks own CPU buffers only.
    public IDalamudTextureWrap? Get(ref Key key, out Vector2 glyphSize, out float rowSplit)
    {
        glyphSize = default;
        rowSplit = 0;
        if (!entries.TryGetValue(key, out var entry))
        {
            // During a live style edit, defer new work to a following frame instead of queuing every intermediate color.
            if (Volatile.Read(ref workers) >= 2) return null;
            QueueRaster(key);
            return null;
        }
        recent.Remove(entry.Node);
        recent.AddFirst(entry.Node);
        if (entry.Job is { IsCompleted: true } completed)
        {
            entry.Job = null;
            try
            {
                var pixels = completed.GetAwaiter().GetResult();
                if (!Trim(pixels.Rgba.Length, entry))
                {
                    entry.Job = completed; // Retry when a pinned texture becomes evictable.
                    return null;
                }
                entry.Texture = upload(pixels);
                entry.GlyphSize = pixels.GlyphSize;
                entry.RowSplit = pixels.RowSplit;
                bytes += pixels.Rgba.Length;
            }
            catch (Exception ex) { reportFailure(ex); }
        }
        if (entry.Job == null && entry.Texture == null && key.Shape is not (null or ParticleShape.SoftDot))
        {
            key = key with { Shape = ParticleShape.SoftDot, Image = null };
            return Get(ref key, out glyphSize, out rowSplit);
        }
        rowSplit = entry.RowSplit;
        glyphSize = entry.GlyphSize;
        return entry.Texture;
    }

    private void QueueRaster(Key key)
    {
        var token = generation.Token;
        Interlocked.Increment(ref workers);
        var job = Task.Run(() =>
        {
            try
            {
                return key.Shape is { } shape ? PatternRaster.Make(shape, key.Image, key.Style, token)
                    : TextRaster.Make(key.Text, key.Translation, key.Style, fonts, token);
            }
            finally { Interlocked.Decrement(ref workers); }
        });
        _ = job.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                             TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        entries.Add(key, new(job, recent.AddFirst(key)));
        Trim();
    }

    public void Pin(Key key) => entries[key].Pins++;
    public void Unpin(Key key) => entries[key].Pins--;

    private bool Trim(int incoming = 0, Entry? uploading = null)
    {
        while (entries.Count > 32 || bytes + incoming > CardBudget)
        {
            var node = recent.Last;
            while (node != null && (entries[node.Value].Pins > 0 || entries[node.Value] == uploading)) node = node.Previous;
            if (node == null) return false;
            var key = node.Value;
            var entry = entries[key];
            var texture = entry.Texture;
            if (texture != null)
            {
                bytes -= (long)texture.Width * texture.Height * 4;
                texture.Dispose();
                entry.Texture = null;
            }
            entries.Remove(key);
            recent.Remove(node);
        }
        return true;
    }

    public void Clear()
    {
        generation.Cancel();
        generation.Dispose();
        generation = new();
        foreach (var e in entries.Values) e.Texture?.Dispose();
        entries.Clear();
        recent.Clear();
        bytes = 0;
    }

    public void Dispose() { Clear(); generation.Dispose(); }
}
