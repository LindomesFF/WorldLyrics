using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using Dalamud.Interface.Textures.TextureWraps;

namespace WorldLyrics.Rendering;

internal sealed record BurstRecipe(Vector3 Center, Vector3 Normal, Vector3 Right, Vector3 Velocity, Vector3 Contact,
                                   float HalfWidth, float HalfHeight, float Alpha, float Strength, int Seed,
                                   VisualStyle Style)
{
    public bool MirrorUv { get; init; }

    internal BurstRecipe Checked() => this with
    {
        Center = SceneShare.Position(Center), Normal = SceneShare.Unit(Normal), Right = SceneShare.Baseline(Normal, Right),
        Velocity = DynamicStyle.Vector(Velocity, -64, 64), Contact = SceneShare.Position(Contact),
        HalfWidth = StyleLimits.Number(HalfWidth, 0.00001f, 128), HalfHeight = StyleLimits.Number(HalfHeight, 0.00001f, 128),
        Alpha = StyleLimits.Number(Alpha, 0, 1), Strength = StyleLimits.Number(Strength, 0.25f, 2),
        Style = Style?.Checked() ?? throw new FormatException(),
    };
}

internal sealed record SceneLine(string Text, string? Translation, Vector3 Center, Vector3 Normal, Vector3 Right, Vector3 Vertical,
                                 PoseAdjustment Adjustment, float Width, float? Height, bool Ambient, float Seed,
                                 float Age, float CreatedAgo, float? ExitIn, float SweepDuration, float SweepTime,
                                 float? RippleAge, Vector2 Contact, BurstRecipe? Burst, float? BurstAge)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PatternCard? Pattern { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? ModeScale { get; init; }

    internal SceneLine Checked()
    {
        if (string.IsNullOrWhiteSpace(Text) || Text.Length + (Translation?.Length ?? 0) > SceneShare.MaxText ||
            !StyleLimits.Fits(Text, SceneShare.MaxText, SceneShare.MaxText * 3) ||
            Translation != null && !StyleLimits.Fits(Translation, SceneShare.MaxText, SceneShare.MaxText * 3) || Adjustment == null ||
            (Burst == null) != (BurstAge == null)) throw new FormatException();
        var a = Adjustment;
        return this with
        {
            Pattern = Pattern?.Checked(),
            ModeScale = ModeScale is { } scale ? N(scale, 0.65f, 1f) : null,
            Center = SceneShare.Position(Center), Normal = SceneShare.Unit(Normal), Right = SceneShare.Baseline(Normal, Right),
            Vertical = SceneShare.Unit(Vertical),
            Adjustment = a.Checked(),
            Width = N(Width,0.0001f,128), Height = Height is { } h ? N(h,0.0001f,128) : null,
            Seed = N(Seed,0,1000), Age = N(Age,0,86400), CreatedAgo = N(CreatedAgo,0,86400),
            ExitIn = ExitIn is { } e ? N(e,-86400,86400) : null, SweepDuration = N(SweepDuration,0,86400),
            SweepTime = N(SweepTime,-86400,86400), RippleAge = RippleAge is { } r ? N(r,0,RippleField.Lifetime) : null,
            Contact = new(N(Contact.X,0,1), N(Contact.Y,0,1)), Burst = Burst?.Checked(),
            BurstAge = BurstAge is { } b ? N(b,0,ShatterEffect.Lifetime) : null,
        };
    }
    private static float N(float v,float min,float max) => StyleLimits.Number(v,min,max);
}

internal sealed record SceneSnapshot(VisualStyle Style, SceneLine[] Lines)
{
    internal SceneSnapshot Checked()
    {
        if (Style == null || Lines is not { Length: > 0 and <= WorldScene.Capacity }) throw new FormatException();
        return new(Style.Checked(), Lines.Select(l => l?.Checked() ?? throw new FormatException()).ToArray());
    }
}

internal static class SceneShare
{
    internal const string Prefix = "WLS1:";
    internal const int MaxCode = 32768, MaxJson = 512 * 1024, MaxText = 2048;
    internal static Vector3 Position(Vector3 v)
    {
        var bounded = DynamicStyle.Vector(v, -256, 256);
        return bounded == v ? bounded : throw new FormatException();
    }
    internal static Vector3 Unit(Vector3 v)
    {
        v = Position(v);
        return MathF.Abs(v.LengthSquared()-1) < 0.005f ? Vector3.Normalize(v) : throw new FormatException();
    }
    internal static Vector3 Baseline(Vector3 normal, Vector3 right)
    {
        normal = Unit(normal);
        right = Unit(right);
        float dot = Vector3.Dot(normal, right);
        return MathF.Abs(dot) < 0.005f ? Vector3.Normalize(right-dot*normal) : throw new FormatException();
    }

