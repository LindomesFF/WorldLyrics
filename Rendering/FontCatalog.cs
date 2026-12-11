using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using static WorldLyrics.Rendering.LocalFiles;

namespace WorldLyrics.Rendering;

internal sealed class FontCatalog : IDisposable
{
    internal const string LocalPrefix = "[本地] ";
    internal const long MaxFileBytes = 30L * 1024 * 1024;
    internal const int MaxFiles = 32;
    private readonly object gate = new();
    private PrivateFontCollection collection = new();
    private Dictionary<string, FontFamily> local = new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;
    public string DirectoryPath { get; }
    public string[] Choices { get; private set; } = [];
    public string Status { get; private set; } = "";

    public FontCatalog(string configDirectory)
    {
        DirectoryPath = Path.Combine(configDirectory, "fonts");
        Refresh();
    }

    public void Refresh()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var next = new PrivateFontCollection();
            var families = new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0, loaded = 0, inspected = 0;
            try
            {
                using var parent = new DirectoryChain(Path.GetDirectoryName(DirectoryPath)!);
                Directory.CreateDirectory(DirectoryPath);
                // Hold the actual directory and files against replacement while GDI+ opens their paths.
                using var directory = OpenEntry(DirectoryPath, directory: true);
                if (!IsPlain(directory, directory: true)) throw new IOException("目录不可读或为链接");
                foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.TopDirectoryOnly))
                {
                    if (++inspected > 256) { skipped++; break; }
                    var ext = Path.GetExtension(path);
                    if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (loaded >= MaxFiles) { skipped++; continue; }
                        using var file = OpenEntry(path, directory: false);
                        if (!IsPlain(file, directory: false) || !ValidFontHeader(file))
                        { skipped++; continue; }
                        // GDI+ can silently accept a damaged file and expose no families.
                        using var probe = new PrivateFontCollection();
                        probe.AddFontFile(path);
                        var detected = probe.Families;
                        foreach (var family in detected) family.Dispose();
                        if (detected.Length == 0) { skipped++; continue; }
                        next.AddFontFile(path);
                        loaded++;
                    }
                    catch (Exception e) when (Recoverable(e)) { skipped++; }
                }
                foreach (var family in next.Families)
                    if (!families.TryAdd(LocalPrefix + family.Name, family)) family.Dispose();
                Status = $"已加载 {families.Count} 个本地字体族，跳过 {skipped} 个文件。";
            }
            catch (Exception e) when (Recoverable(e))
            {
                Status = $"无法读取字体目录：{e.Message}";
            }
            foreach (var family in local.Values) family.Dispose();
            collection.Dispose();
            collection = next;
            local = families;
            var installed = new List<string>();
            try
            {
                using var system = new InstalledFontCollection();
                foreach (var family in system.Families)
                    using (family) installed.Add(family.Name);
            }
            catch (Exception e) when (Recoverable(e)) { installed.Add(VisualStyle.DefaultFont); }
            Choices = local.Keys.Order().Concat(installed.Distinct().Order()).ToArray();
        }
    }

    private static bool ValidFontHeader(SafeFileHandle file)
    {
        long size = RandomAccess.GetLength(file);
        if (size is < 12 or > MaxFileBytes) return false;
        Span<byte> header = stackalloc byte[12];
        if (RandomAccess.Read(file, header, 0) != header.Length) return false;
        uint signature = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (signature is not (0x00010000 or 0x4f54544f or 0x74727565)) return false; // TrueType or OpenType
        int count = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
        int end = 12 + 16 * count;
        if (count == 0 || end > size) return false;
        byte[] tables = new byte[end - 12];
        if (RandomAccess.Read(file, tables, 12) != tables.Length) return false;
        for (int i = 0; i < tables.Length; i += 16)
        {
            long offset = BinaryPrimitives.ReadUInt32BigEndian(tables.AsSpan(i + 8));
            long length = BinaryPrimitives.ReadUInt32BigEndian(tables.AsSpan(i + 12));
            if (offset < end || offset + length > size) return false;
        }
        return true;
    }

    // Keep both native families and their collection alive until GDI+ has finished drawing.
    internal T WithFonts<T>(string main, string translation, float scale, FontStyle style, Func<Font, Font, T> draw)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var primary = Resolve(main, TextRaster.Em, style);
            using var secondary = Resolve(translation.Length == 0 ? main : translation, TextRaster.Em * scale, style);
            try { return draw(primary, secondary); }
            catch (Exception e) when (Recoverable(e))
            {
                using var first = Default(TextRaster.Em, style);
                using var second = Default(TextRaster.Em * scale, style);
                return draw(first, second);
            }
        }
    }

    private Font Resolve(string name, float size, FontStyle style)
    {
        try
        {
            if (local.TryGetValue(name, out var family)) return new Font(family, size, style, GraphicsUnit.Pixel);
            if (!name.StartsWith(LocalPrefix, StringComparison.Ordinal))
            {
                using var system = new FontFamily(name);
                return new Font(system, size, style, GraphicsUnit.Pixel);
            }
        }
        catch (Exception e) when (Recoverable(e)) { }
        return Default(size, style);
    }

    private static Font Default(float size, FontStyle style) => new(VisualStyle.DefaultFont, size, style, GraphicsUnit.Pixel);
    private static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or ExternalException or OutOfMemoryException or NotSupportedException;

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var family in local.Values) family.Dispose();
            collection.Dispose();
        }
    }
}
