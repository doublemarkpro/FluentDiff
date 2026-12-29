using System.Security.Cryptography;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class SyncIOTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scratch = Directory.CreateTempSubdirectory("FluentDiff-SyncIO-");
        try
        {
            string left = scratch.CreateSubdirectory("测试").FullName;
            string right = scratch.CreateSubdirectory("测试 v2").FullName;
            string backup = Path.Join(scratch.FullName, "backups", "first");
            string marker = Path.Join(scratch.FullName, "untouched.txt");
            await File.WriteAllTextAsync(marker, "not selected");
            string A(string file) => Path.Join(left, file);
            string B(string file) => Path.Join(right, file);
            string Saved(string side, string file) => Path.Join(backup, side, file);
            async Task<SyncEntry> Preview(string relative)
            {
                var a = await SyncIO.InspectAsync(left, relative);
                var b = await SyncIO.InspectAsync(right, relative);
                var status = a == null ? FolderStatus.RightOnly : b == null ? FolderStatus.LeftOnly : FolderStatus.Different;
                // A UI display path must never control the actual operation.
                return new SyncEntry(left, right, new FolderRow(0, 0, relative, marker, marker,
                    a?.Length, b?.Length, null, null, false, status, "", FileKind.Other),
                    a, b, SyncAction.Conflict, "");
            }
            Task Apply(SyncEntry row, SyncAction action, string? folder = null) =>
                SyncIO.ApplyAsync(row, action, folder ?? backup);

            SyncIO.ValidateRoots(left, right);
            SyncIO.ValidatePathSpelling(@"..\folder/./file.txt");
            Reject(() => SyncIO.ValidatePathSpelling(@"folder.\file.txt"));
            Reject(() => SyncIO.ValidatePathSpelling("folder /file.txt"));
            var nested = Directory.CreateDirectory(A("下级")).FullName;
            Reject(() => SyncIO.ValidateRoots(left, left.ToUpperInvariant()));
            Reject(() => SyncIO.ValidateRoots(left, nested));
            Reject(() => SyncIO.ValidateRoots(left + ".", right));
            Reject(() => SyncIO.ValidateRoots(left, right + " "));
            Reject(() => SyncIO.ValidateRoots(nested, left));
            Reject(() => SyncIO.ValidateRoots(A("missing"), right));
            Reject(() => SyncIO.ValidateRoots(marker, right));
            foreach (string unsafeName in new[] { "", ".", "..", "../untouched.txt", ".//x", "a//b", "a/../b",
                @"..\untouched.txt", "drive:c", "trailing./name", "trailing /name", "file.txt:stream",
                "NUL.txt", "com1", "Lpt2.dat", "aux", "*.txt", "x?", "xx\0", marker })
                await RejectAsync(() => SyncIO.InspectAsync(left, unsafeName));
            await RejectAsync(() => SyncIO.InspectAsync(left, "下级"));
            Check(await SyncIO.InspectAsync(right, "a/b/c.txt") == null, "missing parents are absent");
            await EmptyDirectoriesAsync(left, right, backup);

            const string relative = "下级/中文 文件.txt";
            await File.WriteAllTextAsync(A(relative), "alpha");
            var stampTime = new DateTime(2020, 4, 3, 6, 5, 4, DateTimeKind.Utc).AddTicks(321);
            File.SetLastWriteTimeUtc(A(relative), stampTime);
            var row = await Preview(relative);
            Check(row.Left is { Length: 5 } && row.Right == null &&
                row.Left.LastWriteUtc == stampTime && row.Left.Hash == Convert.ToHexString(SHA256.HashData("alpha"u8)),
                "streamed stamp includes UTC timestamp and SHA256");
            await Apply(row, SyncAction.Skip);
            await RejectAsync(() => Apply(row with { Blocked = true }, SyncAction.CopyToRight));
            await RejectAsync(() => Apply(row, SyncAction.CopyToLeft));
            await RejectAsync(() => Apply(row, SyncAction.DeleteRight));
            await RejectAsync(() => Apply(row, SyncAction.Conflict));
            await RejectAsync(() => Apply(row with { Row = row.Row with { IsDirectory = true } }, SyncAction.DeleteLeft));
            await RejectAsync(() => Apply(row with { Row = row.Row with { RelativePath = "../untouched.txt" } }, SyncAction.DeleteLeft));
            await RejectAsync(() => Apply(row, SyncAction.CopyToRight, left));
            await RejectAsync(() => Apply(row, SyncAction.CopyToRight, B("new-backup")));
            await RejectAsync(() => Apply(row, SyncAction.CopyToRight, scratch.FullName));
            Check(!Directory.Exists(B("下级")) && !Directory.Exists(B("new-backup")), "preflight never mutates a target");

            await Apply(row, SyncAction.CopyToRight);
            Check(await File.ReadAllTextAsync(B(relative)) == "alpha" && File.GetLastWriteTimeUtc(B(relative)) == stampTime &&
                !Directory.Exists(backup), "create nested tree, preserve time, no false backup");
            await RejectAsync(() => Apply(row, SyncAction.CopyToRight), changed: true);
            await File.WriteAllTextAsync(B(relative), "bravo");
            var originalTime = File.GetLastWriteTimeUtc(B(relative));
            var overwrite = await Preview(relative);
            await Apply(overwrite, SyncAction.CopyToRight);
            Check(File.ReadAllText(B(relative)) == "alpha" && File.ReadAllText(Saved("Right", relative)) == "bravo" &&
                File.GetLastWriteTimeUtc(B(relative)) == stampTime && File.GetLastWriteTimeUtc(Saved("Right", relative)) == originalTime,
                "overwrite after verified external backup");
            await File.WriteAllTextAsync(B(relative), "delta");
            var duplicate = await Preview(relative);
            await RejectAsync(() => Apply(duplicate, SyncAction.CopyToRight));
            Check(File.ReadAllText(B(relative)) == "delta" && File.ReadAllText(Saved("Right", relative)) == "bravo",
                "an existing backup cannot be overwritten");
            await Apply(duplicate, SyncAction.CopyToLeft);
            Check(File.ReadAllText(A(relative)) == "delta" && File.ReadAllText(Saved("Left", relative)) == "alpha",
                "reverse direction with independent backup tree");

            await File.WriteAllBytesAsync(A("empty"), []);
            var empty = await Preview("empty");
            await Apply(empty, SyncAction.DeleteLeft);
            Check(!File.Exists(A("empty")) && new FileInfo(Saved("Left", "empty")).Length == 0, "backup empty file before deleting");
            await File.WriteAllTextAsync(B("keep-parent.txt"), "right");
            var toDelete = await Preview("keep-parent.txt");
            await File.WriteAllTextAsync(A("keep-parent.txt"), "concurrent");
            await RejectAsync(() => Apply(toDelete, SyncAction.DeleteRight), changed: true);
            Check(File.ReadAllText(B("keep-parent.txt")) == "right", "new peer prevents deletion");
            await Apply(await Preview("keep-parent.txt"), SyncAction.DeleteRight);
            Check(!File.Exists(B("keep-parent.txt")) && File.ReadAllText(Saved("Right", "keep-parent.txt")) == "right" &&
                File.ReadAllText(A("keep-parent.txt")) == "concurrent", "only the explicitly selected file is deleted");

            await File.WriteAllTextAsync(A("changed"), "base");
            await File.WriteAllTextAsync(B("changed"), "old!");
            var changed = await Preview("changed");
            await File.WriteAllTextAsync(A("changed"), "edit");
            File.SetLastWriteTimeUtc(A("changed"), changed.Left!.LastWriteUtc);
            await RejectAsync(() => Apply(changed, SyncAction.CopyToRight), changed: true);
            changed = await Preview("changed");
            File.Move(B("changed"), B("previous"));
            File.Copy(B("previous"), B("changed"));
            File.SetLastWriteTimeUtc(B("changed"), changed.Right!.LastWriteUtc);
            await RejectAsync(() => Apply(changed, SyncAction.CopyToRight), changed: true);
            Check(File.ReadAllText(B("changed")) == "old!" && !File.Exists(Saved("Right", "changed")),
                "detect same-time edits and identical-byte replacement before backup");
            changed = await Preview("changed");
            using (File.Open(B("changed"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await RejectAsync(() => Apply(changed, SyncAction.CopyToRight));
            File.SetAttributes(B("changed"), FileAttributes.ReadOnly);
            try
            {
                await RejectAsync(() => SyncIO.InspectAsync(right, "changed"));
                await RejectAsync(() => Apply(changed, SyncAction.DeleteRight));
            }
            finally { File.SetAttributes(B("changed"), FileAttributes.Normal); }
            File.CreateHardLink(B("alias"), B("changed"));
            await RejectAsync(() => SyncIO.InspectAsync(right, "alias"));
            await RejectAsync(() => Apply(changed, SyncAction.CopyToRight));
            Check(File.ReadAllText(B("alias")) == "old!", "hard links never replaced");

            await File.WriteAllTextAsync(A("safe"), "one");
            var safe = await Preview("safe");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await CancelAsync(() => SyncIO.InspectAsync(left, "safe", cancelled.Token));
            await CancelAsync(() => SyncIO.ApplyAsync(safe, SyncAction.DeleteLeft, backup, cancelled.Token));
            Check(File.Exists(A("safe")) && !File.Exists(Saved("Left", "safe")), "cancel before mutations");
            var outcomes = await Task.WhenAll(TryCopy(), TryCopy());
            async Task<bool> TryCopy()
            {
                try { await Apply(safe, SyncAction.CopyToRight); return true; }
                catch (IOException) { return false; }
            }
            Check(outcomes.Count(x => x) == 1 && File.ReadAllText(B("safe")) == "one", "one atomic create wins");

            const long length = 33L * 1024 * 1024 + 13;
            using (var f = File.Create(A("large.bin"))) { f.Position = length - 1; f.WriteByte(0x7B); }
            var large = await Preview("large.bin");
            await Apply(large, SyncAction.CopyToRight);
            var after = await Preview("large.bin");
            Check(after.Equal && after.Right!.Length == length && after.Right.Identity != after.Left!.Identity, "large file beyond preview limit");

            DirectoryInfo? junction = null;
            try { junction = (DirectoryInfo)Directory.CreateSymbolicLink(B("link"), left); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            if (junction != null)
            {
                try
                {
                    Reject(() => SyncIO.ValidateRoots(left, junction.FullName));
                    await RejectAsync(() => SyncIO.InspectAsync(right, "link/safe"));
                    await RejectAsync(() => SyncIO.InspectAsync(right, "link/absent"));
                    await RejectAsync(() => SyncIO.InspectEmptyAsync(right, "link"));
                }
                finally { junction.Delete(); }
                var external = scratch.CreateSubdirectory("outside").FullName;
                var backupLink = Directory.CreateSymbolicLink(Path.Join(scratch.FullName, "linked-backup"), external);
                try
                {
                    var current = await Preview("safe");
                    await RejectAsync(() => Apply(current, SyncAction.DeleteLeft, Path.Join(backupLink.FullName, "session")));
                    Check(File.Exists(A("safe")) && !Directory.Exists(Path.Join(external, "session")),
                        "a link in the backup path cannot redirect writes");
                }
                finally { backupLink.Delete(); }
            }
            Check(File.ReadAllText(marker) == "not selected" &&
                !scratch.EnumerateFiles(".fluentdiff-sync-*.tmp", SearchOption.AllDirectories).Any(),
                "no use of display paths or orphaned drafts");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task EmptyDirectoriesAsync(string left, string right, string backup)
    {
        const string name = "empty-parent/空 目录";
        string a = Path.Combine(left, name), b = Path.Combine(right, name);
        Directory.CreateDirectory(a);
        var stamp = await SyncIO.InspectEmptyAsync(left, name);
        Check(stamp != null && stamp.Length == 0 && stamp.LastWriteUtc == Directory.GetLastWriteTimeUtc(a) &&
            stamp.Hash.Length == 64 && stamp.Hash.All(char.IsAsciiHexDigitUpper) &&
            stamp.Hash != Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())) &&
            !string.IsNullOrEmpty(stamp.Identity), "empty directory distinct from empty file");
        Check(await SyncIO.InspectEmptyAsync(right, name) == null, "missing nested directory");
        var row = new FolderRow(1, 1, name, a, null, null, null, stamp!.LastWriteUtc.ToLocalTime(),
            null, true, FolderStatus.LeftOnly, "", FileKind.Other);
        var entry = new SyncEntry(left, right, row, stamp, null, SyncAction.CopyToRight, "");
        Task Copy(SyncEntry value) => SyncIO.ApplyAsync(value, value.Action, backup);
        await RejectAsync(() => SyncIO.ApplyAsync(entry, SyncAction.DeleteLeft, backup));
        await RejectAsync(() => SyncIO.ApplyAsync(entry, SyncAction.CopyToLeft, backup));
        await RejectAsync(() => SyncIO.InspectEmptyAsync(left, "../outside"));
        await CancelAsync(() => SyncIO.InspectEmptyAsync(left, name, new(true)));
        await CancelAsync(() => SyncIO.ApplyAsync(entry, entry.Action, backup, new(true)));
        Check(!Directory.Exists(b), "no target after rejection or cancellation");
        await Copy(entry);
        var other = await SyncIO.InspectEmptyAsync(right, name);
        Check(other != null && other.Hash == stamp.Hash && other.Identity != stamp.Identity &&
            !Directory.EnumerateFileSystemEntries(b).Any() && !Directory.Exists(backup),
            "create only a missing empty directory, with no backup");
        await RejectAsync(() => Copy(entry), changed: true);
        await RejectAsync(() => Copy(entry with { Right = other }));
        await RejectAsync(() => SyncIO.ApplyAsync(entry with { Right = other }, SyncAction.DeleteRight, backup));
        Check(Directory.Exists(a) && Directory.Exists(b), "existing directories are never overwritten or removed");

        const string reverse = "empty-reverse";
        Directory.CreateDirectory(Path.Join(right, reverse));
        var rev = entry with { Left = null, Right = await SyncIO.InspectEmptyAsync(right, reverse),
            Row = row with { RelativePath = reverse, Status = FolderStatus.RightOnly }, Action = SyncAction.CopyToLeft };
        await Copy(rev);
        Check(Directory.Exists(Path.Join(left, reverse)), "right-to-left empty directory");

        const string stale = "empty-stale";
        string source = Path.Join(left, stale), target = Path.Join(right, stale);
        Directory.CreateDirectory(source);
        var snapshot = entry with { Left = await SyncIO.InspectEmptyAsync(left, stale), Row = row with { RelativePath = stale } };
        string child = Path.Join(source, "hidden.txt");
        await File.WriteAllTextAsync(child, "keep");
        File.SetAttributes(child, FileAttributes.Hidden);
        await RejectAsync(() => SyncIO.InspectEmptyAsync(left, stale));
        await RejectAsync(() => SyncIO.InspectEmptyAsync(left, stale + "/hidden.txt"));
        await RejectAsync(() => Copy(snapshot), changed: true);
        Check(File.ReadAllText(child) == "keep" && !Directory.Exists(target), "new hidden file blocks all changes");
        Directory.Move(source, source + "-old");
        Directory.CreateDirectory(source);
        Directory.SetLastWriteTimeUtc(source, snapshot.Left!.LastWriteUtc);
        await RejectAsync(() => Copy(snapshot), changed: true);
        snapshot = snapshot with { Left = await SyncIO.InspectEmptyAsync(left, stale) };
        await File.WriteAllTextAsync(target, "keep");
        await RejectAsync(() => Copy(snapshot), changed: true);
        Check(File.ReadAllText(target) == "keep", "cannot overwrite a newly appeared ordinary file");
        Directory.CreateDirectory(Path.Join(source, "subdir"));
        await RejectAsync(() => SyncIO.InspectEmptyAsync(left, stale));
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException("Sync I/O regression: " + message);
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        throw new InvalidOperationException("Expected unsafe roots to be rejected.");
    }

    private static async Task RejectAsync(Func<Task> operation, bool changed = false)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (changed) Check(ex.Message.Contains("变化") || ex.Message.Contains("修改"), "missing external change warning");
            return;
        }
        throw new InvalidOperationException("Expected unsafe sync operation to be rejected.");
    }

    private static async Task CancelAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected cancellation.");
    }
}
