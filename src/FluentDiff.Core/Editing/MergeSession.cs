namespace FluentDiff.Core;

/// <summary>Two editable in-memory sources with one chronological history. Performs no file I/O.</summary>
public sealed partial class MergeSession
{
    public const int MaxHistoryEntries = 200;
    public const long MaxHistoryBytes = 128L * 1024 * 1024;

    // History follows document identity, including when the two panes swap.
    private sealed class Document(string text)
    {
        public string Text { get; private set; } = text;
        private string saved = text;
        public bool Dirty => !ReferenceEquals(Text, saved);
        public void Set(string value) => Text = value == saved ? saved : value;
        public void MarkSaved() => saved = Text;
        public Document Fork() => new(saved) { Text = this.Text };
    }

    private sealed record Change(Document Side, int Start, string Before, string After)
    {
        public long Bytes => ((long)Before.Length + After.Length) * sizeof(char);
        public void Apply(bool undo)
        {
            int end = Start + (undo ? After : Before).Length;
            string replacement = undo ? Before : After;
            Side.Set(string.Concat(Side.Text.AsSpan(0, Start), replacement.AsSpan(), Side.Text.AsSpan(end)));
        }
    }

    private Document _left, _right;
    private readonly List<Change> _history = [];
    private int _position;
    private long _historyBytes;
    public string Left => _left.Text;
    public string Right => _right.Text;
    public bool LeftDirty => _left.Dirty;
    public bool RightDirty => _right.Dirty;
    public bool CanUndo => _position > 0;
    public bool CanRedo => _position < _history.Count;

    public MergeSession(string left, string right)
    {
        ValidateSize(left);
        ValidateSize(right);
        _left = new(left);
        _right = new(right);
    }

    private MergeSession(MergeSession source)
    {
        _left = source._left.Fork();
        _right = source._right.Fork();
        _position = source._position;
        _historyBytes = source._historyBytes;
        foreach (var item in source._history)
            _history.Add(item with { Side = item.Side == source._left ? _left : _right });
    }

    /// <summary>Independent editing state for a worker. Only immutable strings are shared.</summary>
    public MergeSession Fork() => new(this);

    public void MarkSaved(bool left) => (left ? _left : _right).MarkSaved();

    public void Swap() => (_left, _right) = (_right, _left);

    public void Undo()
    {
        if (!CanUndo) return;
        _history[_position - 1].Apply(true);
        _position--;
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _history[_position].Apply(false);
        _position++;
    }

    public void Edit(bool left, string text)
    {
        var side = left ? _left : _right;
        string before = side.Text;
        if (text == before) return;
        ValidateSize(text);

        // Keep only the replaced span. Whole-document replacement of two
        // maximum-size inputs still fits within MaxHistoryBytes.
        int prefix = before.AsSpan().CommonPrefixLength(text);
        int a = before.Length, b = text.Length;
        while (a > prefix && b > prefix && before[a - 1] == text[b - 1]) { a--; b--; }
        var change = new Change(side, prefix, before[prefix..a], text[prefix..b]);
        while (CanRedo)
        {
            _historyBytes -= _history[^1].Bytes;
            _history.RemoveAt(_history.Count - 1);
        }
        while (_history.Count >= MaxHistoryEntries || _historyBytes + change.Bytes > MaxHistoryBytes)
        {
            _historyBytes -= _history[0].Bytes;
            _history.RemoveAt(0);
        }
        _history.Add(change);
        _historyBytes += change.Bytes;
        _position = _history.Count;
        side.Set(text);
    }

    private static void ValidateSize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > TextComparer.MaxFileBytes)
            throw new InvalidDataException("编辑结果超过文本长度上限，未应用本次修改。");
        if (text.Length <= TextComparer.MaxLines) return;
        int lines = 0;
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (++lines > TextComparer.MaxLines)
                throw new InvalidDataException("编辑结果超过 50 万行，未应用本次修改。");
            int end = remaining.IndexOfAny('\r', '\n');
            if (end < 0) break;
            remaining = remaining[(end + (remaining[end..].StartsWith("\r\n") ? 2 : 1))..];
        }
    }
}
