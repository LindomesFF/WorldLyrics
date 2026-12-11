using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using WorldLyrics.Lyrics;
using WorldLyrics.Media;

namespace WorldLyrics.Rendering;

internal sealed partial class WorldScene
{
    internal bool BoardCommand(string action) => BoardCommand(action, out _);

    internal bool BoardCommand(string action, out bool saveConfig)
    {
        saveConfig = false;
        var options = config.Board;
        switch (action)
        {
            case "":
            case "toggle":
                options.Enabled = !options.Enabled;
                if (!options.Enabled) Board.Reset();
                saveConfig = true;
                break;
            case "heel":
            case "follow": Board.SetMode(BoardMode.Follow); break;
            case "stay": Board.SetMode(BoardMode.Stay); break;
            case "show": Board.ToggleMode(BoardMode.Showcase); break;
            case "orbit": Board.ToggleMode(BoardMode.Orbit); break;
            case "side":
                options.LeftShoulder = !options.LeftShoulder;
                saveConfig = true;
                break;
            case "left":
                if (!options.LeftShoulder) { options.LeftShoulder = true; saveConfig = true; }
                break;
            case "right":
                if (options.LeftShoulder) { options.LeftShoulder = false; saveConfig = true; }
                break;
            case "bar":
                options.ShowBar = !options.ShowBar;
                saveConfig = true;
                break;
            default: return false;
        }
        return true;
    }

    private readonly record struct BoardFrame(IDalamudTextureWrap? Dial, IDalamudTextureWrap? Text, Vector2 GlyphSize, float Alpha);

    internal void UpdateBoard(Vector3 feet, float yaw, in CameraFrame camera, Track? track, Sheet? sheet,
        double seconds, bool playing)
    {
        if (!config.Board.Enabled || Frozen && Board.Ready) return;
        var caption = BoardCaption.Read(track, sheet, seconds, config.Translation, config.Hold);
        Board.Update(config.Board, feet, yaw, camera, Time, caption, playing);
    }

    private BoardFrame PrepareBoard()
    {
        var options = config.Board;
        if (!options.Enabled || !Board.Ready) return default;
        if (!Frozen || Board.Optics.ScalePulse == 0)
            Board.Optics = SideOrnament.EvaluateState(Board.Feedback, Time, options.RingColor, options.CoreColor, 1, config.LifestyleEffects);
        var dial = cache.GetReticle();
        IDalamudTextureWrap? text = null;
        Vector2 size = default;
        if (Board.Caption.Text is { Length: > 0 } caption)
        {
            var key = new TextureCache.Key(caption, Board.Caption.Translation, ink);
            text = cache.Get(ref key, out size, out _);
        }
        return new(dial, text, size, Board.Brightness);
    }

    private void DrawBoard(ImDrawListPtr list, CameraFrame camera, in BoardFrame frame)
    {
        // Keep the stored Stay anchor fixed. Clearance is a view-dependent rendering adjustment.
        var center = Board.Center;
        if ((Frozen || Board.Mode == BoardMode.Stay) && Vector3.DistanceSquared(center, camera.Eye) < 9)
            center = WithLensClearance(center, camera);
        var right = Board.Right;
        if (Vector3.Dot(Vector3.Cross(right, Board.Up), camera.Eye - center) < 0 && config.ReadableBackface)
            right = -right;
        float scale = config.Board.Scale * Board.DisplayScale;
        if (frame.Dial != null)
            OrbitalReticle.Draw(list, camera, frame.Dial.Handle, Board, config.Board, center, right, 0.95f * scale, frame.Alpha);
        if (frame.Text == null || frame.GlyphSize.LengthSquared() <= 0) return;
        float em = Math.Min(config.TextHeight * config.Board.TextScale * 0.23f / TextRaster.Em, 1.46f / frame.GlyphSize.Length());
        var half = frame.GlyphSize * (scale * em / 2);
        int start = list.VtxBuffer.Size;
        PerspectivePlane.DrawPlane(list, camera, frame.Text.Handle, center, right * half.X, Board.Up * half.Y,
            Vector2.Zero, TextRaster.FaceUvMax, ImGui.ColorConvertFloat4ToU32(new Vector4(Vector3.One, frame.Alpha)));
        var style = config.Dynamics;
        if (config.LyricSweep)
            PerspectivePlane.DrawSweep(list, frame.Text.Handle, start, list.VtxBuffer.Size, Board.Caption.Progress,
                ImGui.ColorConvertFloat4ToU32(new Vector4(style.OwnSweepColor ? style.SweepColor : Vector3.One,
                    0.42f * style.SweepBrightness)), style);
    }
}
