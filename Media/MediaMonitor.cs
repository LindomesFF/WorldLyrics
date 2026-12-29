using Windows.Media.Control;
using Windows.Foundation;
using System.Runtime.Versioning;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using MediaType = Windows.Media.MediaPlaybackType;

namespace WorldLyrics.Media;

// A single background reader owns all WinRT subscriptions and publishes immutable snapshots.
internal sealed class MediaMonitor : IDisposable
{
    private readonly Dalamud.Plugin.Services.IPluginLog? log;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly Task worker;
    private sealed record Reading(PlayerOption Preference, Playback Value);
    private volatile Reading reading;
    private long nextId;
    internal PlayerPicker Picker { get; }
    public Playback Current
    {
        get
        {
            var value = reading;
            return ReferenceEquals(value.Preference, Picker.Preference) ? value.Value : Playback.Idle("正在切换播放器");
        }
    }

    public MediaMonitor(Dalamud.Plugin.Services.IPluginLog? log = null, string preferredApp = "")
    {
        this.log = log;
        Picker = new(preferredApp, () => Wake(null, EventArgs.Empty));
        reading = new(Picker.Preference, Playback.Idle("正在连接 SMTC"));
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
            reading = new(Picker.Preference, Playback.Idle("SMTC 需要 Windows 10 1809 或更新版本"));
            return;
        }
        var token = stop.Token;
        while (!token.IsCancellationRequested)
        {
            try { await Observe(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log?.Warning("SMTC monitor faulted ({ErrorType}).", ex.GetType().Name);
                Picker.Publish(PlayerList.Empty);
                reading = new(Picker.Preference, Playback.Idle($"SMTC 暂不可用 ({ex.GetType().Name})"));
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
        var manager = await ReadAsync(Manager.RequestAsync(), token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("SMTC manager unavailable");
        var route = new PlayerSelection();
        Dictionary<Session, PlayerOption> known = [];
        var titles = new Dictionary<long, Task<string>>();
        Session? session = null;
        Track? candidateTrack = null;
        MediaType? metadataType = null;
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
            catch (Exception ex) { log?.Debug("SMTC event unsubscribe failed ({ErrorType}).", ex.GetType().Name); }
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
                var preference = Picker.Preference;
                var system = manager.GetCurrentSession();
                var live = new Dictionary<Session, PlayerOption>();
                void Add(Session? item)
                {
                    if (item == null) return;
                    if (known.TryGetValue(item, out var existing)) live[item] = existing;
                    else
                    {
                        string app;
                        try { app = Truncate(item.SourceAppUserModelId, MaxAppIdLength); }
                        catch (System.Runtime.InteropServices.COMException) { return; }
                        live[item] = new(++nextId, app);
                    }
                }
                var sessions = manager.GetSessions();
                if (sessions != null)
                    foreach (var item in sessions) Add(item);
                if (system != null && !live.ContainsKey(system))
                {
                    system = ListedSession(system, live);
                    if (system != null && !live.ContainsKey(system)) Add(system);
                }
                known = live;
                long systemId = system != null && known.TryGetValue(system, out var current) ? current.Id : 0;
                var options = known.Values.OrderBy(s => s.Id).ToArray();
                long selected = route.Select(preference, options, systemId);
                var next = known.FirstOrDefault(pair => pair.Value.Id == selected).Key;
                // Inspect other media titles only when the player menu is opened.
                // These requests never enter the lyric lookup path or delay playback.
                if (Picker.TakeTitleRequest())
                {
                    foreach (var (candidate, option) in known)
                        if (option.Id != selected && !titles.ContainsKey(option.Id))
                            titles[option.Id] = ReadMenuTitle(candidate, token);
                }
                foreach (var (candidate, option) in known)
                    if (titles.TryGetValue(option.Id, out var title) && title.IsCompletedSuccessfully)
                        known[candidate] = option with { Title = title.Result };
                foreach (long id in titles.Keys.Where(id => titles[id].IsCompleted).ToArray()) titles.Remove(id);
                if (!Equals(next, session))
                {
                    Detach();
                    session = next;
                    previous = null;
                    awaitingTimeline = false;
                    candidateTrack = null;
                    metadataType = null;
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
                if (session == null)
                {
                    reading = new(preference, Playback.Idle(preference.App == "" ? "等待媒体会话" :
                        "等待 " + PlayerOption.Label(preference.App)));
                }
                else
                {
                    if (Interlocked.Exchange(ref dirty, 0) != 0 || Stopwatch.GetElapsedTime(lastMetadata).TotalSeconds >= 4)
                    {
                        var props = await ReadAsync(session.TryGetMediaPropertiesAsync(), token).ConfigureAwait(false);
                        metadataType = props?.PlaybackType;
                        candidateTrack = BuildTrack(known[session].App, props?.Title, props?.Artist, props?.AlbumTitle);
                        if (props == null) Interlocked.Exchange(ref dirty, 1);
                        lastMetadata = Stopwatch.GetTimestamp();
                    }
                    var info = session.GetPlaybackInfo();
                    var timeline = session.GetTimelineProperties();
                    if (!ReferenceEquals(preference, Picker.Preference)) continue;
                    bool stopped = info?.PlaybackStatus is Status.Closed or Status.Stopped;
                    bool nonMusic = metadataType is MediaType.Video or MediaType.Image ||
                                    info?.PlaybackType is MediaType.Video or MediaType.Image;
                    // A player can disappear or switch tracks between two WinRT calls.
                    // Do not tear down the other sessions or look up a half-read song.
                    if (info == null || timeline == null)
                    {
                        if (stopped || nonMusic) route.Observe(selected, null, false, stopped, nonMusic);
                        var pending = Current.DuringGap(candidateTrack, previous != null && !stopped && !nonMusic,
                            Stopwatch.GetTimestamp());
                        reading = new(preference, pending);
                        Interlocked.Exchange(ref dirty, 1);
                        Picker.Publish(new(known.Values.OrderBy(s => s.Id).ToArray(), selected, route.Holding));
                        await signal.WaitAsync(500, token).ConfigureAwait(false);
                        continue;
                    }
                    var playing = info.PlaybackStatus == Status.Playing;
                    var track = route.Observe(selected, candidateTrack, playing, stopped, nonMusic);
                    var rate = info.PlaybackRate is double r && double.IsFinite(r) && r > 0 ? r : 1;
                    var stamp = Stopwatch.GetTimestamp();
                    var raw = (timeline.Position, timeline.LastUpdatedTime);
                    var old = Current;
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
                    if (!ReferenceEquals(preference, Picker.Preference)) continue;
                    known[session] = known[session] with { Title = candidateTrack?.Title ?? "" };
                    reading = new(preference, new(track, playing && track != null, position, length, rate, stamp, info.PlaybackStatus.ToString(), revision));
                }
                Picker.Publish(new(known.Values.OrderBy(s => s.Id).ToArray(), selected, route.Holding));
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

    // The current-session API can supply a different COM wrapper from the list.
    // Keep the list's identity for selection, even when Windows changes focus.
    [SupportedOSPlatform("windows10.0.17763")]
    private static Session? ListedSession(Session system, Dictionary<Session, PlayerOption> live)
    {
        try
        {
            string app = Truncate(system.SourceAppUserModelId, MaxAppIdLength);
            var same = live.Where(pair => string.Equals(pair.Value.App, app, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key).ToArray();
            if (same.Length == 0) return system;
            if (same.Length == 1) return same[0];

            var reference = system.GetTimelineProperties();
            foreach (var candidate in same)
            {
                var time = candidate.GetTimelineProperties();
                if (reference != null && time != null &&
                    time.LastUpdatedTime == reference.LastUpdatedTime && time.Position == reference.Position &&
                    time.EndTime == reference.EndTime) return candidate;
            }
            return same.FirstOrDefault(s => s.GetPlaybackInfo()?.PlaybackStatus == Status.Playing) ?? same[0];
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    [SupportedOSPlatform("windows10.0.17763")]
    private static async Task<string> ReadMenuTitle(Session session, CancellationToken token)
    {
        try
        {
            var props = await ReadAsync(session.TryGetMediaPropertiesAsync(), token).ConfigureAwait(false);
            return Truncate(props?.Title, 100);
        }
        catch (Exception) { return ""; } // A background session may have closed mid-request.
    }

    // Only the SMTC projection is shipped, so bridge the two WinRT async calls here.
    [SupportedOSPlatform("windows10.0.17763")]
    private static async Task<T?> ReadAsync<T>(IAsyncOperation<T>? op, CancellationToken token) where T : class
    {
        if (op == null) return null;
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
