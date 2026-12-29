using System.Text;

namespace FluentDiff.Core;

public enum ThreeKind { Equal, Local, Remote, Both, Conflict }
public enum ThreeChoice { Auto, Base, Local, Remote, LocalThenRemote, RemoteThenLocal, Manual }

/// <summary>Original source slices, including terminators. An empty slice starts at its insertion point.</summary>
public sealed record ThreeBlock(int Index, ThreeKind Kind, string Base, string Local, string Remote,
    int BaseLine, int LocalLine, int RemoteLine);

// Adapted from FluentGit 2432653 ChangesConflict.Preview / ResolvedBytes and
// GitRepository.ConflictText. Keep undecided diff3 sections in the preview
// only. Explicit states avoid interpreting marker-like lines in source text.
public sealed partial class ThreeWayMerge
{
    public IReadOnlyList<ThreeBlock> Blocks { get; }
    public int Unresolved { get; private set; }
    public bool IsCoarse { get; }
    public string PreferredEnding { get; }
    public bool CanUndo => _position > 0;
    public bool CanRedo => _position < _history.Count;
    public int? UndoIndex => CanUndo ? _history[_position - 1].Index : null;
    public int? RedoIndex => CanRedo ? _history[_position].Index : null;

    private readonly record struct Decision(ThreeChoice Choice, string? Manual = null)
    {
        internal int Length => Manual?.Length ?? 0;
    }
    private readonly record struct Step(int Index, Decision Before, Decision After)
    {
        internal long Bytes => ((long)Before.Length + After.Length) * sizeof(char);
    }
    private readonly Decision[] _decisions;
    private readonly List<Step> _history = [];
    private int _position, _manualLength;
    private long _historyBytes;

    private ThreeWayMerge(List<ThreeBlock> blocks, string preferredEnding, bool coarse)
    {
        Blocks = blocks.AsReadOnly();
        PreferredEnding = preferredEnding;
        IsCoarse = coarse;
        _decisions = new Decision[blocks.Count];
        Unresolved = blocks.Count(b => b.Kind == ThreeKind.Conflict);
    }

