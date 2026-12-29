using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FluentDiff.Updates;

internal static class PackageInstallerTests
{
    public static void Run()
    {
        using var test = new Sandbox();
        var stable = test.Put("lang/中文.txt", "本地未更改");
        var old = test.Put("FluentDiff.exe", "old");
        var removed = test.Put("obsolete.dll", "remove me");
        var customized = test.Put("custom.txt", "original");
        test.Put(customized.Name, "personal");
        test.Put("notes.txt", "private");
        var update = Entry(old.Name, "new");
        var added = Entry("new/theme.txt", "theme");
        var delta = test.Zip((old.Name, "new"), (added.Name, "theme"));
        var full = test.Zip(("App/", ""), ("App/lang/", ""), ("App/" + stable.Name, "本地未更改"),
            ("App/" + old.Name, "new"), ("App/" + added.Name, "theme"));
        var package = new ReleasePackage("App", full, [update, stable, added],
            new("1.0.0", delta.Name, delta.Size, delta.Sha256, [removed, customized]));

        string stage = test.Prepare(package, true);
        Check(File.ReadAllText(Path.Combine(stage, stable.Name)) == "本地未更改", "Unchanged file missing");
        Check(Directory.GetFiles(stage, "*", SearchOption.AllDirectories).Length == 3, "Stage includes extra files");
        test.Put(stable.Name, "本地已更改");
        Throws<InvalidDataException>(() => test.Prepare(package, true));
        var complete = test.Prepare(package, false);
        Check(File.ReadAllText(Path.Combine(complete, stable.Name)) == "本地未更改", "Full fallback used local bytes");
        test.Put(stable.Name, "本地未更改");
        var time = File.GetLastWriteTimeUtc(test.At(stable.Name));
        Throws<OperationCanceledException>(() => test.Prepare(package, true, new CancellationToken(true)));
        Console.WriteLine("PASS PackageDeltaAndFullFallback");

        void Before()
        {
            Check(test.Read(old) == "old" && test.Read(removed) == "remove me", "Original files not restored");
            Check(!Directory.Exists(test.At("new")), "New file or directory survived rollback");
            Personal();
        }
        void After()
        {
            Check(test.Read(update) == "new" && test.Read(added) == "theme", "Install did not complete");
            Check(!File.Exists(test.At(removed.Name)), "Matching obsolete file survived");
            Personal();
        }
        void Personal()
        {
            Check(test.Read(customized) == "personal" && File.ReadAllText(test.At("notes.txt")) == "private",
                "Updater modified a user file");
            Check(File.GetLastWriteTimeUtc(test.At(stable.Name)) == time, "Untouched file replaced");
            Check(File.ReadAllText(Path.Combine(stage, old.Name)) == "new", "Stage was consumed");
        }
        string Backup() => test.WorkFile(Path.GetRandomFileName());
        void Apply(Func<bool> start) => PackageInstaller.Apply(package, test.Install, stage, Backup(), start);

        File.WriteAllText(Path.Combine(stage, added.Name), "bogus");
        Throws<InvalidDataException>(() => Apply(() => true));
        File.WriteAllText(Path.Combine(stage, added.Name), "theme");
        File.WriteAllText(Path.Combine(stage, "unexpected.dll"), "bad");
        Throws<InvalidDataException>(() => Apply(() => true));
        File.Delete(Path.Combine(stage, "unexpected.dll"));
        Before();
        using (File.Open(test.At(stable.Name), FileMode.Open, FileAccess.Read, FileShare.None))
            Throws<IOException>(() => Apply(() => true));
        Before();
        var failed = Throws<IOException>(() => Apply(() => { After(); return false; }));
        Check(failed.InnerException is IOException, "Startup result did not reach updater");
        Before();
        var thrown = Throws<IOException>(() => Apply(() => { After(); throw new TimeoutException(); }));
        Check(thrown.InnerException is TimeoutException, "Confirmation error was lost");
        Before();
        Console.WriteLine("PASS PackageRevalidationAndRollback");

        string backup = Backup();
        bool started = false;
        using (File.OpenRead(Path.Combine(stage, old.Name)))
            PackageInstaller.Apply(package, test.Install, stage, backup, () => { After(); started = true; return true; });
        Check(started && File.ReadAllText(Path.Combine(backup, old.Name)) == "old" &&
            File.ReadAllText(Path.Combine(backup, removed.Name)) == "remove me", "Backups missing");
        After();
        Console.WriteLine("PASS PackageReplaceAndSelectiveRemoval");

        test.Put(old.Name, "old");
        backup = Backup();
        FileStream? locked = null;
        try
        {
            var incomplete = Throws<AggregateException>(() =>
                PackageInstaller.Apply(package, test.Install, stage, backup, () =>
                {
                    locked = File.OpenRead(test.At(old.Name));
                    return false;
                }));
            Check(incomplete.InnerExceptions.Count >= 2 && File.ReadAllText(Path.Combine(backup, old.Name)) == "old",
                "Rollback failure or its recovery copy was lost");
        }
        finally { locked?.Dispose(); }
        Console.WriteLine("PASS PackageRollbackRetainsBackupOnFailure");

        RejectInvalidPackages(test);
        RejectLinks(test);
        ProtectSamples();
        CheckInstanceGate(test.Install);
    }

