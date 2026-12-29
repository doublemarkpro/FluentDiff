namespace FluentDiff.Core;

public enum FolderStatus { Pending, Same, Different, LeftOnly, RightOnly, Error, Skipped, Directory }

public enum FileKind { Other, Project, Intermediate, Firmware, Map, Log, Sensitive }

// Id is a zero-based index in pre-order. A logical path uses '/' and the paired
// parent's spelling. Only the two absolute paths are used for actual file I/O.
public sealed record FolderRow(
    int Id, int Depth, string RelativePath, string? LeftPath, string? RightPath,
    long? LeftSize, long? RightSize, DateTime? LeftTime, DateTime? RightTime,
    bool IsDirectory, FolderStatus Status, string Detail, FileKind Kind)
{
    public bool IsIntermediate => Kind == FileKind.Intermediate
        && Status is not (FolderStatus.Error or FolderStatus.Skipped);
}

// Progress is a delta, never a snapshot of the whole tree. Replace rows by Id.
// Verified counts completed byte comparisons, including failed attempts.
public sealed record FolderBatch(IReadOnlyList<FolderRow> Rows, int Scanned, int Verified);

public sealed record FolderResult(
    IReadOnlyList<FolderRow> Rows, IReadOnlyList<string> ProjectTypes, bool Cancelled);
