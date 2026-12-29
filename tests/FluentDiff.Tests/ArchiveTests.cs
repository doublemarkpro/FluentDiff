using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class ArchiveTests
{
    public static Task RunAsync()
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception("Archive: " + reason);
        }

        static void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Expected archive rejection: " + reason);
        }

        var root = Directory.CreateTempSubdirectory("FluentDiff-Archives-");
        try
        {
            string FileName(string name) => Path.Combine(root.FullName, name);
            static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
            string Zip(string name, params (string Path, byte[] Value)[] files)
            {
                string path = FileName(name);
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                foreach (var file in files)
                {
                    var entry = zip.CreateEntry(file.Path, name == "a.ZIP" ?
                        CompressionLevel.SmallestSize : CompressionLevel.NoCompression);
                    if (name == "a.ZIP") entry.LastWriteTime = new DateTimeOffset(2001, 3, 2, 0, 0, 0, TimeSpan.Zero);
                    using var stream = entry.Open();
                    stream.Write(file.Value);
                }
                return path;
            }

            string Tar(string name, bool link = false)
            {
                string path = FileName(name);
                using var file = File.Create(path);
                using var gzip = name.EndsWith(".tar", StringComparison.Ordinal) ?
                    null : new GZipStream(file, CompressionLevel.Fastest, true);
                using var tar = new TarWriter((Stream?)gzip ?? file);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./src/"));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./src/相同.txt")
                    { DataStream = new MemoryStream(Utf8("相同\n")) });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./notes.txt")
                    { DataStream = new MemoryStream(Utf8("new")) });
                if (link) tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "notes.txt" });
                return path;
            }

            Check(ArchiveComparer.Supports("x.ZIP") && ArchiveComparer.Supports("x.jar") &&
                ArchiveComparer.Supports("x.APK") && ArchiveComparer.Supports("x.TAr.GZ") &&
                ArchiveComparer.Supports("x.tgz") && ArchiveComparer.Supports("x.tar") &&
                !ArchiveComparer.Supports("x.rar") && !ArchiveComparer.Supports("x.gz") &&
                !ArchiveComparer.Supports("x.xlsx"), "archive selection");

            string left = Zip("a.ZIP", ("src/", []), ("src/相同.txt", Utf8("相同\n")), ("notes.txt", Utf8("old")),
                ("empty/", []), ("a", []), ("long", Utf8("extra")), ("data.bin", [0, 12, 9]));
            string right = Zip("b.jar", ("A", []), ("long", Utf8("normal")), ("notes.txt", Utf8("new")),
                (@"src\相同.txt", Utf8("相同\n")), ("data.bin", [0, 12, 11]));
            var diff = ArchiveComparer.Compare(left, right);
            DocumentRow At(string name) => diff.Rows.Single(row => row.Path == name);
            Check(diff.Kind == DocumentKind.Archive && diff.Rows.Count == 7, "includes empty directories only");
            Check(At("src/相同.txt").Change == DocumentChange.Same && At("src/相同.txt").Group == "src",
                "member order, slash, time and compression do not affect equality");
            Check(At("notes.txt").Change == DocumentChange.Changed &&
                At("notes.txt").Left != At("notes.txt").Right && At("data.bin").Change == DocumentChange.Changed &&
                At("long").Change == DocumentChange.Changed, "same length and different length changes");
            Check(At("a").Change == DocumentChange.LeftOnly && At("a").Right == null &&
                At("A").Change == DocumentChange.RightOnly && At("A").Left == null &&
                At("empty/").Change == DocumentChange.LeftOnly, "ordinal paths, empty file, empty directory");
            Check(ArchiveComparer.ReadText(left, right, "notes.txt") == ("old", "new"), "preview pair");
            Check(ArchiveComparer.ReadText(left, right, "src/相同.txt") == ("相同\n", "相同\n"), "normalized preview");
            string legacy = FileName("gbk.zip");
            var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
            using (var zip = ZipFile.Open(legacy, ZipArchiveMode.Create, gbk))
            using (var stream = zip.CreateEntry("控制器.c").Open()) stream.Write(gbk.GetBytes("示例"));
            Check(ArchiveComparer.ReadText(legacy, legacy, "控制器.c") == ("示例", "示例"), "GBK names and text");
            Reject(() => ArchiveComparer.ReadText(left, right, "a"), "missing member");
            Reject(() => ArchiveComparer.ReadText(left, right, "empty/"), "directory member");
            Reject(() => ArchiveComparer.ReadText(left, right, "data.bin"), "binary preview");
            var large = Zip("large.zip", ("a", new byte[2 * 1024 * 1024 + 1]));
            Reject(() => ArchiveComparer.ReadText(left, large, "a"), "preview budget");

            string tar = Tar("input.tar"), tgz = Tar("input.TAR.GZ"), apk = Zip("input.apk",
                ("src/相同.txt", Utf8("相同\n")), ("notes.txt", Utf8("new")));
            foreach (string path in new[] { tar, tgz, Tar("input.tgz") })
            {
                var match = ArchiveComparer.Compare(path, apk);
                Check(match.Rows.Count == 2 && match.Rows.All(row => row.Change == DocumentChange.Same),
                    "compare TAR with ZIP");
                Check(ArchiveComparer.ReadText(left, path, "notes.txt") == ("old", "new"),
                    "TAR text preview after skipping other members");
            }
            string tarLink = Tar("link.tgz", true);
            Reject(() => ArchiveComparer.Compare(left, tarLink), "TAR symlink");

            string blank = Zip("blank.zip");
            Check(ArchiveComparer.Compare(blank, blank).Rows.Count == 0, "empty ZIP");
            string wide = FileName("wide.zip");
            using (var writer = new BinaryWriter(File.Create(wide)))
            {
                var original = File.ReadAllBytes(apk);
                long position = original.Length - 22;
                writer.Write(original.AsSpan()[..^22]);
                writer.Write(0x06064b50); writer.Write(44L); writer.Write(0x002d002d);
                writer.Write(0L); writer.Write(2L); writer.Write(2L);
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan()[^10..]));
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan()[^6..]));
                writer.Write(0x07064b50); writer.Write(0); writer.Write(position); writer.Write(1);
                writer.Write(0x06054b50); writer.Write(0); writer.Write(-1); writer.Write(-1L); writer.Write((short)0);
            }
            var wideMatch = ArchiveComparer.Compare(apk, wide);
            Check(wideMatch.Rows.Count == 2 && wideMatch.Rows.All(row => row.Change == DocumentChange.Same),
                "small ZIP64 vs classic ZIP");
            foreach (string name in new[] { "../escape", "/abs", @"D:\abs", "x/../a", "a//b", "bad\nname", "x:ads" })
            {
                string invalid = Zip(Guid.NewGuid() + ".zip", (name, []));
                Reject(() => ArchiveComparer.Compare(invalid, left), name);
            }
            string duplicate = Zip("duplicate.zip", ("a/b", []), (@"a\b", []));
            Reject(() => ArchiveComparer.Compare(left, duplicate), "path collision");
            Reject(() => ArchiveComparer.ReadText(duplicate, duplicate, "a/b"), "ambiguous preview");
            string invalidParent = Zip("invalid-parent.zip", ("src/a", []), ("src", []));
            Reject(() => ArchiveComparer.Compare(left, invalidParent), "file used as parent");
            string symlink = FileName("symlink.zip");
            using (var zip = ZipFile.Open(symlink, ZipArchiveMode.Create))
                zip.CreateEntry("link").ExternalAttributes = unchecked((int)0xA1FF0000);
            Reject(() => ArchiveComparer.Compare(left, symlink), "ZIP symlink");
            string tampered = Zip("bad-crc.zip", ("test", Utf8("CRC check")));
            byte[] bytes = File.ReadAllBytes(tampered);
            bytes[34] ^= 1; // Stored data starts after the ZIP local header (30 bytes) and four ASCII path bytes.
            File.WriteAllBytes(tampered, bytes);
            Reject(() => ArchiveComparer.Compare(left, tampered), "corrupt stored bytes");
            string truncated = FileName("truncated.zip");
            File.WriteAllBytes(truncated, bytes[..^12]);
            Reject(() => ArchiveComparer.Compare(left, truncated), "truncated archive");
            byte[] oversized = File.ReadAllBytes(blank);
            oversized[10] = oversized[11] = 0xff;
            string tooMany = FileName("too-many.zip");
            File.WriteAllBytes(tooMany, oversized);
            Reject(() => ArchiveComparer.Compare(left, tooMany), "entry count before directory read");

            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                ArchiveComparer.Compare(left, right, cancel.Token);
                throw new Exception("Missing archive cancellation");
            }
            catch (OperationCanceledException) { }
            Check(!root.GetDirectories().Any(), "no extracted directories");
            return Task.CompletedTask;
        }
        finally { root.Delete(true); }
    }
}