    private Decision At(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Blocks.Count);
        return _decisions[index];
    }
    public ThreeChoice Choice(int index) => At(index).Choice;

    public void Choose(int index, ThreeChoice choice, string? manual = null)
    {
        var before = At(index);
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        if (choice == ThreeChoice.Manual) ArgumentNullException.ThrowIfNull(manual);
        var after = new Decision(choice, choice == ThreeChoice.Manual ? manual : null);
        if (before == after) return;
        if ((long)_manualLength - before.Length + after.Length > TextComparer.MaxFileBytes)
            throw new InvalidDataException("手动编辑的内容总长度超过文本上限，未应用本次修改。");

        while (CanRedo)
        {
            _historyBytes -= _history[^1].Bytes;
            _history.RemoveAt(_history.Count - 1);
        }
        var change = new Step(index, before, after);
        while (_history.Count >= MergeSession.MaxHistoryEntries || _historyBytes + change.Bytes > MergeSession.MaxHistoryBytes)
        {
            _historyBytes -= _history[0].Bytes;
            _history.RemoveAt(0);
        }
        _history.Add(change);
        _position = _history.Count;
        _historyBytes += change.Bytes;
        Set(index, after);
    }

    private void Set(int index, Decision value)
    {
        var previous = _decisions[index];
        if (Blocks[index].Kind == ThreeKind.Conflict)
        {
            if (previous.Choice == ThreeChoice.Auto) Unresolved--;
            if (value.Choice == ThreeChoice.Auto) Unresolved++;
        }
        _manualLength += value.Length - previous.Length;
        _decisions[index] = value;
    }

    public void Undo()
    {
        if (!CanUndo) return;
        var step = _history[--_position];
        Set(step.Index, step.Before);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        var step = _history[_position++];
        Set(step.Index, step.After);
    }

    private static bool Terminated(ReadOnlySpan<char> text) => text.Length != 0 && text[^1] is '\r' or '\n';

    // Preserve Unicode separators and other literal characters in code.
    // Only CRLF, bare CR and bare LF count as physical line breaks.
    private string Incoming(string text)
    {
        StringBuilder? output = null;
        int copy = 0;
        for (int pos = 0; pos < text.Length;)
        {
            int n = text.AsSpan(pos).IndexOfAny('\r', '\n');
            if (n < 0) break;
            pos += n;
            int size = text[pos] == '\r' && pos + 1 < text.Length && text[pos + 1] == '\n' ? 2 : 1;
            if (!text.AsSpan(pos, size).SequenceEqual(PreferredEnding))
            {
                output ??= new StringBuilder(text.Length);
                output.Append(text.AsSpan(copy, pos - copy)).Append(PreferredEnding);
                copy = pos + size;
            }
            pos += size;
        }
        return output == null ? text : output.Append(text.AsSpan(copy)).ToString();
    }

    private string Markers(ThreeBlock block)
    {
        var output = new StringBuilder();
        void Section(string marker, string text)
        {
            output.Append(marker).Append(PreferredEnding).Append(text);
            if (text.Length > 0 && !Terminated(text)) output.Append(PreferredEnding);
        }
        Section("<<<<<<< LOCAL", block.Local);
        Section("||||||| BASE", block.Base);
        Section("=======", block.Remote);
        return output.Append(">>>>>>> REMOTE").Append(PreferredEnding).ToString();
    }

    private void Append(StringBuilder output, string part)
    {
        if (part.Length == 0) return;
        if (output.Length != 0)
        {
            if (output[^1] is not ('\r' or '\n')) output.Append(PreferredEnding);
            // Two distinct logical line breaks must not collapse into CRLF.
            else if (output[^1] == '\r' && part[0] == '\n') output.Append('\n');
        }
        output.Append(part);
    }

    private string Join(string first, string second)
    {
        if (first.Length == 0) return second;
        if (second.Length == 0) return first;
        var result = new StringBuilder(first.Length + second.Length);
        result.Append(first);
        Append(result, second);
        return result.ToString();
    }

    private static ThreeChoice Effective(ThreeBlock block, ThreeChoice choice) => choice != ThreeChoice.Auto ? choice :
        block.Kind switch
        {
            ThreeKind.Remote => ThreeChoice.Remote,
            ThreeKind.Conflict => ThreeChoice.Auto,
            _ => ThreeChoice.Local
        };

    public string Preview(int index)
    {
        var decision = At(index);
        var block = Blocks[index];
        return Effective(block, decision.Choice) switch
        {
            ThreeChoice.Auto => Markers(block),
            ThreeChoice.Base => Incoming(block.Base),
            ThreeChoice.Local => block.Local,
            ThreeChoice.Remote => Incoming(block.Remote),
            ThreeChoice.LocalThenRemote => Join(block.Local, Incoming(block.Remote)),
            ThreeChoice.RemoteThenLocal => Join(Incoming(block.Remote), block.Local),
            ThreeChoice.Manual => decision.Manual!,
            _ => throw new InvalidOperationException()
        };
    }

    public string Result()
    {
        if (Unresolved > 0) throw new InvalidOperationException("还有尚未解决的冲突区块。");
        return PreviewAll();
    }

    public string PreviewAll()
    {
        var output = new StringBuilder();
        foreach (var block in Blocks)
        {
            string part = Preview(block.Index);
            if ((long)output.Length + part.Length > TextComparer.MaxFileBytes)
                throw new InvalidDataException("合并结果超过文本长度上限。");
            Append(output, part);
        }
        // If deleting the tail moves EOF to the previous line, that line
        // may need to lose its separator. Never remove a real empty line.
        var last = Blocks[^1];
        if (Blocks.Count > 1 && output.Length != 0 && output[^1] is '\r' or '\n')
        {
            var prior = Blocks[^2];
            bool drop = Effective(last, Choice(last.Index)) switch
            {
                ThreeChoice.Base => last.Base.Length == 0 && prior.Base.Length > 0 && !Terminated(prior.Base),
                ThreeChoice.Local => last.Local.Length == 0 && prior.Local.Length > 0 && !Terminated(prior.Local),
                ThreeChoice.Remote => last.Remote.Length == 0 && prior.Remote.Length > 0 && !Terminated(prior.Remote),
                _ => false
            };
            if (drop)
            {
                int end = output.Length - (output.Length > 1 && output[^2] == '\r' && output[^1] == '\n' ? 2 : 1);
                if (end > 0 && output[end - 1] is not ('\r' or '\n')) output.Length = end;
            }
        }
        if (output.Length > TextComparer.MaxFileBytes) throw new InvalidDataException("合并结果超过文本长度上限。");
        return output.ToString();
    }
}
