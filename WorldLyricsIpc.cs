using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using WorldLyrics.Gallery;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;
using WorldLyrics.Rendering;

namespace WorldLyrics;

internal sealed class WorldLyricsIpc : IDisposable
{
    internal const int ProtocolVersion = 1;
    internal const long HeartbeatTimeoutMs = 1500;
    private const long InactiveBeat = long.MinValue;

    private readonly string configDirectory;
    private readonly Func<Playback> readPlayback;
    private readonly Action? onLyricsRequested;
    private readonly Action? onBoardYieldChanged;
    private readonly Func<long> clock;
    private readonly object publishGate = new();

    private readonly ICallGateProvider<int>? versionGate;
    private readonly ICallGateProvider<(bool Playing, string? Text, string? Translation, float Progress, bool Dormant, string? Title, string? Artist)>? captionGate;
    private readonly ICallGateProvider<(int Revision, string ConfigDirectory, string StyleCode)>? styleGate;
    private readonly ICallGateProvider<(int Revision, string Directory, bool IncludeSubdirectories, bool ReadableBackface, string StyleJson)>? galleryGate;
    private readonly ICallGateProvider<bool, bool, object?>? heartbeatGate;

    private sealed record StyleState(int Revision, string ConfigDirectory, string StyleCode, VisualStyle Style);
    private sealed record GalleryState(int Revision, string Directory, bool IncludeSubdirectories, bool ReadableBackface, string StyleJson, GalleryStyleDto Dto);
    private sealed record CaptionState(Track? Track, Sheet? Sheet, int OffsetMs, float Hold, bool Translation);

    private int styleRevision;
    private int galleryRevision;
    private StyleState styleState = null!;
    private GalleryState galleryState = null!;
    private CaptionState captionState;

    private long lastHoloBoardBeat = InactiveBeat;
    private long lastHoloLyricsBeat = InactiveBeat;
    private int lastNotifiedYieldState;

    internal bool HoloBoardYielding
    {
        get
        {
            long beat = Interlocked.Read(ref lastHoloBoardBeat);
            return beat != InactiveBeat && clock() - beat <= HeartbeatTimeoutMs;
        }
    }

    internal bool HoloWantsLyrics
    {
        get
        {
            long beat = Interlocked.Read(ref lastHoloLyricsBeat);
            return beat != InactiveBeat && clock() - beat <= HeartbeatTimeoutMs;
        }
    }

    internal WorldLyricsIpc(
        Configuration initialConfig,
        string configDirectory,
        Func<Playback> readPlayback,
        Action? onLyricsRequested = null,
        Func<long>? clock = null,
        Action? onBoardYieldChanged = null)
    {
        this.configDirectory = configDirectory;
        this.readPlayback = readPlayback;
        this.onLyricsRequested = onLyricsRequested;
        this.onBoardYieldChanged = onBoardYieldChanged;
        this.clock = clock ?? (() => Environment.TickCount64);
        captionState = new(null, null, initialConfig.OffsetMs, initialConfig.Hold, initialConfig.Translation);
        PublishConfig(initialConfig, commitGalleryDirectory: true);
    }

    public WorldLyricsIpc(
        IDalamudPluginInterface pi,
        Configuration initialConfig,
        string configDirectory,
        Func<Playback> readPlayback,
        Action? onLyricsRequested = null,
        Action? onBoardYieldChanged = null)
        : this(initialConfig, configDirectory, readPlayback, onLyricsRequested, null, onBoardYieldChanged)
    {
        versionGate = pi.GetIpcProvider<int>("WorldLyrics.IpcVersion");
        captionGate = pi.GetIpcProvider<(bool, string?, string?, float, bool, string?, string?)>("WorldLyrics.GetCaption");
        styleGate = pi.GetIpcProvider<(int, string, string)>("WorldLyrics.GetStyle");
        galleryGate = pi.GetIpcProvider<(int, string, bool, bool, string)>("WorldLyrics.GetGallery");
        heartbeatGate = pi.GetIpcProvider<bool, bool, object?>("WorldLyrics.HoloHeartbeat");

        versionGate.RegisterFunc(() => ProtocolVersion);
        captionGate.RegisterFunc(GetCaption);
        styleGate.RegisterFunc(GetStyle);
        galleryGate.RegisterFunc(GetGallery);
        heartbeatGate.RegisterAction(OnHeartbeat);
    }

