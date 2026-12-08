using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace WorldLyrics;

internal static class StyleShare
{
    internal const string Prefix = "WL2:";
    internal const int MaxBytes = 8192;
    internal static readonly JsonSerializerOptions Options = StrictOptions();
    private static readonly JsonSerializerOptions Legacy = StrictOptions(true);
    internal static readonly JsonSerializerOptions Previous = StrictOptions(previous: true);
    private static JsonSerializerOptions StrictOptions(bool legacy = false, bool previous = false) => new()
    {
        IncludeFields = true, // Vector3.X/Y/Z are fields.
        MaxDepth = 16,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { info =>
            {
                if (info.Kind != JsonTypeInfoKind.Object) return;
                if (legacy && info.Type == typeof(VisualStyle))
                {
                    var dynamics = info.Properties.Single(p => p.Name == nameof(VisualStyle.Dynamics));
                    info.Properties.Remove(dynamics);
                }
                if (previous && info.Type == typeof(DynamicStyle))
                    foreach (var field in info.Properties.Where(p => p.Name is nameof(DynamicStyle.PlaneCurvature)
                        or nameof(DynamicStyle.EntryFlash) or nameof(DynamicStyle.RippleSpeed) or nameof(DynamicStyle.OwnSweepColor)).ToArray())
                        info.Properties.Remove(field);
                foreach (var property in info.Properties)
                    property.IsRequired = !(info.Type == typeof(RasterStyle) && property.Name == nameof(RasterStyle.Rainbow) ||
                        (info.Type == typeof(Rendering.SceneLine) || info.Type == typeof(Rendering.PortraitCard)) &&
                            property.Name is nameof(Rendering.SceneLine.Pattern) or nameof(Rendering.SceneLine.ModeScale) ||
                        info.Type == typeof(Rendering.BurstRecipe) && property.Name == nameof(Rendering.BurstRecipe.MirrorUv));
            } },
        },
    };

    internal static ReadOnlySpan<byte> TrimUtf8(this ReadOnlySpan<byte> text)
    {
        while (Rune.DecodeFromUtf8(text, out var first, out int n) == System.Buffers.OperationStatus.Done && Rune.IsWhiteSpace(first))
            text = text[n..];
        while (Rune.DecodeLastFromUtf8(text, out var last, out int n) == System.Buffers.OperationStatus.Done && Rune.IsWhiteSpace(last))
            text = text[..^n];
        return text;
    }

    internal static string Export(Configuration config)
    {
        var code = Prefix + JsonSerializer.Serialize(VisualStyle.Capture(config).Checked(), Options);
        return System.Text.Encoding.UTF8.GetByteCount(code) <= MaxBytes ? code : throw new FormatException();
    }

    internal static bool TryImport(ReadOnlySpan<byte> code, Configuration config, out string message)
    {
        if (code.Length > MaxBytes || (code = code.TrimUtf8()).IsEmpty)
        {
            message = "分享码为空或超过 8 KiB。";
            return false;
        }
        bool legacy = code.StartsWith("WL1:"u8);
        if (!legacy && !code.StartsWith("WL2:"u8))
        {
            message = "无法识别分享码版本，支持 WL1 和 WL2 分享码。";
            return false;
        }
        try
        {
            VisualStyle? style;
            try { style = JsonSerializer.Deserialize<VisualStyle>(code[Prefix.Length..], legacy ? Legacy : Options)?.Checked(); }
            catch (JsonException) when (!legacy)
            {
                style = JsonSerializer.Deserialize<VisualStyle>(code[Prefix.Length..], Previous)?.Checked()?.UpgradeAppearance();
            }
            if (style == null) throw new FormatException();
            if (legacy)
            {
                if (style.EntryEffect == EntryEffect.Custom) throw new FormatException();
                style = style.WithLegacyInteraction();
            }
            style.Apply(config);
            config.PresetName = "";
            message = "已应用分享风格，可输入名称保存为预设。";
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            message = "分享码格式、字段或数值无效。";
            return false;
        }
    }
}
