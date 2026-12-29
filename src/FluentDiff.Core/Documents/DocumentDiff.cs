namespace FluentDiff.Core;

public enum DocumentKind { Archive, Table, Json, Xml }

public enum DocumentChange { Same, Changed, LeftOnly, RightOnly }

public sealed record DocumentRow(string Group, string Path, string? Left, string? Right,
    DocumentChange Change, string Detail = "");

public sealed record DocumentDiff(DocumentKind Kind, IReadOnlyList<DocumentRow> Rows, string Note = "");

public static class DocumentLabels
{
    public static string Caption(this DocumentChange change) => change switch
    {
        DocumentChange.Changed => "不同", DocumentChange.LeftOnly => "仅左",
        DocumentChange.RightOnly => "仅右", _ => "相同"
    };
}