    private static void ProtectSamples()
    {
        using var test = new Sandbox();
        var kept = test.Put("Samples/Demo/main.c", "personal edit");
        var old = test.Put("Samples/old.md", "old example");
        var other = test.Put("Samples/user.txt", "notes");
        var app = test.Put("FluentDiff.exe", "old");
        var next = Entry(app.Name, "new");
        var revised = Entry(kept.Name, "revised");
        var added = Entry("Samples/new.md", "new sample");
        var package = new ReleasePackage("App",
            test.Zip(("App/" + next.Name, "new"), ("App/" + revised.Name, "revised"), ("App/" + added.Name, "new sample")),
            [next, revised, added], new("0.5.0", "patch.zip", 1, next.Sha256, [old]));
        var stage = test.Prepare(package, false);
        void CheckSamples() => Check(test.Read(kept) == "personal edit" && test.Read(other) == "notes" &&
            test.Read(old) == "old example", "Updater replaced or removed an existing sample");
        void Apply(Func<bool> callback) => PackageInstaller.Apply(package, test.Install, stage, test.WorkFile(Path.GetRandomFileName()), callback);
        using (File.OpenRead(test.At(app.Name)))
            Throws<IOException>(() => Apply(() => true));
        var cli = test.Put("FluentDiff.Cli.exe", "old console entry point");
        using (File.OpenRead(test.At(cli.Name)))
            Throws<IOException>(() => Apply(() => true));
        Check(test.Read(app) == "old" && !File.Exists(test.At(added.Name)), "An in-use application was modified");
        Throws<IOException>(() => Apply(() => false));
        Check(test.Read(app) == "old" && !File.Exists(test.At(added.Name)), "Failed launch left modified samples");
        CheckSamples();
        Throws<AggregateException>(() => Apply(() => { test.Put(added.Name, "user change during startup"); return false; }));
        Check(test.Read(added) == "user change during startup", "Rollback discarded a changed sample");
        Apply(() => true);
        CheckSamples();
        Check(test.Read(app) == "new" && test.Read(added) == "user change during startup", "Existing sample overwritten");
        Console.WriteLine("PASS PackagePreservesSamplesAndRefusesLockedExecutable");
    }

