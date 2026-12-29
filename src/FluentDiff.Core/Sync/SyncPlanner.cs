namespace FluentDiff.Core;

// Adapted from FluentGit 2432653, GitRepository.SyncPlan / SimpleSync.
// Compare each side with a common version, not with the other side's date.
// A folder pair has no commit graph, so each file has its own last common hash.
public static class SyncPlanner
{
    public static Task<SyncPlan> CreateAsync(string leftRoot, string rightRoot, FolderResult scan,
        SyncMode mode, string stateDirectory, IReadOnlySet<int>? scope = null, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            if (scan.Cancelled) throw new InvalidOperationException("目录比较已取消，请重新比较后再同步。");
            if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            SyncIO.ValidateRoots(leftRoot, rightRoot);
            string left = FullRoot(leftRoot), right = FullRoot(rightRoot);
            var history = new SyncBaseline(left, right, stateDirectory).Read(token);

            // Detect ambiguous names across the whole scan, even if only one
            // of two colliding names made it into the selected scope.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var selected = new List<FolderRow>();
            for (int i = 0; i < scan.Rows.Count; i++)
            {
                var row = scan.Rows[i];
                token.ThrowIfCancellationRequested();
                if (!names.Add(row.RelativePath)) ambiguous.Add(row.RelativePath);
                if (scope != null && !scope.Contains(row.Id)) continue;
                // Determine emptiness from the complete pre-order scan, never
                // the filtered scope. Parents of files are created on demand.
                bool leaf = i + 1 == scan.Rows.Count || scan.Rows[i + 1].Depth <= row.Depth;
                if (!row.IsDirectory || leaf || row.Status is FolderStatus.Error or FolderStatus.Skipped or FolderStatus.Pending)
                    selected.Add(row);
            }

            var result = new SyncEntry[selected.Count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
            var classifier = new ProjectClassifier();
            var rootWarning = Restricted(left) ?? Restricted(right);
            await Parallel.ForEachAsync(Enumerable.Range(0, selected.Count), options, async (index, ct) =>
            {
                var row = selected[index];
                SyncEntry Block(string reason) => new(left, right, row, null, null, SyncAction.Skip, reason, true);
                try
                {
                    if (row.Status is FolderStatus.Error or FolderStatus.Skipped or FolderStatus.Pending)
                        result[index] = Block("无法安全同步，" + row.Detail);
                    else if (ambiguous.Contains(row.RelativePath))
                        result[index] = Block("名称重复或有大小写冲突");
                    else if (row.Kind == FileKind.Sensitive || classifier.Classify(row.RelativePath) == FileKind.Sensitive)
                        result[index] = Block("已排除敏感文件");
                    else if ((rootWarning ?? Restricted(row.RelativePath)) is string warning)
                        result[index] = Block(warning);
                    else
                    {
                        var path = row.RelativePath;
                        var a = await InspectAsync(row, left, ct).ConfigureAwait(false);
                        var b = await InspectAsync(row, right, ct).ConfigureAwait(false);
                        if (!Matches(a, left, path, row.LeftPath, row.IsDirectory && a != null ? 0 : row.LeftSize, row.LeftTime) ||
                            !Matches(b, right, path, row.RightPath, row.IsDirectory && b != null ? 0 : row.RightSize, row.RightTime) ||
                            !MatchesStatus(row.Status, a, b))
                            result[index] = Block("目录比较后文件已变化，请重新比较");
                        else if (a != null && b != null && a.Identity == b.Identity)
                            result[index] = Block("两侧指向同一文件");
                        else
                        {
                            string? basis = null;
                            if (history.Count != 0) history.TryGetValue(SyncBaseline.Key(path), out basis);
                            var (action, reason) = Suggest(mode, a?.Hash, b?.Hash, basis);
                            result[index] = new(left, right, row, a, b, action, row.IsDirectory ? "空目录，" + reason : reason);
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException || FileVerification.IsFileError(ex))
                {
                    result[index] = Block("无法安全同步，" + ex.Message);
                }
            }).ConfigureAwait(false);
            return new SyncPlan(left, right, mode, result);
        }, token);

    public static Task RecordAsync(SyncPlan plan, IReadOnlySet<int> successful, string stateDirectory,
        CancellationToken token = default) => Task.Run(() =>
    {
        SyncIO.ValidateRoots(plan.LeftRoot, plan.RightRoot);
        var baseline = new SyncBaseline(FullRoot(plan.LeftRoot), FullRoot(plan.RightRoot), stateDirectory);
        baseline.Update(plan.Entries, successful, token);
    }, token);

    private static string FullRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static Task<SyncStamp?> InspectAsync(FolderRow row, string root, CancellationToken token) =>
        row.IsDirectory ? SyncIO.InspectEmptyAsync(root, row.RelativePath, token)
                        : SyncIO.InspectAsync(root, row.RelativePath, token);

    private static string? Restricted(string path)
    {
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part.ToLowerInvariant() is ".git" or ".hg" or ".svn")
                return "已排除版本管理目录和元数据";
            if (part.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                return "已排除备份文件";
            if (part.Equals(".ssh", StringComparison.OrdinalIgnoreCase))
                return "已排除敏感目录";
        }
        return null;
    }

    private static bool Matches(SyncStamp? stamp, string root, string relative, string? original, long? size, DateTime? time)
    {
        if (stamp == null) return original == null && size == null && time == null;
        if (original == null || stamp.Length != size || stamp.LastWriteUtc != time?.ToUniversalTime()) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Path.GetFullPath(Path.Combine(root, relative)).Equals(Path.GetFullPath(original), comparison);
    }

    private static bool MatchesStatus(FolderStatus status, SyncStamp? left, SyncStamp? right) => status switch
    {
        FolderStatus.LeftOnly => left != null && right == null,
        FolderStatus.RightOnly => right != null && left == null,
        FolderStatus.Same or FolderStatus.Directory => left != null && right != null && left.Hash == right.Hash,
        FolderStatus.Different => left != null && right != null && left.Hash != right.Hash,
        _ => false
    };

    private static (SyncAction Action, string Reason) Suggest(SyncMode mode, string? left, string? right, string? basis)
    {
        if (left == right) return (SyncAction.Skip, "内容相同");
        if (mode == SyncMode.Manual) return (SyncAction.Skip, "手动模式，请选择操作");
        if (mode == SyncMode.LeftToRight && left == null || mode == SyncMode.RightToLeft && right == null)
            return (SyncAction.Skip, "仅目标侧存在，单向更新时保留");
        if (left == null || right == null)
        {
            if (basis != null)
                return (SyncAction.Conflict, left == null ? "左侧已删除，请选择保留或恢复" : "右侧已删除，请选择保留或恢复");
            return left != null ? (SyncAction.CopyToRight, "仅左侧存在，新增到右侧")
                                : (SyncAction.CopyToLeft, "仅右侧存在，新增到左侧");
        }
        if (mode == SyncMode.LeftToRight) return (SyncAction.CopyToRight, "单向更新，以左侧覆盖右侧");
        if (mode == SyncMode.RightToLeft) return (SyncAction.CopyToLeft, "单向更新，以右侧覆盖左侧");
        if (basis == null || basis == SyncBaseline.Deleted)
            return (SyncAction.Conflict, "内容不同，没有共同版本，请选择方向");
        if (left == basis) return (SyncAction.CopyToLeft, "仅右侧有修改，更新左侧");
        if (right == basis) return (SyncAction.CopyToRight, "仅左侧有修改，更新右侧");
        return (SyncAction.Conflict, "两侧均有修改，请选择方向");
    }
}
