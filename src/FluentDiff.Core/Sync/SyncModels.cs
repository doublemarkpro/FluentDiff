namespace FluentDiff.Core;

public enum SyncMode { TwoWay, LeftToRight, RightToLeft, Manual }
public enum SyncAction { Skip, Conflict, CopyToRight, CopyToLeft, DeleteLeft, DeleteRight }

public sealed record SyncStamp(long Length, DateTime LastWriteUtc, string Hash, string Identity);

public sealed record SyncEntry(string LeftRoot, string RightRoot, FolderRow Row, SyncStamp? Left,
    SyncStamp? Right, SyncAction Action, string Reason, bool Blocked=false)
{
    public bool Equal => Left!=null && Right!=null && Left.Hash==Right.Hash;
    public bool Planned => Action is not (SyncAction.Skip or SyncAction.Conflict);
    public bool Deleting => Action is SyncAction.DeleteLeft or SyncAction.DeleteRight;
    public bool Overwrites => Action==SyncAction.CopyToLeft && Left!=null || Action==SyncAction.CopyToRight && Right!=null;
    public bool Allows(SyncAction choice) => choice==SyncAction.Skip || !Blocked && choice switch
    {
        SyncAction.CopyToRight => Left!=null&&!Equal&&(!Row.IsDirectory||Right==null),
        SyncAction.CopyToLeft => Right!=null&&!Equal&&(!Row.IsDirectory||Left==null),
        SyncAction.DeleteLeft => Left!=null&&!Row.IsDirectory,
        SyncAction.DeleteRight => Right!=null&&!Row.IsDirectory,
        _ => false
    };
}

public sealed record SyncPlan(string LeftRoot, string RightRoot, SyncMode Mode, IReadOnlyList<SyncEntry> Entries);
