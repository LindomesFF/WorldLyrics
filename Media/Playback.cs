namespace WorldLyrics.Media;

internal sealed record Track(string App, string Title, string Artist, string Album)
{
    // The player and initially missing SMTC duration must not change a song's identity.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Track, string> Keys = new();
    internal string SongKey => Keys.GetValue(this, static t =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                t.Title.Trim().ToUpperInvariant(), t.Artist.Trim().ToUpperInvariant(), t.Album.Trim().ToUpperInvariant(),
            }))));
}
internal sealed record Playback(Track? Track, bool Playing, double Base, double Duration,
                                double Rate, long Stamp, string Status, long Revision)
{
    public static Playback Idle(string status) => new(null, false, 0, 0, 1, 0, status, 0);
    public double Position => PositionAt(Stopwatch.GetTimestamp());
    private double PositionAt(long now) =>
        Math.Clamp(Base + (Playing ? Stopwatch.GetElapsedTime(Stamp, now).TotalSeconds * Rate : 0),
                   0, Duration > 0 ? Duration : double.MaxValue);

    // Keep the last good stamp so repeated partial reads cannot extend the grace period.
    internal Playback DuringGap(Track? candidate, bool sameSession, long now)
    {
        const string waiting = "等待播放器更新";
        if (!sameSession || Track == null || Track != candidate || Stopwatch.GetElapsedTime(Stamp, now).TotalSeconds >= 2)
            return Idle(waiting);
        return this with { Playing = false, Base = PositionAt(now), Status = waiting };
    }
}
