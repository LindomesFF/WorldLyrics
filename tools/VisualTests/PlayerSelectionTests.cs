using System.Diagnostics;
using Newtonsoft.Json;
using WorldLyrics;
using WorldLyrics.Media;

internal static class PlayerSelectionTests
{
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException("Player selection: " + message);
    }

    internal static void Run()
    {
        var browser = new PlayerOption(1, "Chrome", "Video");
        var music = new PlayerOption(2, "cloudmusic.exe", "Song");
        var tab = new PlayerOption(3, "Chrome", "Music in browser");
        PlayerOption[] both = [browser, music];
        var auto = new PlayerOption(0, "");
        var route = new PlayerSelection();
        var song = new Track(music.App, music.Title, "Artist", "");
        var video = new Track(browser.App, browser.Title, "", "");
        Check(route.Select(auto, [], 0) == 0 && route.Select(auto, both, 2) == 2, "initial selection");
        Check(route.Observe(2, song, false, false, false) == null, "paused startup is private");
        Check(route.Observe(2, song, true, false, false) == song, "playing song is published");
        Check(route.Select(auto, both, 1) == 2, "new system media does not interrupt music");
        Check(route.Observe(2, song, false, false, false) == song, "pause keeps the current lyrics");
        Check(route.Observe(2, song with { Title = "Other" }, false, false, false) == null,
            "paused metadata change cannot start a new search");
        Check(route.Select(auto, both, 1) == 2, "pause retains music");
        route.Observe(2, null, false, false, false);
        Check(route.Select(auto, [music with { Title = "Next song" }, browser], 1) == 2, "track transition");
        Check(route.Observe(2, song, false, true, false) == null, "stop withdraws metadata");
        Check(route.Select(auto, both, 1) == 1, "stopped player releases automatic hold");
        Check(route.Observe(1, video, true, false, true) == null, "video cannot reach lyric lookup");
        Check(route.Select(auto, both, 2) == 2 && !route.Holding, "video does not acquire automatic hold");
        route.Observe(2, song, true, false, false);
        Check(route.Select(auto, [browser], 1) == 1, "closed player releases automatic hold");
        Console.WriteLine("PASS  Music stays selected through system changes, pause and track transitions, and releases on stop");

        long start = Stopwatch.GetTimestamp();
        var playing = new Playback(song, true, 10, 180, 1.5, start, "Playing", 3);
        var gap = playing.DuringGap(song, true, start + Stopwatch.Frequency / 2);
        Check(gap.Track == song && !gap.Playing && Math.Abs(gap.Position - 10.75) < 0.001 &&
            gap.Revision == 3, "missing sample freezes the current playback position");
        Check(gap.DuringGap(song, true, start + Stopwatch.Frequency).Position == gap.Position &&
            gap.DuringGap(song, true, start + 2 * Stopwatch.Frequency).Track == null,
            "partial samples cannot renew the last valid timestamp");
        Check(playing.DuringGap(song, false, start).Track == null &&
            playing.DuringGap(video, true, start).Track == null &&
            playing.DuringGap(null, true, start).Track == null &&
            Playback.Idle("").DuringGap(song, true, start).Track == null,
            "incomplete data cannot revive another session or start lookup");
        Console.WriteLine("PASS  SMTC partial samples freeze briefly, expire and never publish new media");

        var picker = new PlayerPicker("", () => { });
        picker.Choose(music);
        Check(route.Select(picker.Preference, both, 1) == 2, "manual selection");
        Check(route.Observe(2, song, true, false, true) == null &&
            route.Observe(2, song, false, false, false) == null, "manual selection cannot publish non-music");
        Check(route.Observe(2, song, true, false, false) == song, "music resumes on locked player");
        picker.Choose(music);
        Check(route.Select(picker.Preference, both, 1) == 2 &&
            route.Observe(2, song, false, false, false) == song, "locking the same paused player keeps lyrics");
        route.Observe(2, song, false, true, false);
        Console.WriteLine("PASS  Video, image, paused startup and stopped media cannot initiate lyric lookups");
        Check(route.Select(picker.Preference, [browser], 1) == 0, "do not replace an unavailable manual choice");
        Check(route.Select(picker.Preference, [music with { Id = 7 }, browser], 1) == 7, "application reconnect");
        picker.Choose(tab);
        Check(route.Select(picker.Preference, [browser, tab, music], 1) == 3, "choose non-current browser session");
        Check(route.Select(picker.Preference, [browser, music], 1) == 0, "do not adopt another open tab");
        picker.Choose(tab);
        Check(route.Select(picker.Preference, [browser], 1) == 0 && route.Select(picker.Preference, [browser], 1) == 0,
            "a tab closed during selection must not redirect a lock");
        var remembered = new PlayerOption(0, browser.App);
        Check(route.Select(remembered, [browser, tab], 1) == 0 && route.Select(remembered, [browser], 1) == 0,
            "ambiguous browser restart cannot silently switch tabs");
        picker.Choose(null);
        Check(route.Select(picker.Preference, both, 1) == 1, "unlock returns to the system player");
        Console.WriteLine("PASS  Explicit lock, wait, reconnect, browser session isolation and release");

        var cfg = JsonConvert.DeserializeObject<Configuration>("""{"Version":13}""")!;
        cfg.Migrate();
        Check(cfg.LockedPlayerApp == "", "old configurations start in automatic mode");
        string style = StyleShare.Export(cfg);
        cfg.LockedPlayerApp = music.App;
        var saved = JsonConvert.DeserializeObject<Configuration>(JsonConvert.SerializeObject(cfg))!;
        saved.Migrate();
        var restored = new PlayerPicker(saved.LockedPlayerApp, () => { });
        Check(route.Select(restored.Preference, both, 1) == 2 && StyleShare.Export(saved) == style, "restore, style isolation");
        saved.LockedPlayerApp = "bad\napp";
        Check(saved.Migrate() && saved.LockedPlayerApp == "", "corrupt player choice");
        Console.WriteLine("PASS  Player preference survives restart without changing style exports or legacy settings");
    }
}
