using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class SyncPlanTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        var work = Directory.CreateTempSubdirectory("FluentDiff-Plan-");
        try
        {
            var a = work.CreateSubdirectory("LeftProject").FullName;
            var b = work.CreateSubdirectory("RightProject").FullName;
            var state = Path.Join(work.FullName, "Data", "SyncState");
            string L(string path) => Path.Join(a, path);
            string R(string path) => Path.Join(b, path);
            static void Write(string file, string s)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, s);
                File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 4, 5, 6, DateTimeKind.Utc));
            }
            async Task<SyncPlan> Plan(SyncMode mode = SyncMode.TwoWay, bool reverse = false)
            {
                var (l, r) = reverse ? (b, a) : (a, b);
                return await SyncPlanner.CreateAsync(l, r, await FolderComparer.CompareAsync(l, r), mode, state);
            }
            static SyncEntry Get(SyncPlan plan, string path) => plan.Entries.Single(e => e.Row.RelativePath == path);
            static void Is(SyncPlan plan, string path, SyncAction action)
            {
                var entry = Get(plan, path);
                Check(entry.Action == action && entry.Reason.Length > 0, $"{path} expected {action}, got {entry.Action}, {entry.Reason}");
            }

            const string privatePath = "personal-source.cs", content = "private-content";
            foreach (var path in new[] { privatePath, "changed-both", "deleted", "stable" })
            {
                Write(L(path), content);
                Write(R(path), content);
            }
            Write(L("nested/add"), "");
            Write(R("other"), "new");
            Write(L("diverged"), "L");
            Write(R("diverged"), "R");
            Write(L("manual-delete"), "a");
            Write(R("manual-delete"), "b");
            Write(L("type"), "file");
            Write(R("type/child"), "folder");
            string[] excluded = [".git/config", "lib/.Hg/store", ".svn/wc.db", ".env.dev", ".ssh/key", "device.PFX", "old.BAK"];
            foreach (var path in excluded) Write(L(path), content);
            var scan = await FolderComparer.CompareAsync(a, b);
            var initial = await SyncPlanner.CreateAsync(a, b, scan, SyncMode.TwoWay, state);
            Check(!Directory.Exists(state) && !File.Exists(R("nested/add")), "preview wrote to disk");
            Check(!initial.Entries.Any(e => e.Deleting), "default deletion");
            Is(initial, privatePath, SyncAction.Skip);
            Check(Get(initial, privatePath).Allows(SyncAction.DeleteLeft), "manual deletion of equal file");
            Is(initial, "nested/add", SyncAction.CopyToRight);
            Is(initial, "other", SyncAction.CopyToLeft);
            Is(initial, "diverged", SyncAction.Conflict);
            foreach (var path in excluded.Append("type"))
            {
                Is(initial, path, SyncAction.Skip);
                Check(Get(initial, path).Blocked && !Get(initial, path).Allows(SyncAction.DeleteLeft), "protected " + path);
            }

            var scope = new HashSet<int> { Get(initial, "nested/add").Row.Id };
            var selected = await SyncPlanner.CreateAsync(a, b, scan, SyncMode.TwoWay, state, scope);
            Check(selected.Entries.Count == 1 && selected.Entries[0].Row.RelativePath == "nested/add", "scope expanded");
            var untrusted = scan with { Rows = [
                Get(initial, ".env.dev").Row with { Kind = FileKind.Other },
                Get(initial, privatePath).Row with { LeftPath = R(privatePath) },
                Get(initial, "nested/add").Row with { RelativePath = "../escaped" }
            ] };
            var blocked = await SyncPlanner.CreateAsync(a, b, untrusted, SyncMode.TwoWay, state);
            Check(blocked.Entries.Count == 3 && blocked.Entries.All(e => e.Blocked), "untrusted source metadata");
            var forward = await Plan(SyncMode.LeftToRight);
            Is(forward, "other", SyncAction.Skip);
            Is(forward, "diverged", SyncAction.CopyToRight);
            var backward = await Plan(SyncMode.RightToLeft);
            Is(backward, "nested/add", SyncAction.Skip);
            Is(backward, "diverged", SyncAction.CopyToLeft);
            Check((await Plan(SyncMode.Manual)).Entries.All(e => e.Action == SyncAction.Skip), "manual default");
            await Reject<InvalidOperationException>(() => SyncPlanner.CreateAsync(a, b, scan with { Cancelled = true }, SyncMode.TwoWay, state));
            await Reject<OperationCanceledException>(() => SyncPlanner.CreateAsync(a, b, scan, SyncMode.TwoWay, state, token: new(true)));
            var unsafePath = L("must-not-create/state");
            await Reject<IOException>(() => SyncPlanner.RecordAsync(initial, new HashSet<int>(), unsafePath));
            Check(!Directory.Exists(L("must-not-create")), "created state in input");
            await TestLinkAsync(work, initial);

            // Simulate one successful copy, one explicit deletion, and a
            // pending right-only copy that did not run. Equality also counts.
            Write(R("nested/add"), "");
            File.Delete(R("manual-delete"));
            var actions = initial with { Entries = initial.Entries.Select(e => e.Row.RelativePath == "manual-delete"
                ? e with { Action = SyncAction.DeleteRight } : e).ToArray() };
            scope.Add(Get(initial, "manual-delete").Row.Id);
            await SyncPlanner.RecordAsync(actions, scope, state);
            var file = Directory.GetFiles(state).Single();
            var index = File.ReadAllText(file);
            foreach (var text in new[] { "LeftProject", "RightProject", privatePath, content })
                Check(!index.Contains(text, StringComparison.OrdinalIgnoreCase), "state disclosed " + text);

            Write(L(privatePath), "private-Content"); // same length and timestamp
            Write(R("nested/add"), "changed");
            Write(L("changed-both"), "left");
            Write(R("changed-both"), "right");
            File.Delete(R("deleted"));
            var stale = await SyncPlanner.CreateAsync(a, b, scan, SyncMode.TwoWay, state);
            Check(Get(stale, privatePath).Blocked && Get(stale, "nested/add").Blocked, "stale comparison accepted");
            var next = await Plan();
            Is(next, privatePath, SyncAction.CopyToRight);
            Is(next, "nested/add", SyncAction.CopyToLeft);
            Is(next, "changed-both", SyncAction.Conflict);
            Is(next, "deleted", SyncAction.Conflict);
            Is(next, "manual-delete", SyncAction.Conflict);
            Is(next, "other", SyncAction.CopyToLeft);
            Is(next, "diverged", SyncAction.Conflict);
            Is(await Plan(SyncMode.LeftToRight), "deleted", SyncAction.Conflict);
            var swapped = await Plan(reverse: true);
            Is(swapped, privatePath, SyncAction.CopyToLeft);
            Is(swapped, "nested/add", SyncAction.CopyToRight);
            Is(swapped, "deleted", SyncAction.Conflict);

            var remove = Get(next, "deleted") with { Action = SyncAction.DeleteLeft };
            File.Delete(L("deleted"));
            await SyncPlanner.RecordAsync(next with { Entries = [remove] }, new HashSet<int> { remove.Row.Id }, state);
            Write(R("deleted"), "recreated");
            var after = await Plan();
            Is(after, "deleted", SyncAction.CopyToLeft);
            Is(after, privatePath, SyncAction.CopyToRight); // retained outside updated scope
            await Reject<OperationCanceledException>(() => SyncPlanner.RecordAsync(after, new HashSet<int>(), state, new(true)));
            File.WriteAllText(file, "{");
            await Reject<InvalidDataException>(() => Plan());
            Check(File.ReadAllText(file) == "{", "corrupt index silently replaced");
        }
        finally { work.Delete(true); }
    }

    private static async Task TestLinkAsync(DirectoryInfo work, SyncPlan plan)
    {
        string link = Path.Join(work.FullName, "link"), target = work.CreateSubdirectory("outside").FullName;
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return; }
        try
        {
            await Reject<IOException>(() => SyncPlanner.RecordAsync(plan, new HashSet<int>(), Path.Join(link, "index")));
            Check(!Directory.EnumerateFileSystemEntries(target).Any(), "state traversed a link");
        }
        finally { Directory.Delete(link); }
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("SyncPlan " + message);
    }
}
