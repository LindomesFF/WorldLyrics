using System.Buffers.Binary;
using System.Drawing;
using System.Runtime.InteropServices;
using Dalamud.Interface.Textures.TextureWraps;

namespace WorldLyrics.Rendering;

internal sealed class ParticleCatalog(string pluginDirectory, Func<int, int, byte[], IDalamudTextureWrap>? upload = null) : IDisposable
{
    private static readonly uint[] CrcTable = BuildCrcTable();
    internal const int Limit = 32, MaxBytes = 1024 * 1024, MaxSide = 128;
    internal string DirectoryPath { get; } = Path.Combine(pluginDirectory, "particles");
    private readonly string parentDirectory = pluginDirectory;
    internal sealed record Image(int Width, int Height, byte[] Pixels);
    private sealed class Entry(Image image)
    {
        public readonly Image Image = image;
        public IDalamudTextureWrap? Texture;
        public bool Attempted;
    }
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<string> Names => entries.Keys;
    internal bool Contains(string name) => entries.ContainsKey(name);
    public string Status { get; private set; } = "";

    public void Refresh()
    {
        Dispose();
        int skipped = 0, inspected = 0;
        try
        {
            using var parent = new LocalFiles.DirectoryChain(parentDirectory);
            Directory.CreateDirectory(DirectoryPath);
            using var dir = LocalFiles.OpenEntry(DirectoryPath, true);
            if (!LocalFiles.IsPlain(dir, true)) throw new IOException();
            foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*", SearchOption.TopDirectoryOnly))
            {
                if (++inspected > 256) { skipped++; break; }
                if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileName(path);
                if (entries.Count == Limit || !DynamicStyle.PlainPngName(name)) { skipped++; continue; }
                try
                {
                    using var file = LocalFiles.OpenEntry(path, false);
                    if (!LocalFiles.IsPlain(file, false)) throw new InvalidDataException();
                    long length = RandomAccess.GetLength(file);
                    if (length is < 45 or > MaxBytes) throw new InvalidDataException();
                    using var stream = new FileStream(file, FileAccess.Read);
                    byte[] bytes = new byte[(int)length];
                    stream.ReadExactly(bytes);
                    entries.Add(name, Decode(bytes));
                }
                catch (Exception ex) when (Recoverable(ex)) { skipped++; }
            }
            Status = $"已加载 {entries.Count}/{Limit} 张贴图，跳过 {skipped} 个文件。";
        }
        catch (Exception ex) when (Recoverable(ex)) { Status = "粒子目录不可用，使用圆形光点。"; }
    }

    private static bool Recoverable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or ExternalException or OutOfMemoryException or NotSupportedException;

    // Only pass verified PNG image chunks to GDI+. Metadata, profiles and extra animation frames are unnecessary.
    private static Entry Decode(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes.StartsWith(signature)) throw new InvalidDataException();
        using var image = new MemoryStream();
        image.Write(signature);
        bytes = bytes[8..];
        bool first = true, data = false, ended = false;
        while (bytes.Length >= 12)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(bytes);
            if (size < 0 || size > bytes.Length - 12) throw new InvalidDataException();
            var type = bytes.Slice(4, 4);
            var payload = bytes.Slice(8, size);
            uint crc = uint.MaxValue;
            foreach (byte b in bytes.Slice(4, size + 4))
                crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ b)];
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(bytes[(8 + size)..])) throw new InvalidDataException();
            bool header = type.SequenceEqual("IHDR"u8);
            if (first != header || header && (size != 13 || BinaryPrimitives.ReadUInt32BigEndian(payload) is 0 or > MaxSide ||
                BinaryPrimitives.ReadUInt32BigEndian(payload[4..]) is 0 or > MaxSide ||
                !ValidPixelFormat(payload))) throw new InvalidDataException();
            first = false;
            bool pixels = type.SequenceEqual("IDAT"u8);
            ended = type.SequenceEqual("IEND"u8);
            if (header || pixels || ended || type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8))
                image.Write(bytes[..(12 + size)]);
            else if ((type[0] & 0x20) == 0) throw new InvalidDataException();
            data |= pixels;
            bytes = bytes[(12 + size)..];
            if (ended)
            {
                if (size != 0 || !bytes.IsEmpty) throw new InvalidDataException();
                break;
            }
        }
        if (!data || !ended) throw new InvalidDataException();
        image.Position = 0;
        using var bitmap = new Bitmap(image);
        var rgba = new byte[bitmap.Width * bitmap.Height * 4];
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
        {
            var c = bitmap.GetPixel(x, y);
            int i = (y * bitmap.Width + x) * 4;
            rgba[i] = c.R; rgba[i+1] = c.G; rgba[i+2] = c.B; rgba[i+3] = c.A;
        }
        return new(new(bitmap.Width, bitmap.Height, rgba));
    }

    private static bool ValidPixelFormat(ReadOnlySpan<byte> header)
    {
        byte depth = header[8];
        return header[10] == 0 && header[11] == 0 && header[12] <= 1 && header[9] switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => depth is 8 or 16,
            _ => false,
        };
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = value;
        }
        return table;
    }

    // Capture immutable decoded pixels on the draw thread before queuing a raster job.
    internal Image? FindImage(string name) => entries.TryGetValue(name, out var entry) ? entry.Image : null;

    internal IDalamudTextureWrap? Get(string name)
    {
        if (upload == null || !entries.TryGetValue(name, out var entry)) return null;
        if (!entry.Attempted)
        {
            entry.Attempted = true;
            try { entry.Texture = upload(entry.Image.Width, entry.Image.Height, entry.Image.Pixels); }
            catch (Exception) { Status = "贴图上传失败，使用圆形光点。"; }
        }
        return entry.Texture;
    }

    public void Dispose()
    {
        foreach (var item in entries.Values) item.Texture?.Dispose();
        entries.Clear();
    }
}