    private static void CheckInstanceGate(string root)
    {
        using var first = UpdateProcess.RegisterInstance([], root);
        using var second = UpdateProcess.RegisterInstance([], root);
        Check(first != null && second != null, "Multiple application instances must be allowed");
        using var cli = InstanceGate.TryRegister(root.ToUpperInvariant() + Path.DirectorySeparatorChar);
        Check(cli != null, "A console job should be able to run beside the GUI");
        using var installing = UpdateProcess.BeginInstall(root);
        Check(installing != null && UpdateProcess.BeginInstall(root) == null, "Concurrent installer allowed");
        first!.Dispose();
        Throws<InvalidOperationException>(() => UpdateProcess.RequireIdle(root));
        Check(UpdateProcess.RegisterInstance([], root) == null, "New application started while an update was applying");
        Check(InstanceGate.TryRegister(root) == null, "A CLI job started while an update was applying");
        Check(UpdateProcess.RegisterInstance(["app", "--update-started", ".fluentdiff-update-" + Guid.NewGuid().ToString("N"), "0"], root) == null,
            "Unrecognized restart bypassed the active installer");
        using var independent = UpdateProcess.RegisterInstance([], Path.Combine(root, "other"));
        Check(independent != null, "An unrelated installation was blocked");
        second!.Dispose();
        Throws<InvalidOperationException>(() => UpdateProcess.RequireIdle(root));
        cli!.Dispose();
        UpdateProcess.RequireIdle(root);
        installing!.Dispose();
        using var next = UpdateProcess.RegisterInstance([], root);
        Check(next != null, "An application could not start after the update gate closed");
        using var nextCli = InstanceGate.TryRegister(root);
        Check(nextCli != null, "A CLI job could not start after update");
        Check(Mutex.TryOpenExisting(@"Local\FluentDiff.06B7D21A.Running", out var setup),
            "The installer cannot see active processes");
        setup?.Dispose();
        Console.WriteLine("PASS UpdateInstanceGate");
    }

    private static void RejectInvalidPackages(Sandbox test)
    {
        var entry = Entry("safe.txt", "ok");
        var zip = test.Zip(("App/safe.txt", "ok"));
        var basic = new ReleasePackage("App", zip, [entry], null);
        void Reject(ReleasePackage invalid) => Throws<InvalidDataException>(() => test.Prepare(invalid, false));
        Reject(basic with { Full = zip with { Size = zip.Size + 1 } });
        Reject(basic with { Full = zip with { Sha256 = new string('0', 64) } });
        Reject(basic with { Files = [Entry(entry.Name, "no")] });
        Reject(basic with { Files = [entry, Entry("missing", "")] });
        Reject(basic with { Files = [entry, Entry("SAFE.TXT", "ok")] });
        Reject(basic with { Files = [entry, Entry("safe.txt/child", "")] });
        Reject(basic with { Files = [entry with { Size = 384L * 1024 * 1024 + 1 }] });
        Reject(basic with { Files = Enumerable.Range(0, 4097).Select(i => entry with { Name = $"x{i}" }).ToArray() });
        Reject(basic with
        {
            Files = Enumerable.Range(0, 3).Select(i => entry with { Name = $"x{i}", Size = 300L << 20 }).ToArray()
        });
        foreach (var path in new[] { "../x", @"..\x", "/x", "C:/x", "a/b:stream", "name.", "name ", "a//b",
                     "COM1.txt", "aux", "PROGRA~1/file", ".fluentdiff-update-work/updates.sig" })
            Reject(basic with { Files = [Entry(path, "ok")] });

        foreach (string extra in new[] { "App/../x", @"App\..\x", "App//x", "App/safe.txt:ads", "App/foo.dll",
                     "App/SAFE.txt", "App/safe.txt", "different/payload", "App/undeclared/" })
            Reject(basic with { Full = test.Zip(("App/safe.txt", "ok"), (extra, "")) });
        Reject(basic with { Full = test.Zip(("App/safe.txt", new string('x', 65536))) });
        Reject(basic with { Full = test.ZipWithAttributes(0xa000 << 16) });
        Reject(basic with { Full = test.ZipWithAttributes((int)FileAttributes.ReparsePoint) });
        Throws<InvalidDataException>(() =>
            PackageInstaller.Prepare(basic, false, test.WorkFile(zip.Name), test.Install, test.Install));
        Check(!File.Exists(test.At(entry.Name)), "Rejected package wrote to install root");
        Console.WriteLine("PASS PackageBoundsAndPathValidation");
    }

