namespace WorldLyrics.Media;

// Only the application ID survives a restart. The per-session number is local to
// this monitor and keeps two simultaneous sessions from one browser distinct.
internal sealed record PlayerOption(long Id, string App, string Title = "")
{
    internal static string Label(string app)
    {
        if (string.IsNullOrEmpty(app)) return "未知播放器";
        if (MediaMonitor.IsAppleMusicApp(app)) return "Apple Music";
        if (app.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (app.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)) return "QQ 音乐";
        if (app.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)) return "网易云音乐";
        if (app.StartsWith("Chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (app.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        var name = app[(Math.Max(app.LastIndexOf('\\'), app.LastIndexOf('/')) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}

internal sealed record PlayerList(PlayerOption[] Items, long Current, bool Holding)
{
    internal static readonly PlayerList Empty = new([], 0, false);
}

internal sealed class PlayerPicker(string preferredApp, Action wake)
{
    private volatile PlayerOption preference = new(0, preferredApp);
    private volatile PlayerList players = PlayerList.Empty;
    internal PlayerOption Preference => preference;
    internal PlayerList Players => players;
    internal void Publish(PlayerList value) => players = value;
    internal void Choose(PlayerOption? option)
    {
        preference = new(option?.Id ?? 0, option?.App ?? "");
        wake();
    }

    private long listRequested;
    internal void RequestTitles()
    {
        Interlocked.Exchange(ref listRequested, 1);
        wake();
    }
    internal bool TakeTitleRequest() => Interlocked.Exchange(ref listRequested, 0) != 0;
}

// The monitor is the sole writer. A new request (including returning to automatic
// mode) drops the previous session before any more metadata can be published.
internal sealed class PlayerSelection
{
    private PlayerOption? request;
    private long held;
    private long chosen;
    private long lastPlayer;
    private Track? lastSong;
    private readonly HashSet<long> otherSessions = [];

    internal bool Holding => held != 0;

    internal long Select(PlayerOption preference, IReadOnlyList<PlayerOption> available, long system)
    {
        bool changed = !ReferenceEquals(preference, request);
        if (changed)
        {
            request = preference;
            held = 0;
            chosen = preference.Id;
            otherSessions.Clear();
        }

        if (preference.App.Length == 0)
        {
            if (held != 0 && available.Any(s => s.Id == held)) return held;
            held = 0;
            return system;
        }

        var matching = available.Where(s => string.Equals(s.App, preference.App,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching.Length == 0)
        {
            chosen = 0;
            otherSessions.Clear();
            return 0;
        }

        // A different, already open tab is not a reconnect of the chosen one.
        if (!matching.Any(s => s.Id == chosen))
        {
            if (matching.Length != 1 || changed && chosen != 0)
            {
                // A stale click or an ambiguous restart cannot identify a tab.
                // Closing a sibling later doesn't make the other tab trustworthy.
                otherSessions.Clear();
                foreach (var item in matching) otherSessions.Add(item.Id);
                return 0;
            }
            if (otherSessions.Contains(matching[0].Id)) return 0;
            chosen = matching[0].Id;
        }
        otherSessions.Clear();
        foreach (var item in matching)
            if (item.Id != chosen) otherSessions.Add(item.Id);
        return chosen;
    }

    // Only a published track can trigger lookup, IPC caption output or a title card.
    // A paused item is eligible only if we already saw this song play in this session.
    internal Track? Observe(long id, Track? candidate, bool playing, bool stopped, bool nonMusic)
    {
        if (stopped || nonMusic)
        {
            held = 0;
            lastSong = null;
            return null;
        }
        if (id != lastPlayer) lastSong = null;
        lastPlayer = id;
        if (playing && candidate != null)
        {
            lastSong = candidate;
            if (request?.App.Length == 0) held = id;
        }
        return candidate == lastSong ? candidate : null;
    }
}
