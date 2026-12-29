using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FluentDiff.Core;

// The persistent index contains neither absolute nor relative file names,
// timestamps or file contents. Only hashes and an explicit deletion marker.
internal sealed class SyncBaseline(string left, string right, string directory)
{
    internal const string Deleted = "-";
    private sealed record Index(int Version, string Pair, Dictionary<string, string> Files);

    internal static string Key(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToUpperInvariant())));

    private string FileName(string pair) => Path.Combine(directory, pair + ".json");

    public Dictionary<string, string> Read(CancellationToken token)
    {
        using var held = SyncIO.LockStateDirectory(left, right, directory, false, out var pair, out bool found);
        return found ? Load(pair, token) : [];
    }

    private Dictionary<string, string> Load(string pair, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = FileName(pair);
        // Reject aliases and hard links, including an existing index file
        // linked to one of the inputs. Missing is distinct from unreadable.
        ReportDestination.Validate(path, [], [left, right]);
        const string corrupt = "共同版本记录损坏，无法安全识别已删除的文件。请检查同步数据目录。";
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var data = JsonSerializer.Deserialize<Index>(stream);
            if (data?.Version != 1 || data.Pair != pair || data.Files == null) throw new InvalidDataException(corrupt);
            static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
            foreach (var (name, value) in data.Files)
            {
                token.ThrowIfCancellationRequested();
                if (!Hash(name) || value != Deleted && !Hash(value)) throw new InvalidDataException(corrupt);
            }
            return data.Files;
        }
        catch (FileNotFoundException) { return []; }
        catch (JsonException ex) { throw new InvalidDataException(corrupt, ex); }
    }

    public void Update(IReadOnlyList<SyncEntry> entries, IReadOnlySet<int> successful, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!entries.Any(e => !e.Blocked && (e.Equal || e.Planned && successful.Contains(e.Row.Id)))) return;

        using var held = SyncIO.LockStateDirectory(left, right, directory, true, out var pair, out _);
        // Multiple windows/processes may commit disjoint scopes concurrently.
        // Reload under the lock and replace just this batch's reviewed entries.
        using var gate = new Mutex(false, "FluentDiff.Sync." + pair);
        try
        {
            while (!gate.WaitOne(100)) token.ThrowIfCancellationRequested();
        }
        catch (AbandonedMutexException) { } // A published index is replaced atomically.
        try
        {
            var files = Load(pair, token);
            bool dirty = false;
            foreach (var e in entries)
            {
                token.ThrowIfCancellationRequested();
                if (e.Blocked) continue;
                bool done = e.Planned && successful.Contains(e.Row.Id);
                if (!done && !e.Equal) continue;
                string key = Key(e.Row.RelativePath);
                // A manual deletion of one of two different files must not
                // turn the survivor into an apparent new addition next time.
                string? value = !done ? e.Left!.Hash : e.Action switch
                {
                    SyncAction.CopyToLeft => e.Right!.Hash,
                    SyncAction.CopyToRight => e.Left!.Hash,
                    SyncAction.DeleteLeft => e.Right == null ? null : Deleted,
                    SyncAction.DeleteRight => e.Left == null ? null : Deleted,
                    _ => throw new InvalidOperationException("无法记录未知的同步操作。")
                };
                if (value == null) dirty |= files.Remove(key);
                else if (!files.TryGetValue(key, out var previous) || previous != value)
                {
                    files[key] = value;
                    dirty = true;
                }
            }
            if (dirty) Save(pair, files, token);
        }
        finally { gate.ReleaseMutex(); }
    }

    private void Save(string pair, Dictionary<string, string> files, CancellationToken token)
    {
        string temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(output, new Index(1, pair, files));
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            string path = FileName(pair);
            ReportDestination.Validate(path, [], [left, right]);
            File.Move(temp, path, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}

public static partial class SyncIO
{
    // Reuse the exact path validation and directory-handle lifetime of the
    // file operations. Never create any missing ancestor during preview.
    internal static IDisposable LockStateDirectory(string left, string right, string directory,
        bool create, out string pair, out bool found)
    {
        var dirs = new DirectoryLocks();
        try
        {
            string state = Root(directory);
            CheckRoots(dirs, left, right, state);
            dirs.Resolve(state, create, out found);
            var a = dirs.Require(left);
            var b = dirs.Require(right);
            pair = SyncBaseline.Key(string.Compare(a, b, StringComparison.OrdinalIgnoreCase) < 0
                ? a + "\0" + b : b + "\0" + a);
            return dirs;
        }
        catch { dirs.Dispose(); throw; }
    }
}