    private static void RejectLinks(Sandbox test)
    {
        var kept = test.Put("outside.txt", "untouched");
        var zip = test.Zip(("App/sub/file", "new"));
        var package = new ReleasePackage("App", zip, [Entry("sub/file", "new")], null);
        var stage = test.Prepare(package, false);
        var sub = test.At("sub");
        var local = test.At("sub/file");
        Directory.CreateDirectory(sub);
        if (CreateHardLink(local, test.At(kept.Name), IntPtr.Zero))
        {
            Throws<IOException>(() => PackageInstaller.Apply(package, test.Install, stage, test.WorkFile("bak1"), () => true));
            Check(test.Read(kept) == "untouched" && File.ReadAllText(local) == "untouched", "Hardlink changed");
            File.Delete(local);
        }
        else Console.WriteLine("SKIP PackageHardLink (filesystem does not support hard links)");
        Directory.Delete(sub);
        var outside = test.WorkFile("external");
        Directory.CreateDirectory(outside);
        try { Directory.CreateSymbolicLink(sub, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // An NTFS junction exercises the same reparse-point guard on
            // machines without Developer Mode or the symlink privilege.
            var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var info = new System.Diagnostics.ProcessStartInfo(powershell)
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                    "New-Item -ItemType Junction -Path $env:TEST_LINK -Target $env:TEST_TARGET -ErrorAction Stop | Out-Null" }
            };
            info.Environment["TEST_LINK"] = sub;
            info.Environment["TEST_TARGET"] = outside;
            using var child = System.Diagnostics.Process.Start(info)!;
            child.WaitForExit();
            Check(child.ExitCode == 0 && File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint), "Cannot create test junction");
        }
        try
        {
            Throws<IOException>(() => PackageInstaller.Apply(package, test.Install, stage, test.WorkFile("bak2"), () => true));
            Check(!Directory.EnumerateFileSystemEntries(outside).Any(), "Wrote through directory symlink");
        }
        finally { Directory.Delete(sub); }
        Console.WriteLine("PASS PackageRejectsRedirectedDestinations");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr securityAttributes);

    private static FileEntry Entry(string name, string text) => new(name, Encoding.UTF8.GetByteCount(text),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));

    private static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T exception) { return exception; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("FluentDiff.Packages.");
        public string Install => _root.FullName;
        public string At(string name) => Path.Combine(Install, name);
        public string WorkFile(string name) => Path.Combine(Install, ".fluentdiff-update-test", name);
        public string Read(FileEntry file) => File.ReadAllText(At(file.Name));

        public FileEntry Put(string name, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
            File.WriteAllText(At(name), text);
            return Entry(name, text);
        }

        public string Prepare(ReleasePackage package, bool delta, CancellationToken token = default)
        {
            var stage = WorkFile(Path.GetRandomFileName());
            var archive = WorkFile(delta ? package.Delta!.Name : package.Full.Name);
            PackageInstaller.Prepare(package, delta, archive, Install, stage, token);
            return stage;
        }

        public FileEntry Zip(params (string Path, string Text)[] entries) => WriteZip(entries, null);
        public FileEntry ZipWithAttributes(int attributes) => WriteZip([("App/safe.txt", "ok")], attributes);

        private FileEntry WriteZip((string Path, string Text)[] entries, int? attributes)
        {
            var name = Path.GetRandomFileName() + ".zip";
            Directory.CreateDirectory(WorkFile(""));
            var path = WorkFile(name);
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (var (entryName, data) in entries)
                {
                    var entry = archive.CreateEntry(entryName);
                    if (attributes.HasValue) entry.ExternalAttributes = attributes.Value;
                    using var output = entry.Open();
                    output.Write(Encoding.UTF8.GetBytes(data));
                }
            }
            using var input = File.OpenRead(path);
            return new(name, input.Length, Convert.ToHexString(SHA256.HashData(input)));
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
