using FluentDiff.Updates;

if (args is ["--verify-release", _] or ["--verify-release", _, _])
{
    VerifyRelease(Path.GetFullPath(args[1]), args.Length == 3 ? Path.GetFullPath(args[2]) : null);
    return;
}
if (args.Length != 0) throw new ArgumentException("Usage: Updater [--verify-release <folder> [<previous>]]");
await UpdateTests.RunAsync();
PackageInstallerTests.Run();

static void VerifyRelease(string source, string? previous)
{
    foreach (string edition in new[] { ReleaseClient.Lite, ReleaseClient.Portable })
    {
        SignedRelease Read(string directory) => ReleaseClient.Verify(
            File.ReadAllBytes(Path.Combine(directory, "updates.json")),
            File.ReadAllBytes(Path.Combine(directory, "updates.sig")), edition);
        var latest = Read(source);
        var temp = Directory.CreateTempSubdirectory("FluentDiff.Verify.");
        try
        {
            string Full(string directory, SignedRelease release, string folder)
            {
                string stage = Path.Combine(temp.FullName, folder);
                PackageInstaller.Prepare(release.Package, false, Path.Combine(directory, release.Package.Full.Name),
                    temp.FullName, stage);
                if (ReleaseClient.Edition(stage) != edition)
                    throw new InvalidDataException("Unexpected edition: " + stage);
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(stage, "FluentDiff.exe"));
                if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != release.Version)
                    throw new InvalidDataException("Executable version and manifest differ");
                return stage;
            }
            Full(source, latest, "full");
            Console.WriteLine($"PASS {edition} v{latest.Version} signed archive with {latest.Package.Files.Length} files");
            if (previous == null) continue;
            var before = Read(previous);
            var install = Full(previous, before, "old");
            var delta = latest.Increment(before.Version) ?? throw new InvalidDataException("No applicable delta for " + edition);
            string stage = Path.Combine(temp.FullName, "delta");
            PackageInstaller.Prepare(latest.Package, true, Path.Combine(source, delta.Name), install, stage);
            PackageInstaller.Apply(latest.Package, install, stage, Path.Combine(temp.FullName, "backup"), () => true);
            Console.WriteLine($"PASS {edition} v{before.Version} -> v{latest.Version} incremental installation");
        }
        finally { temp.Delete(true); }
    }
}
