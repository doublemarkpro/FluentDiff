using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class FolderTests
{
    public static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("FluentDiff-Folders-");
        try
        {
            var left = temp.CreateSubdirectory("左 输入").FullName;
            var right = temp.CreateSubdirectory("右 输入").FullName;
            string A(string path) => Path.Combine(left, path);
            string B(string path) => Path.Combine(right, path);
            static void Write(string path, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }

            Write(A("same.txt"), "相同");
            Write(B("same.txt"), "相同");
            Write(A("change.txt"), "0001");
            Write(B("change.txt"), "0002");
            var old = new DateTime(2020, 2, 4, 5, 6, 7, DateTimeKind.Utc);
            foreach (var path in new[] { A("same.txt"), A("change.txt"), B("change.txt") })
                File.SetLastWriteTimeUtc(path, old);
            Write(A("empty"), "");
            Write(B("longer"), "2");
            Write(A("longer"), "");
            Write(A("blank"), "");
            Write(B("blank"), "");
            Write(A("单边/子目录/a.txt"), "a");
            Write(B("单边右/内容"), "");
            Write(A("type"), "file");
            Write(B("type/dont-guess"), "directory");
            Write(A("different.OBJ"), "a");
            Write(B("different.obj"), "a");
            Write(A("obj/junk.obj"), "");
            Write(B("ReadMe/config.txt"), "cfg");
            Write(A("readme/CONFIG.txt"), "cfg");
            Directory.CreateDirectory(A("empty-dir"));
            Directory.CreateDirectory(B("empty-dir"));

            var updates = new Recorder();
            var result = await FolderComparer.CompareAsync(left, right, updates);
            FolderRow At(string relative) => result.Rows.Single(r => r.RelativePath == relative);
            Check(!result.Cancelled && result.ProjectTypes.Count == 0, "ordinary folder");
            Check(At("same.txt").Status == FolderStatus.Same && At("same.txt").LeftTime != At("same.txt").RightTime,
                "metadata cannot disprove content equality");
            Check(At("change.txt").Status == FolderStatus.Different, "same length and time, distinct bytes");
            Check(At("empty").LeftSize == 0 && At("empty").RightSize == null &&
                At("empty").Status == FolderStatus.LeftOnly, "empty is not missing");
            Check(At("blank").Status == FolderStatus.Same && At("longer").Status == FolderStatus.Different, "length");
            Check(At("empty-dir").Status == FolderStatus.Directory, "empty directory");
            Check(At("单边/子目录/a.txt").Depth == 2 && At("单边/子目录/a.txt").Status == FolderStatus.LeftOnly &&
                At("单边右/内容").Status == FolderStatus.RightOnly, "one-sided descendants");
            Check(At("单边").Id + 1 == At("单边/子目录").Id &&
                At("单边/子目录").Id + 1 == At("单边/子目录/a.txt").Id, "preorder");
            Check(At("type").Status == FolderStatus.Error && !result.Rows.Any(r => r.RelativePath.StartsWith("type/")),
                "file versus folder must not manufacture descendants");
            Check(!At("obj/junk.obj").IsIntermediate, "no inferred project");
            if (OperatingSystem.IsWindows() && File.Exists(B("different.OBJ")))
            {
                Check(At("different.OBJ").Status == FolderStatus.Same, "case folding on Windows");
                var nested = At("readme/CONFIG.txt");
                Check(nested.Status == FolderStatus.Same && nested.RightPath == B(Path.Combine("ReadMe", "config.txt")),
                    "use the original path on each side");
            }
            else
            {
                Write(A("different.obj"), "a");
                var collision = await FolderComparer.CompareAsync(left, right);
                Check(collision.Rows.Any(r => r.RelativePath == "different.obj" && r.Status == FolderStatus.Same) &&
                    collision.Rows.Any(r => r.RelativePath == "different.OBJ" && r.Status == FolderStatus.Error),
                    "exact match wins without overwriting a collision");
            }
            Check(result.Rows.Select((r, i) => r.Id == i && updates.Latest[i] == r).All(v => v) &&
                updates.SawPending && updates.Verified >= 4, "progress batches are replayable");
            Check(result.Rows.Where(r => r.Depth == 0).SkipWhile(r => r.IsDirectory).All(r => !r.IsDirectory),
                "directories first");

            Write(B("工程.uvprojx"), "");
            Write(A("CMakeLists.txt"), "");
            Write(B("Debug/.ccsproject"), "");
            Write(A("Objects/main.o"), "");
            Write(A("Objects/main.c"), "");
            Write(B("Objects/main.ld"), "");
            Write(B("Release/temp.map"), "");
            Write(A("Debug/build.log"), "");
            Write(B("Debug/blink.hex"), "");
            Write(A("Objects/rom.bin"), "");
            Write(B("Release/firmware.elf"), "");
            Write(B("Release/extra.txt"), "");
            Write(A(".env.local"), "");
            result = await FolderComparer.CompareAsync(left, right);
            Check(result.ProjectTypes.SequenceEqual(["CMake", "Keil", "TI CCS"]), "project union");
            Check(At("Objects/main.o").IsIntermediate && At("obj/junk.obj").IsIntermediate &&
                At("Objects/main.c").Kind == FileKind.Project && At("Objects/main.ld").Kind == FileKind.Project &&
                At("Release/temp.map").Kind == FileKind.Map && At("Debug/build.log").Kind == FileKind.Log &&
                At("Debug/blink.hex").Kind == FileKind.Firmware && At("Objects/rom.bin").Kind == FileKind.Firmware &&
                At("Release/firmware.elf").Kind == FileKind.Firmware &&
                !At("Release/extra.txt").IsIntermediate && At(".env.local").Kind == FileKind.Sensitive,
                "do not blanket-exclude build directories");

            result = await FolderComparer.CompareAsync(left, B("missing"));
            Check(result.Rows.Count == 1 && result.Rows[0].Status == FolderStatus.Error, "unavailable root");
            using (var locked = File.Open(A("same.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                result = await FolderComparer.CompareAsync(left, right);
                Check(At("same.txt").Status == FolderStatus.Error && At("change.txt").Status == FolderStatus.Different,
                    "a failed read remains local");
            }

            var change = new Recorder(() => File.AppendAllText(A("same.txt"), "!"));
            result = await FolderComparer.CompareAsync(left, right, change);
            Check(At("same.txt").Status == FolderStatus.Error, "file changed between scan and verification");
            using var stop = new CancellationTokenSource();
            result = await FolderComparer.CompareAsync(left, right, new Recorder(stop.Cancel), stop.Token);
            Check(result.Cancelled && result.Rows.Any(r => r.Status == FolderStatus.Pending), "keep pending rows on stop");
            result = await FolderComparer.CompareAsync(left, right, cancellationToken: stop.Token);
            Check(result.Cancelled && result.Rows.Count == 0, "pre-cancelled");

            var bigA = A("large.bin");
            var bigB = B("large.bin");
            const long length = 33L * 1024 * 1024 + 7;
            foreach (string path in new[] { bigA, bigB })
            {
                using var f = File.Create(path);
                f.SetLength(length);
            }
            Check((await FolderComparer.CompareFilesAsync(bigA, bigB)).Status == FolderStatus.Same, "large equal files");
            using (var f = File.OpenWrite(bigB))
            {
                f.Position = length - 1;
                f.WriteByte(7);
            }
            var large = await FolderComparer.CompareFilesAsync(bigA, bigB);
            Check(large.Status == FolderStatus.Different && large.LeftSize == length && large.RightSize == length,
                "last byte after preview limit");
            Check(File.ReadAllText(A("change.txt")) == "0001" && File.GetLastWriteTimeUtc(A("change.txt")) == old,
                "preserve input files");

            // Windows may deny symlink creation outside Developer Mode.
            DirectoryInfo? link = null;
            try { link = (DirectoryInfo)Directory.CreateSymbolicLink(A("loop"), left); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
            if (link != null)
            {
                try
                {
                    result = await FolderComparer.CompareAsync(left, right);
                    Check(At("loop").Status == FolderStatus.Skipped &&
                        !result.Rows.Any(r => r.RelativePath.StartsWith("loop/")), "never traverse directory links");
                }
                finally { link.Delete(); }
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class Recorder(Action? onPending = null) : IProgress<FolderBatch>
    {
        public Dictionary<int, FolderRow> Latest { get; } = [];
        public bool SawPending { get; private set; }
        public int Verified { get; private set; }
        public void Report(FolderBatch batch)
        {
            foreach (var row in batch.Rows) Latest[row.Id] = row;
            Verified = batch.Verified;
            if (!SawPending && batch.Rows.Any(r => r.Status == FolderStatus.Pending && r.RelativePath == "same.txt"))
            {
                SawPending = true;
                onPending?.Invoke();
            }
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException($"Folder regression: {message}");
    }
}
