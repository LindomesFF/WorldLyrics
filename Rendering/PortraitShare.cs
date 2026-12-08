using System.Text;
using System.Text.Json;

namespace WorldLyrics.Rendering;

internal sealed record PortraitCard(string Text, string? Translation, Vector3 Center, Vector3 Normal,
    Vector3 Right, Vector3 Vertical, float WidthLimit, float? HeightLimit, PoseAdjustment Adjustment)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PatternCard? Pattern { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? ModeScale { get; init; }

    internal PortraitCard Checked()
    {
        if (string.IsNullOrWhiteSpace(Text) || Text.Length > SceneShare.MaxText ||
            !StyleLimits.Fits(Text, SceneShare.MaxText, SceneShare.MaxText * 3) ||
            Translation != null && !StyleLimits.Fits(Translation, SceneShare.MaxText, SceneShare.MaxText * 3) ||
            Adjustment == null) throw new FormatException();
        return this with
        {
            Pattern = Pattern?.Checked(),
            ModeScale = ModeScale is { } scale ? StyleLimits.Number(scale, 0.65f, 1f) : null,
            Center = DynamicStyle.Vector(Center, -256, 256), Normal = SceneShare.Unit(Normal),
            Right = SceneShare.Baseline(Normal, Right), Vertical = SceneShare.Unit(Vertical),
            WidthLimit = StyleLimits.Number(WidthLimit, 0.0001f, 128),
            HeightLimit = HeightLimit is { } h ? StyleLimits.Number(h, 0.0001f, 128) : null,
            Adjustment = Adjustment.Checked(),
        };
    }
}

internal sealed record PortraitSnapshot(float AnchorDistance, PortraitCard[] Cards)
{
    internal PortraitSnapshot Checked()
    {
        if (Cards is not { Length: > 0 and <= WorldScene.Capacity }) throw new FormatException();
        return new(StyleLimits.Number(AnchorDistance, 3, 35),
            Cards.Select(card => card?.Checked() ?? throw new FormatException()).ToArray());
    }
}

internal static class PortraitShare
{
    internal const string Prefix = "WLP1:";
    internal const int MaxBytes = 32 * 1024;

    internal static string Export(PortraitSnapshot snapshot)
    {
        string code = Prefix + JsonSerializer.Serialize(snapshot.Checked(), StyleShare.Options);
        return Encoding.UTF8.GetByteCount(code) <= MaxBytes ? code : throw new FormatException();
    }

    internal static PortraitSnapshot? Decode(ReadOnlySpan<byte> code)
    {
        if (code.Length > MaxBytes) return null;
        code = code.TrimUtf8();
        if (!code.StartsWith("WLP1:"u8)) return null;
        try { return JsonSerializer.Deserialize<PortraitSnapshot>(code[Prefix.Length..], StyleShare.Options)?.Checked(); }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }
}

internal sealed partial class WorldScene
{
    internal PortraitSnapshot CapturePortrait(PoseAnchor frame) => new(config.Distance,
        planes.Where(p => p.Recipe == null).Select(p => new PortraitCard(p.Text, p.Translation,
            frame.ToLocal(p.Center-frame.Origin), frame.ToLocal(p.Normal), frame.ToLocal(p.Right),
            frame.ToLocal(p.Vertical), p.WidthLimit, float.IsPositiveInfinity(p.HeightLimit) ? null : p.HeightLimit,
            p.Adjustment.Checked()) { Pattern = p.Pattern, ModeScale = p.ModeScale == 1f ? null : p.ModeScale }).ToArray());

    internal bool ImportPortrait(ReadOnlySpan<byte> code, in CameraFrame camera, ActorAnchor player)
    {
        var snapshot = PortraitShare.Decode(code);
        if (snapshot == null) return false;
        var anchor = PoseAnchor.Resolve(config.Anchor, camera, player, snapshot.AnchorDistance, config.Elevation);
        var replacement = snapshot.Cards.Select(card => new Plane(card.Text, anchor.Origin + anchor.ToWorld(card.Center),
            anchor.ToWorld(card.Normal), anchor.ToWorld(card.Right), Time-config.FadeIn, Time, false,
            Random.Shared.NextSingle()*1000, card.Translation)
        {
            SkipReveal = true, Pattern = card.Pattern, Vertical = anchor.ToWorld(card.Vertical), WidthLimit = card.WidthLimit,
            HeightLimit = card.HeightLimit ?? float.PositiveInfinity, ModeScale = card.ModeScale ?? 1f, Adjustment = card.Adjustment,
        }).ToArray();
        Clear();
        Frozen = true;
        planes.AddRange(replacement);
        return true;
    }
}
