using WorldLyrics.Rendering;

namespace WorldLyrics.Gallery;

internal sealed record ImageItem(string FullPath, string DisplayName, long Length, long LastWriteUtcTicks);

internal sealed class ImageCatalog : IDisposable
{
    internal const int MaxIndexed = 2048;
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif",
    };

    private List<ImageItem> items = [];
    private sealed record ScanResult(List<ImageItem> Items, string Status);
    private Task<ScanResult>? scan;
    private CancellationTokenSource? stop;
    internal int Revision { get; private set; }
    internal int TargetRevision { get; private set; }
    private int previous = -1;
    private readonly List<int> shuffleBag = [];
    private int sequentialCursor;
    private string activeDirectory = "";
    private bool activeSubdirectories;

    public IReadOnlyList<ImageItem> Items => items;
    public string ActiveDirectory => activeDirectory;
    internal bool ScanPending => scan != null;
    public string Status { get; private set; } = "请先指定一个本地图片文件夹。";

    internal static bool IsRejectedUri(string path) =>
        IsWebUri(path) || (!string.IsNullOrWhiteSpace(path) && !LocalFiles.TryResolveLocalPath(path, out _));

    private static bool IsWebUri(string path) =>
        path.Contains("://", StringComparison.Ordinal) ||
        path.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase);

    public void Refresh(string? directory, bool includeSubdirectories = false)
    {
        BeginRefresh(directory, includeSubdirectories);
        Publish(Scan(activeDirectory, includeSubdirectories, CancellationToken.None));
    }

    internal void RefreshAsync(string? directory, bool recursive)
    {
        BeginRefresh(directory, recursive);
        string root = activeDirectory;
        if (root.Length == 0 || IsRejectedUri(root))
        {
            Publish(Scan(root, recursive, CancellationToken.None));
            return;
        }
        stop = new();
        var token = stop.Token;
        Status = "正在扫描图库…";
        scan = Task.Run(() => Scan(root, recursive, token), token);
    }

    private void BeginRefresh(string? directory, bool recursive)
    {
        CancelScan();
        string next = (directory ?? "").Trim();
        bool targetChanged = !string.Equals(activeDirectory, next, StringComparison.OrdinalIgnoreCase) ||
                             activeSubdirectories != recursive || next.Length == 0;
        activeDirectory = next;
        activeSubdirectories = recursive;
        if (targetChanged)
        {
            items = [];
            shuffleBag.Clear();
            sequentialCursor = 0;
            previous = -1;
            TargetRevision++;
        }
        Revision++;
    }

    internal void Poll()
    {
        if (scan is not { IsCompleted: true } done) return;
        scan = null;
        stop!.Dispose();
        stop = null;
        try { Publish(done.GetAwaiter().GetResult()); }
        catch (Exception ex) { Status = $"图库扫描失败：{ex.Message}"; }
    }

    private void Publish(ScanResult result)
    {
        items = result.Items;
        Status = result.Status;
        shuffleBag.Clear();
        sequentialCursor = 0;
        previous = -1;
        Revision++;
    }

    private void CancelScan()
    {
        if (stop == null) return;
        var retired = stop;
        retired.Cancel();
        _ = scan!.ContinueWith(t => { _ = t.Exception; retired.Dispose(); }, TaskScheduler.Default);
        stop = null;
        scan = null;
    }

    private static ScanResult Scan(string directory, bool recursive, CancellationToken token)
    {
        if (directory.Length == 0) return new([], "请先指定一个本地图片文件夹。");
        if (IsWebUri(directory) || !LocalFiles.TryResolveLocalPath(directory, out var root))
            return new([], "仅支持本地磁盘文件夹路径，不支持网络共享或链接 (URI)。");
        List<ImageItem> found = [];
        int visited = 0, skipped = 0;
        const int maxDepth = 8, maxVisits = 16384;
        try
        {
            if (!Directory.Exists(root)) return new([], "指定的文件夹不存在。");
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((root, 0));
            while (visited < maxVisits && found.Count < MaxIndexed && pending.TryPop(out var current))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var chain = new LocalFiles.DirectoryChain(current.Path);
                    using var entries = new DirectoryInfo(current.Path).EnumerateFileSystemInfos().GetEnumerator();
                    while (visited < maxVisits && found.Count < MaxIndexed && entries.MoveNext())
                    {
                        visited++;
                        token.ThrowIfCancellationRequested();
                        var entry = entries.Current;
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if (entry is DirectoryInfo)
                        {
                            if (recursive && current.Depth < maxDepth) pending.Push((entry.FullName, current.Depth + 1));
                            continue;
                        }
                        if (!SupportedExtensions.Contains(entry.Extension)) continue;
                        try
                        {
                            using var file = LocalFiles.OpenEntry(entry.FullName, false);
                            if (!LocalFiles.IsPlain(file, false)) { skipped++; continue; }
                            long length = RandomAccess.GetLength(file);
                            if (length is < 12 or > ImageDecoder.MaxFileBytes) { skipped++; continue; }
                            found.Add(new(entry.FullName, Path.GetRelativePath(root, entry.FullName), length,
                                File.GetLastWriteTimeUtc(file).Ticks));
                        }
                        catch (Exception ex) when (Recoverable(ex)) { skipped++; }
                    }
                }
                catch (Exception ex) when (current.Depth > 0 && Recoverable(ex)) { skipped++; }
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { return new([], "图片目录不可读或包含符号链接/目录联接。"); }
        found.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return new(found, $"已索引 {found.Count} 张本地图片（跳过 {skipped} 项）。");
    }

    public void Dispose() => CancelScan();

    public ImageItem? Next(bool randomOrder)
    {
        if (items.Count == 0) return null;
        if (!randomOrder)
        {
            previous = sequentialCursor;
            var item = items[previous];
            sequentialCursor = (sequentialCursor + 1) % items.Count;
            return item;
        }

        if (shuffleBag.Count == 0)
        {
            for (int i = 0; i < items.Count; i++) shuffleBag.Add(i);
            for (int i = shuffleBag.Count - 1; i > 0; i--)
            {
                int j = Random.Shared.Next(i + 1);
                (shuffleBag[i], shuffleBag[j]) = (shuffleBag[j], shuffleBag[i]);
            }
            if (items.Count > 1 && shuffleBag[^1] == previous)
                (shuffleBag[0], shuffleBag[^1]) = (shuffleBag[^1], shuffleBag[0]);
        }

        int last = shuffleBag.Count - 1;
        int picked = shuffleBag[last];
        shuffleBag.RemoveAt(last);
        previous = picked;
        return items[picked];
    }

    public bool NeedsRefresh(string? directory, bool includeSubdirectories) =>
        !string.Equals(activeDirectory, (directory ?? "").Trim(), StringComparison.OrdinalIgnoreCase) ||
        activeSubdirectories != includeSubdirectories;

    private static bool Recoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException;
}