    internal static string Encode(SceneSnapshot snapshot)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(snapshot.Checked(), StyleShare.Options);
        if (json.Length > MaxJson) throw new FormatException();
        using var output = new MemoryStream();
        using (var zip = new BrotliStream(output, CompressionLevel.Optimal, true)) zip.Write(json);
        string code = Prefix + Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
        return code.Length <= MaxCode ? code : throw new FormatException();
    }

    internal static bool TryDecode(ReadOnlySpan<byte> code, out SceneSnapshot? result)
    {
        result = null;
        if (code.Length > MaxCode) return false;
        code = code.TrimUtf8();
        if (!code.StartsWith("WLS1:"u8)) return false;
        try
        {
            var encoded = code[Prefix.Length..];
            byte[] compressed = new byte[encoded.Length];
            if (System.Buffers.Text.Base64.DecodeFromUtf8(encoded, compressed, out int read, out int n) != OperationStatus.Done ||
                read != encoded.Length || n == 0) return false;
            byte[] json = ArrayPool<byte>.Shared.Rent(MaxJson);
            try
            {
                using var decoder = new BrotliDecoder();
                if (decoder.Decompress(compressed.AsSpan(0,n), json.AsSpan(0,MaxJson), out read, out int written) != OperationStatus.Done ||
                    read != n) return false;
                try { result = JsonSerializer.Deserialize<SceneSnapshot>(json.AsSpan(0,written), StyleShare.Options)?.Checked(); }
                catch (JsonException)
                {
                    var old = JsonSerializer.Deserialize<SceneSnapshot>(json.AsSpan(0,written), StyleShare.Previous)?.Checked();
                    if (old == null) return false;
                    result = new(old.Style.UpgradeAppearance(), old.Lines.Select(l => l.Burst is { } burst
                        ? l with { Burst = burst with { Style = burst.Style.UpgradeAppearance() } } : l).ToArray());
                }
                return result != null;
            }
            finally { ArrayPool<byte>.Shared.Return(json); }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException) { return false; }
    }
}

internal sealed partial class WorldScene
{
    internal SceneSnapshot CaptureScene(PoseAnchor frame)
    {
        if (!Frozen) throw new FormatException();
        var lines = planes.Select(p => new SceneLine(p.Text, p.Translation, frame.ToLocal(p.Center-frame.Origin),
            frame.ToLocal(p.Normal), frame.ToLocal(p.Right), frame.ToLocal(p.Vertical), p.Adjustment,
            p.WidthLimit, float.IsFinite(p.HeightLimit) ? p.HeightLimit : null, p.Ambient, p.Seed,
            (float)(Time-p.Born), (float)(Time-p.Created), double.IsFinite(ExitTime(p)) ? (float)(ExitTime(p)-Time) : null,
            (float)p.SweepDuration, (float)p.SweepElapsed(Time),
            Time-p.RippleBorn < RippleField.Lifetime ? (float)(Time-p.RippleBorn) : null, p.RippleContact,
            p.Recipe, p.Recipe == null ? null : (float)(Time-p.BurstBorn))
            { Pattern = p.Pattern, ModeScale = p.ModeScale == 1f ? null : p.ModeScale }).ToArray();
        return new(VisualStyle.Capture(config), lines);
    }

    // Decode and resolve the whole replacement before changing style, clock, pins or the current selection.
    internal bool ImportScene(ReadOnlySpan<byte> code, PoseAnchor frame)
    {
        if (!SceneShare.TryDecode(code, out var snapshot)) return false;
        var lines = snapshot!.Lines.Select(l => new Plane(l.Text, frame.Origin + frame.ToWorld(l.Center), frame.ToWorld(l.Normal),
            frame.ToWorld(l.Right), Time-l.Age, Time-l.CreatedAgo, l.Ambient, l.Seed, l.Translation)
        {
            SkipReveal = true, Pattern = l.Pattern, Vertical = frame.ToWorld(l.Vertical), Adjustment = l.Adjustment, WidthLimit = l.Width, HeightLimit = l.Height ?? float.PositiveInfinity,
            ModeScale = l.ModeScale ?? 1f, Exit = l.ExitIn is { } exit ? Time+exit : double.PositiveInfinity,
            OpenLyricOnImport = l.ExitIn == null, LastLyricTime = Time + (l.ExitIn ?? snapshot.Style.Hold), SweepDuration = l.SweepDuration,
            SweepOffset = l.SweepTime-l.CreatedAgo, RippleBorn = l.RippleAge is { } r ? Time-r : double.NegativeInfinity,
            RippleContact = l.Contact, Recipe = l.Burst, BurstBorn = Time-(l.BurstAge ?? 0),
        }).ToArray();
        Clear();
        Frozen = true;
        snapshot.Style.Apply(config);
        config.PresetName = "";
        RefreshInk();
        planes.AddRange(lines);
        return true;
    }

    internal static void StartBurst(Plane p, ShatterEffect burst, IDalamudTextureWrap texture, Ink paint)
    {
        var b = p.Recipe!;
        var basis = p.Basis;
        var normal = basis.ToWorld(b.Normal);
        var right = basis.ToWorld(b.Right);
        var pose = new PlanePose(p.Center + basis.ToWorld(b.Center), right, Vector3.Cross(normal,right), normal);
        burst.Start(pose, b.HalfWidth, b.HalfHeight, p.Center + basis.ToWorld(b.Contact),
                    basis.ToWorld(b.Velocity), b.Strength, b.Alpha, p.BurstBorn, texture, paint, b.Seed, p.Vertical, b.Style.Dynamics, b.MirrorUv,
                    p.Translation == null ? 0 : p.RowSplit, basis.Forward);
        p.Burst = burst;
    }
}
