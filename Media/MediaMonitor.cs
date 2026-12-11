using Windows.Media.Control;
using Windows.Foundation;
using System.Runtime.Versioning;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace WorldLyrics.Media;

// A single background reader owns all WinRT subscriptions and publishes immutable snapshots.
internal sealed class MediaMonitor : IDisposable
{
    private readonly Dalamud.Plugin.Services.IPluginLog? log;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly Task worker;
    private volatile Playback snapshot = Playback.Idle("正在连接 SMTC");
    public Playback Current => snapshot;
    public MediaMonitor(Dalamud.Plugin.Services.IPluginLog? log = null)
    {
        this.log = log;
        worker = Task.Run(Run);
    }

    private void Wake(object? sender, object args)
    {
        try { signal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task Run()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            snapshot = Playback.Idle("SMTC 需要 Windows 10 1809 或更新版本");
            return;
        }
        var token = stop.Token;
        while (!token.IsCancellationRequested)
        {
            try { await Observe(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log?.Warning(ex, "SMTC monitor faulted.");
                snapshot = Playback.Idle($"SMTC 暂不可用 ({ex.GetType().Name})");
                try { await Task.Delay(2000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private const int MaxMetadataLength = 512;
    private const int MaxAppIdLength = 256;

    internal static string Truncate(string? value, int maxLength = MaxMetadataLength)
    {
        if (string.IsNullOrEmpty(value)) return "";
        string trimmed = value.Trim();
        if (trimmed.Length <= maxLength) return trimmed;
        int cut = maxLength;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut];
    }

    internal static bool IsAppleMusicApp(string app) =>
        app.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase);

    internal static Track? BuildTrack(string? rawApp, string? rawTitle, string? rawArtist, string? rawAlbum)
    {
        string title = Truncate(rawTitle, MaxMetadataLength);
        if (title.Length == 0) return null;
        string app = Truncate(rawApp, MaxAppIdLength);
        string artist = Truncate(rawArtist, MaxMetadataLength * 2 + 8);
        string album = Truncate(rawAlbum, MaxMetadataLength);
        if (IsAppleMusicApp(app) && artist.Length > 0)
        {
            const string emDashSep = " \u2014 ";
            if (album.Length == 0)
            {
                int sep = artist.IndexOf(emDashSep, StringComparison.Ordinal);
                if (sep > 0)
                {
                    string left = artist[..sep].Trim();
                    string right = artist[(sep + emDashSep.Length)..].Trim();
                    if (left.Length > 0 && right.Length > 0)
                    {
                        artist = left;
                        album = Truncate(right, MaxMetadataLength);
                    }
                }
            }
            else
            {
                string suffix = emDashSep + album;
                if (artist.Length > suffix.Length && artist.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    string left = artist[..^suffix.Length].Trim();
                    if (left.Length > 0) artist = left;
                }
            }
        }
        return new Track(app, title, Truncate(artist, MaxMetadataLength), album);
    }

    [SupportedOSPlatform("windows10.0.17763")]
    private async Task Observe(CancellationToken token)
    {
        var manager = await ReadAsync(Manager.RequestAsync(), token).ConfigureAwait(false);
        Session? session = null;
        Track? track = null;
        int dirty = 1;
        bool subscribedCurrent = false, subscribedSessions = false;
        bool subMeta = false, subPlayback = false, subTimeline = false;
        void MetadataChanged(Session sender, MediaPropertiesChangedEventArgs args)
        {
            Interlocked.Exchange(ref dirty, 1);
            Wake(sender, args);
        }
        void Unsubscribe(Action action)
        {
            try { action(); }
            catch (Exception ex) { log?.Debug(ex, "SMTC event unsubscribe failed."); }
        }
        void Detach()
        {
            var current = session;
            session = null;
            if (current == null) return;
            if (subMeta) { subMeta = false; Unsubscribe(() => current.MediaPropertiesChanged -= MetadataChanged); }
            if (subPlayback) { subPlayback = false; Unsubscribe(() => current.PlaybackInfoChanged -= Wake); }
            if (subTimeline) { subTimeline = false; Unsubscribe(() => current.TimelinePropertiesChanged -= Wake); }
        }
        long lastMetadata = 0, revision = 0;
        (TimeSpan Position, DateTimeOffset Updated)? previous = null;
        bool awaitingTimeline = false;
        try
        {
            manager.CurrentSessionChanged += Wake;
            subscribedCurrent = true;
            manager.SessionsChanged += Wake;
            subscribedSessions = true;
            while (!token.IsCancellationRequested)
            {
                var next = manager.GetCurrentSession();
                if (!Equals(next, session))
                {
                    Detach();
                    session = next;
                    previous = null;
                    awaitingTimeline = false;
                    track = null;
                    Interlocked.Exchange(ref dirty, 1);
                    if (session != null)
                    {
                        session.MediaPropertiesChanged += MetadataChanged;
                        subMeta = true;
                        session.PlaybackInfoChanged += Wake;
                        subPlayback = true;
                        session.TimelinePropertiesChanged += Wake;
                        subTimeline = true;
                    }
                }
                if (session == null) snapshot = Playback.Idle("等待媒体会话");
                else
                {
                    if (Interlocked.Exchange(ref dirty, 0) != 0 || Stopwatch.GetElapsedTime(lastMetadata).TotalSeconds >= 4)
                    {
                        var props = await ReadAsync(session.TryGetMediaPropertiesAsync(), token).ConfigureAwait(false);
                        track = BuildTrack(session.SourceAppUserModelId, props?.Title, props?.Artist, props?.AlbumTitle);
                        lastMetadata = Stopwatch.GetTimestamp();
                    }
                    var info = session.GetPlaybackInfo();
                    var timeline = session.GetTimelineProperties();
                    var playing = info.PlaybackStatus == Status.Playing;
                    var rate = info.PlaybackRate is double r && double.IsFinite(r) && r > 0 ? r : 1;
                    var stamp = Stopwatch.GetTimestamp();
                    var raw = (timeline.Position, timeline.LastUpdatedTime);
                    var old = snapshot;
                    var length = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
                    var reported = Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds);
                    bool newTrack = track != old.Track || previous == null;
                    double position = old.Position;
                    if (previous != raw) awaitingTimeline = false;
                    // Some players announce the new title one event before replacing the old timeline.
                    if (newTrack && old.Track != null && previous == raw)
                    {
                        awaitingTimeline = true;
                        position = 0;
                        revision++;
                    }
                    bool repeatedPlayingPosition = !newTrack && playing && old.Playing && previous?.Position == raw.Position;
                    if (awaitingTimeline) length = 0;
                    else if (newTrack || (previous != raw && !repeatedPlayingPosition))
                    {
                        var age = (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds;
                        // Ignore uninitialized WinRT dates and timestamps carried from before this track.
                        if (playing && age >= 0 && age < (length > 0 ? length : 86400))
                            reported += age * rate;
                        position = reported;
                        if (newTrack || Math.Abs(position - old.Position) > 1.25) revision++;
                    }
                    // When a client repeats the same timeline on pause/resume, freeze/resume our estimate.
                    previous = raw;
                    snapshot = new(track, playing, position, length, rate, stamp, info.PlaybackStatus.ToString(), revision);
                }
                await signal.WaitAsync(500, token).ConfigureAwait(false);
            }
        }
        finally
        {
            Detach();
            if (subscribedCurrent) { subscribedCurrent = false; Unsubscribe(() => manager.CurrentSessionChanged -= Wake); }
            if (subscribedSessions) { subscribedSessions = false; Unsubscribe(() => manager.SessionsChanged -= Wake); }
        }
    }

    // Only the SMTC projection is shipped, so bridge the two WinRT async calls here.
    [SupportedOSPlatform("windows10.0.17763")]
    private static async Task<T> ReadAsync<T>(IAsyncOperation<T> op, CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        op.Completed = (_, _) => done.TrySetResult();
        try
        {
            await done.Task.WaitAsync(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            return op.GetResults();
        }
        finally
        {
            if (op.Status == AsyncStatus.Started) op.Cancel();
            else op.Close();
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        // No UI-thread continuation and no callbacks into Dalamud during teardown.
        worker.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
