namespace FluentDiff.Core;

public static class FolderComparer
{
    // The returned snapshot survives cancellation. All enumeration, open calls
    // and synchronous metadata requests run on worker threads, including UNC.
    public static Task<FolderResult> CompareAsync(string left, string right,
        IProgress<FolderBatch>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => new Scan(progress, cancellationToken).RunAsync(left, right));

    // Only a batch summary can discard filtered files permanently. Desktop
    // comparisons keep their full snapshot for re-filtering and sync preview.
    internal static Task<FolderResult> CompareFilteredAsync(string left, string right,
        PathFilter filter, CancellationToken token) =>
        Task.Run(() => new Scan(null, token, filter).RunAsync(left, right), token);

    public static Task<FolderRow> CompareFilesAsync(string left, string right, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pair = new Pair(Entry.Root(left), Entry.Root(right));
            var row = pair.Row(0);
            if (row.Status == FolderStatus.Directory)
                return row with { Status = FolderStatus.Error, Detail = "请指定文件而非目录" };
            if (row.Status != FolderStatus.Pending) return row;
            var kinds = new ProjectClassifier();
            kinds.Detect(row.RelativePath);
            return await FileVerification.VerifyAsync(row with { Kind = kinds.Classify(row.RelativePath) }, cancellationToken);
        }, cancellationToken);

    private sealed class Scan(IProgress<FolderBatch>? progress, CancellationToken token, PathFilter? filter = null)
    {
        private readonly List<FolderRow> _rows = [];
        private readonly ProjectClassifier _project = new();
        private readonly List<FolderRow> _batch = [];
        private readonly Lock _gate = new();
        private long _reported = Environment.TickCount64;
        private int _verified;

        internal async Task<FolderResult> RunAsync(string left, string right)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                Walk(new Pair(Entry.Root(left), Entry.Root(right), Depth: -1));
                // Project markers can occur at the very end of either tree.
                // Classify only after the union of both sets is known.
                var pending = new List<FolderRow>();
                for (int i = 0; i < _rows.Count; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    var row = _rows[i];
                    if (row.IsDirectory) continue;
                    var kind = _project.Classify(row.RelativePath);
                    if (kind != row.Kind)
                    {
                        row = _rows[i] = row with { Kind = kind };
                        Report(row);
                    }
                    if (row.Status == FolderStatus.Pending) pending.Add(row);
                }
                Flush();
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
                await Parallel.ForEachAsync(pending, options, async (row, ct) =>
                {
                    var result = await FileVerification.VerifyAsync(row, ct);
                    lock (_gate)
                    {
                        _rows[result.Id] = result;
                        ++_verified;
                        Report(result);
                    }
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            Flush();
            return new FolderResult(_rows, _project.Types, token.IsCancellationRequested);
        }

        private void Report(FolderRow row)
        {
            if (progress is null) return;
            _batch.Add(row);
            if (_batch.Count >= 256 || Environment.TickCount64 - _reported >= 80) Flush();
        }

        private void Flush()
        {
            if (_batch.Count == 0) return;
            progress!.Report(new FolderBatch(_batch.ToArray(), _rows.Count, _verified));
            _batch.Clear();
            _reported = Environment.TickCount64;
        }

        private void Walk(Pair root)
        {
            var work = new Stack<Pair>();
            work.Push(root);
            while (work.TryPop(out var pair))
            {
                token.ThrowIfCancellationRequested();
                var row = pair.Row(_rows.Count);
                bool isRoot = pair.Depth < 0;
                // A nonmatching directory may still contain matching children.
                // Keep unresolved entries and links so they cannot hide errors.
                if (filter != null && !isRoot && !row.IsDirectory &&
                    row.Status is FolderStatus.Pending or FolderStatus.LeftOnly or FolderStatus.RightOnly &&
                    !filter.Matches(row.RelativePath, false)) continue;
                if (isRoot && row.Status == FolderStatus.Pending)
                    row = row with { Status = FolderStatus.Error, Detail = "请选择两个目录" };
                if (row.IsDirectory && row.Status is FolderStatus.Directory or FolderStatus.LeftOnly or FolderStatus.RightOnly)
                {
                    try
                    {
                        // A partial enumeration never proves the other side is
                        // missing. Commit no descendants until both walks finish.
                        var entries = Children(pair, isRoot ? "" : row.RelativePath, token);
                        for (int i = entries.Count - 1; i >= 0; --i) work.Push(entries[i]);
                    }
                    catch (Exception e) when (FileVerification.IsFileError(e))
                    {
                        row = row with { Status = FolderStatus.Error, Detail = $"目录未完整读取，请重试。{e.Message}" };
                    }
                }
                if (isRoot)
                {
                    if (row.Status == FolderStatus.Directory) continue;
                    row = row with { RelativePath = ".", Depth = 0, IsDirectory = true };
                }
                else if (!row.IsDirectory && row.Status is not (FolderStatus.Error or FolderStatus.Skipped))
                {
                    _project.Detect(row.RelativePath);
                }
                _rows.Add(row);
                Report(row);
            }
        }
    }

    private sealed record Entry(string Name, string Path, bool Directory, bool Link,
        long? Size, DateTime? Time, string? Error)
    {
        internal static Entry Root(string path)
        {
            try
            {
                return Read(new FileInfo(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path))));
            }
            catch (Exception e) when (FileVerification.IsFileError(e))
            {
                return new Entry(path, path, false, false, null, null, e.Message);
            }
        }

        internal static Entry Read(FileSystemInfo info)
        {
            try
            {
                var flags = info.Attributes;
                if (flags == (FileAttributes)(-1)) throw new IOException($"路径不可用。{info.FullName}");
                bool directory = (flags & FileAttributes.Directory) != 0;
                bool link = (flags & FileAttributes.ReparsePoint) != 0;
                return new Entry(info.Name, info.FullName, directory, link,
                    directory || link ? null : ((FileInfo)info).Length, info.LastWriteTime, null);
            }
            catch (Exception e) when (FileVerification.IsFileError(e))
            {
                return new Entry(info.Name, info.FullName, info is DirectoryInfo, false, null, null, e.Message);
            }
        }
    }

    private sealed record Pair(Entry? Left, Entry? Right, string Parent = "", int Depth = 0, string? Conflict = null)
    {
        public string Name => (Left ?? Right!).Name;
        public bool IsDirectory => Left?.Directory == true || Right?.Directory == true;

        internal FolderRow Row(int id)
        {
            var relative = Parent.Length == 0 ? Name : Parent + "/" + Name;
            var error = Conflict ?? Left?.Error ?? Right?.Error;
            (FolderStatus status, string detail) =
                error != null ? (FolderStatus.Error, error) :
                Left?.Link == true || Right?.Link == true ? (FolderStatus.Skipped, "重解析点或链接，未跟随") :
                Left == null ? (FolderStatus.RightOnly, "另一侧无对应项") :
                Right == null ? (FolderStatus.LeftOnly, "另一侧无对应项") :
                Left.Directory != Right.Directory ? (FolderStatus.Error, "同名文件与目录类型冲突") :
                IsDirectory ? (FolderStatus.Directory, "已列出目录内容") :
                (FolderStatus.Pending, "等待核验文件内容");
            return new FolderRow(id, Depth, relative, Left?.Path, Right?.Path,
                Left?.Size, Right?.Size, Left?.Time, Right?.Time, IsDirectory, status, detail, FileKind.Other);
        }
    }

    private static List<Entry> ListDirectory(Entry? entry, CancellationToken token)
    {
        var result = new List<Entry>();
        if (entry == null) return result;
        if ((File.GetAttributes(entry.Path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("目录已变为重解析点。");
        // The overload without EnumerationOptions includes hidden and system
        // entries and throws on access failures instead of silently ignoring them.
        foreach (var info in new DirectoryInfo(entry.Path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            result.Add(Entry.Read(info));
        }
        return result;
    }

    private static List<Pair> Children(Pair parent, string path, CancellationToken token)
    {
        var left = ListDirectory(parent.Left, token);
        var right = ListDirectory(parent.Right, token).ToDictionary(e => e.Name, StringComparer.Ordinal);
        var pairs = new List<Pair>(Math.Max(left.Count, right.Count));
        int depth = parent.Depth + 1;

        var missing = new List<Entry>();
        foreach (var a in left)
        {
            token.ThrowIfCancellationRequested();
            if (right.Remove(a.Name, out var b)) pairs.Add(new Pair(a, b, path, depth));
            else missing.Add(a);
        }

        if (missing.Count != 0 || right.Count != 0)
        {
            var ignoreCase = StringComparer.OrdinalIgnoreCase;
            var exact = pairs.Select(p => p.Name).ToHashSet(ignoreCase);
            var aGroups = missing.ToLookup(e => e.Name, ignoreCase);
            var bGroups = right.Values.ToLookup(e => e.Name, ignoreCase);
            bool? caseSensitive = null;
            bool checkedCase = false;
            foreach (var key in aGroups.Select(g => g.Key).Union(bGroups.Select(g => g.Key), ignoreCase))
            {
                token.ThrowIfCancellationRequested();
                var a = aGroups[key];
                var b = bGroups[key];
                string? conflict = null;
                if (exact.Contains(key) || a.Count() > 1 || b.Count() > 1)
                    conflict = "存在大小写冲突，无法唯一配对";
                else if (a.Any() && b.Any())
                {
                    if (!checkedCase)
                    {
                        caseSensitive = FileVerification.IsCaseSensitive(parent.Left!.Path) |
                                        FileVerification.IsCaseSensitive(parent.Right!.Path);
                        checkedCase = true;
                    }
                    if (caseSensitive == false)
                    {
                        pairs.Add(new Pair(a.First(), b.First(), path, depth));
                        continue;
                    }
                    if (caseSensitive == null) conflict = "无法确认目录大小写规则，请重试";
                }
                foreach (var e in a) pairs.Add(new Pair(e, null, path, depth, conflict));
                foreach (var e in b) pairs.Add(new Pair(null, e, path, depth, conflict));
            }
        }

        pairs.Sort(static (a, b) =>
        {
            int order = b.IsDirectory.CompareTo(a.IsDirectory);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
        });
        return pairs;
    }
}
