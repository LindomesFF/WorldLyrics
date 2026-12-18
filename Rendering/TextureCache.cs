using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace WorldLyrics.Rendering;

internal sealed class TextureCache(Func<Pixels, IDalamudTextureWrap> upload, Action<Exception> reportFailure, FontCatalog fonts) : IDisposable
{
    public TextureCache(ITextureProvider provider, IPluginLog log, FontCatalog fonts)
        : this(p => provider.CreateFromRaw(RawImageSpecification.Rgba32(p.Width, p.Height), p.Rgba, "WorldLyrics card"),
               ex => log.Warning("Card texture creation failed ({ErrorType}).", ex.GetType().Name), fonts) { }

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
        public Vector4 InkBounds;
        public int Pins;
        public readonly LinkedListNode<Key> Node = node;
    }
    private readonly LinkedList<Key> recent = new();
    private readonly Dictionary<Key, Entry> entries = [];
    private CancellationTokenSource generation = new();
    private int workers;
    private long bytes;

    private readonly IDalamudTextureWrap?[] ornaments = new IDalamudTextureWrap?[5];
    private readonly Task<Pixels>?[] ornamentJobs = new Task<Pixels>?[5];
    private readonly bool[] ornamentAttempted = new bool[5];
    private Task<Pixels>? reticleJob;
    private IDalamudTextureWrap? reticle;
    private bool reticleAttempted;
    private bool disposed;

    internal IDalamudTextureWrap? GetReticle()
    {
        if (disposed || reticleAttempted) return reticle;
        if (reticleJob == null)
        {
            reticleJob = Task.Run(OrbitalReticle.Make);
            _ = reticleJob.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        if (!reticleJob.IsCompleted) return null;
        reticleAttempted = true;
        try { reticle = upload(reticleJob.GetAwaiter().GetResult()); }
        catch (Exception ex) { reportFailure(ex); }
        reticleJob = null;
        return reticle;
    }

    internal void WarmOrnament(DecorationKind kind)
    {
        int index = (int)kind - (int)DecorationKind.OrbitalSingle;
        if (disposed || (uint)index >= (uint)ornaments.Length || ornamentAttempted[index] || ornamentJobs[index] != null)
            return;
        var job = Task.Run(() => SideOrnament.Make(kind));
        _ = job.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        ornamentJobs[index] = job;
    }

    internal IDalamudTextureWrap? GetOrnament(DecorationKind kind)
    {
        int index = (int)kind - (int)DecorationKind.OrbitalSingle;
        if (disposed || (uint)index >= (uint)ornaments.Length) return null;
        if (ornamentAttempted[index]) return ornaments[index];
        WarmOrnament(kind);
        var job = ornamentJobs[index];
        if (job is not { IsCompleted: true }) return null;
        ornamentAttempted[index] = true;
        ornamentJobs[index] = null;
        try { ornaments[index] = upload(job.GetAwaiter().GetResult()); }
        catch (Exception ex) { reportFailure(ex); }
        return ornaments[index];
    }

    // All cache and GPU operations take place on the draw thread. Worker tasks own CPU buffers only.
    public IDalamudTextureWrap? Get(ref Key key, out Vector2 glyphSize, out float rowSplit) =>
        Get(ref key, out glyphSize, out rowSplit, out _);

    public IDalamudTextureWrap? Get(ref Key key, out Vector2 glyphSize, out float rowSplit, out Vector4 inkBounds)
    {
        glyphSize = default;
        rowSplit = 0;
        inkBounds = default;
        if (disposed) return null;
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
                entry.InkBounds = pixels.InkBounds;
                bytes += pixels.Rgba.Length;
            }
            catch (Exception ex) { reportFailure(ex); }
        }
        if (entry.Job == null && entry.Texture == null && key.Shape is not (null or ParticleShape.SoftDot))
        {
            key = key with { Shape = ParticleShape.SoftDot, Image = null };
            return Get(ref key, out glyphSize, out rowSplit, out inkBounds);
        }
        rowSplit = entry.RowSplit;
        glyphSize = entry.GlyphSize;
        inkBounds = entry.InkBounds;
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
        if (disposed) return;
        generation.Cancel();
        generation.Dispose();
        generation = new();
        foreach (var e in entries.Values) e.Texture?.Dispose();
        entries.Clear();
        recent.Clear();
        bytes = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        Clear();
        disposed = true;
        reticle?.Dispose();
        reticle = null;
        reticleJob = null;
        for (int i = 0; i < ornaments.Length; i++)
        {
            ornaments[i]?.Dispose();
            ornaments[i] = null;
            ornamentJobs[i] = null;
            ornamentAttempted[i] = false;
        }
        generation.Dispose();
    }
}