    internal void PublishConfig(Configuration config, bool commitGalleryDirectory = true)
    {
        lock (publishGate)
        {
            var capturedStyle = VisualStyle.Capture(config).Checked(repair: true);
            if (styleState == null || capturedStyle != styleState.Style)
            {
                string code;
                try { code = StyleShare.Export(config); }
                catch (FormatException)
                {
                    var sanitized = new Configuration();
                    capturedStyle.Apply(sanitized);
                    code = StyleShare.Export(sanitized);
                }
                styleRevision++;
                Volatile.Write(ref styleState, new(styleRevision, configDirectory, code, capturedStyle));
            }

            var g = config.Gallery;
            string candidateDir = (g.ImageDirectory ?? "").Trim();
            string dir = !commitGalleryDirectory && galleryState != null
                ? galleryState.Directory
                : (ImageCatalog.IsRejectedUri(candidateDir) ? "" : candidateDir);
            var dto = new GalleryStyleDto(
                (int)g.FrameMode, g.FrameColor.X, g.FrameColor.Y, g.FrameColor.Z,
                g.FrameOpacity, g.CornerRadius, g.SoftShadow, g.MaxTextureSide);
            if (galleryState == null ||
                dto != galleryState.Dto ||
                !string.Equals(dir, galleryState.Directory, StringComparison.Ordinal) ||
                g.IncludeSubdirectories != galleryState.IncludeSubdirectories ||
                g.ReadableBackface != galleryState.ReadableBackface)
            {
                string json = JsonSerializer.Serialize(dto);
                galleryRevision++;
                Volatile.Write(ref galleryState, new(galleryRevision, dir, g.IncludeSubdirectories, g.ReadableBackface, json, dto));
            }

            var currentCaption = Volatile.Read(ref captionState);
            int offset = config.OffsetFor(currentCaption.Track);
            if (currentCaption.OffsetMs != offset ||
                currentCaption.Hold != config.Hold ||
                currentCaption.Translation != config.Translation)
            {
                Volatile.Write(ref captionState, currentCaption with
                {
                    OffsetMs = offset,
                    Hold = config.Hold,
                    Translation = config.Translation,
                });
            }
        }
    }

    internal void PublishLyrics(Track? track, Sheet? sheet, Configuration config)
    {
        lock (publishGate)
        {
            var current = Volatile.Read(ref captionState);
            int offset = config.OffsetFor(track);
            if (current.Track == track &&
                ReferenceEquals(current.Sheet, sheet) &&
                current.OffsetMs == offset &&
                current.Hold == config.Hold &&
                current.Translation == config.Translation)
                return;
            Volatile.Write(ref captionState, new(track, sheet, offset, config.Hold, config.Translation));
        }
    }

    internal void OnHeartbeat(bool holoBoardActive, bool wantsLyrics)
    {
        bool wasYielding = HoloBoardYielding;
        long now = clock();
        Interlocked.Exchange(ref lastHoloBoardBeat, holoBoardActive ? now : InactiveBeat);
        Interlocked.Exchange(ref lastHoloLyricsBeat, wantsLyrics ? now : InactiveBeat);
        int nextState = holoBoardActive ? 1 : 0;
        bool stateChanged = Interlocked.Exchange(ref lastNotifiedYieldState, nextState) != nextState;
        if (stateChanged || wasYielding != holoBoardActive)
            onBoardYieldChanged?.Invoke();
        if (wantsLyrics) onLyricsRequested?.Invoke();
    }

    internal (bool Playing, string? Text, string? Translation, float Progress, bool Dormant, string? Title, string? Artist) GetCaption()
    {
        var playback = readPlayback();
        var snap = Volatile.Read(ref captionState);
        var matchedSheet = playback.Track != null && playback.Track == snap.Track ? snap.Sheet : null;
        double seconds = playback.Position + snap.OffsetMs / 1000d;
        var caption = BoardCaption.Read(playback.Track, matchedSheet, seconds, snap.Translation, snap.Hold);
        return (playback.Playing, caption.Text, caption.Translation, caption.Progress, caption.Dormant,
            playback.Track?.Title, playback.Track?.Artist);
    }

    internal (int Revision, string ConfigDirectory, string StyleCode) GetStyle()
    {
        var s = Volatile.Read(ref styleState);
        return (s.Revision, s.ConfigDirectory, s.StyleCode);
    }

    internal (int Revision, string Directory, bool IncludeSubdirectories, bool ReadableBackface, string StyleJson) GetGallery()
    {
        var g = Volatile.Read(ref galleryState);
        return (g.Revision, g.Directory, g.IncludeSubdirectories, g.ReadableBackface, g.StyleJson);
    }

    private sealed record GalleryStyleDto(
        int FrameMode, float R, float G, float B,
        float FrameOpacity, float CornerRadius, bool SoftShadow, int MaxTextureSide);

    public void Dispose()
    {
        try { heartbeatGate?.UnregisterAction(); } catch { }
        try { galleryGate?.UnregisterFunc(); } catch { }
        try { styleGate?.UnregisterFunc(); } catch { }
        try { captionGate?.UnregisterFunc(); } catch { }
        try { versionGate?.UnregisterFunc(); } catch { }
    }
}
