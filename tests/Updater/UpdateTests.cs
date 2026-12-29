using System.Net;
using System.IO.Compression;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using FluentDiff.Updates;

internal static class UpdateTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        string id = ReleaseClient.Lite;
        string sha = new('A', 64);
        FileEntry[] files = ReleaseClient.RequiredFiles
            .Select(name => new FileEntry(name, 100, sha)).ToArray();
        var p = new ReleasePackage(id, new(id + ".zip", 1000, sha), files,
            new("1.9.0", id + "-from-1.9.0.zip", 90, sha, []));
        byte[] Serialize(ReleasePackage pack, string version = "1.10.0") =>
            JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest(1, version, [pack]), JsonSerializerOptions.Web);
        byte[] Sign(byte[] bytes) => key.SignData(bytes, HashAlgorithmName.SHA256);
        byte[] original = Serialize(p);
        var sig = Sign(original);
        var verified = ReleaseClient.Verify(original, sig, id, pub);
        Check(verified.Version > new Version(1, 9, 0) && verified.Increment(new Version(1, 9, 0))?.Size == 90,
            "Semantic version or delta selection failed");
        Check(verified.Increment(new Version(1, 8, 0)) == null, "Incorrect delta base");
        void Reject(byte[] manifest, byte[]? signature = null, string? other = null)
        {
            try { ReleaseClient.Verify(manifest, signature ?? Sign(manifest), other ?? id, pub); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted invalid metadata");
        }
        Reject([..original, 32], sig);
        Reject(original, sig[..^1]);
        Reject(Serialize(p, "1.10.0-beta"));
        Reject(Serialize(p with { Full = p.Full with { Name = "../test.zip" } }));
        Reject(Serialize(p with { Delta = p.Delta! with { From = "1.11.0" } }));
        Reject(original, sig, ReleaseClient.Portable);
        Reject(Serialize(p with { Files = [..files, new FileEntry("../escape", 10, sha)] }));
        Reject(Serialize(p with { Files = [..files, new FileEntry("MAINWINDOW.XBF", 10, sha)] }));
        Reject(Serialize(p with { Files = [..files, new FileEntry("coreclr.dll", 10, sha)] }));
        Reject(Serialize(p with { Delta = p.Delta! with { Removed = [files[0]] } }));
        Reject(Serialize(p with { Files = files[1..] }));
        var portable = p with
        {
            Id = ReleaseClient.Portable,
            Full = new(ReleaseClient.Portable + ".zip", 1500, sha),
            Files = [..files, new FileEntry("coreclr.dll", 500, sha)],
            Delta = null
        };
        var both = JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest(1, "1.10.0", [p, portable]), JsonSerializerOptions.Web);
        Check(ReleaseClient.Verify(both, Sign(both), ReleaseClient.Portable, pub).Package.Id == ReleaseClient.Portable,
            "Portable edition selected the wrong archive");
        Reject(JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest(1, "1.10.0", [p, p]), JsonSerializerOptions.Web));
        Console.WriteLine("PASS ReleaseSignatureVersionAndEdition");

        using var http = new HttpClient(new Handler(path => path switch
        {
            "latest/download/updates.json" => original,
            "latest/download/updates.sig" => sig,
            _ => throw new InvalidOperationException(path)
        }));
        var client = new ReleaseClient(http, pub);
        var latest = await client.CheckAsync(id, default);
        try
        {
            await client.PrepareAsync(latest, latest.Version, "", "", new Progress<DownloadProgress>(), default);
            throw new InvalidOperationException("Attempted a reinstall");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("相同")) { }
        try
        {
            await client.CheckAsync(id, new CancellationToken(true));
            throw new InvalidOperationException("Cancellation ignored");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS ReleaseDiscoveryCancellationAndDowngradeGuard");

        await CheckProgressAsync(latest);
        Console.WriteLine("PASS DownloadProgressAndFallback");
        await CheckInstallationAsync(key, pub);
    }

    // A complete network-free rehearsal of signed releases. Serve actual ZIP
    // bytes over the fake transport; never run binaries from these fixtures.
    private static async Task CheckInstallationAsync(ECDsa signingKey, string pub)
    {
        byte[] SerializeZip(IEnumerable<KeyValuePair<string, byte[]>> payload, string prefix)
        {
            using var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var pair in payload)
                {
                    using var stream = zip.CreateEntry(prefix + pair.Key).Open();
                    stream.Write(pair.Value);
                }
            return data.ToArray();
        }
        static FileEntry FileInfo(string name, byte[] bytes) =>
            new(name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));

        foreach (var edition in new[] { ReleaseClient.Lite, ReleaseClient.Portable })
        {
            var files = ReleaseClient.RequiredFiles.ToDictionary(name => name, name => Encoding.UTF8.GetBytes("payload " + name));
            if (edition == ReleaseClient.Portable) files["coreclr.dll"] = "runtime"u8.ToArray();
            files["Samples/Demo/main.c"] = "example"u8.ToArray();
            byte[] full = SerializeZip(files, edition + "/");
            byte[] delta = SerializeZip(files.Where(x => x.Key == "FluentDiff.exe"), "");
            string deltaName = edition + "-from-0.5.0.zip";
            var package = new ReleasePackage(edition, FileInfo(edition + ".zip", full),
                files.Select(x => FileInfo(x.Key, x.Value)).ToArray(),
                new DeltaAsset("0.5.0", deltaName, delta.Length, FileInfo(deltaName, delta).Sha256, []));
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new UpdateManifest(1, "0.6.0", [package]), JsonSerializerOptions.Web);
            byte[] signature = signingKey.SignData(manifest, HashAlgorithmName.SHA256);

            foreach (string scenario in new[] { "incremental", "corrupt-delta", "missing-local-file" })
            {
                var root = Directory.CreateTempSubdirectory("FluentDiff.Rehearsal.");
                try
                {
                    string install = root.FullName;
                    var work = root.CreateSubdirectory(".fluentdiff-update-" + Guid.NewGuid().ToString("N")).FullName;
                    foreach (var item in files)
                    {
                        if (scenario == "missing-local-file" && item.Key == "FluentDiff.pri") continue;
                        string path = Path.Combine(install, item.Key);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        await File.WriteAllBytesAsync(path, item.Key == "FluentDiff.exe" ? "old"u8.ToArray() : item.Value);
                    }
                    using var http = new HttpClient(new Handler(path => path switch
                    {
                        "latest/download/updates.json" => manifest,
                        "latest/download/updates.sig" => signature,
                        _ when path == $"download/v0.6.0/{deltaName}" => scenario == "corrupt-delta" ? new byte[delta.Length] : delta,
                        _ when path == $"download/v0.6.0/{edition}.zip" => full,
                        _ => throw new InvalidOperationException("Unexpected path " + path)
                    }));
                    var client = new ReleaseClient(http, pub);
                    var release = await client.CheckAsync(ReleaseClient.Edition(install), default);
                    var progress = new ProgressLog();
                    bool incremental = await client.PrepareAsync(release, new Version(0, 5, 0), install, work, progress, default);
                    Check(incremental == (scenario == "incremental") && progress[0].Incremental && progress[^1].Incremental == incremental,
                        $"Unexpected download selection: {edition} {scenario}");
                    Check(File.ReadAllText(Path.Combine(install, "FluentDiff.exe")) == "old", "Preparation wrote into installation");
                    PackageInstaller.Apply(release.Package, install, Path.Combine(work, incremental ? "delta" : "full"),
                        Path.Combine(work, "backup"), () => true);
                    foreach (var item in files)
                        Check(File.ReadAllBytes(Path.Combine(install, item.Key)).SequenceEqual(item.Value),
                            $"Unexpected installed bytes: {edition} {item.Key}");
                }
                finally { root.Delete(true); }
            }
            Console.WriteLine($"PASS {edition} signed incremental install and two full fallbacks");
        }
    }

    // Report synchronously so all observations are complete when PrepareAsync returns.
    private sealed class ProgressLog : List<DownloadProgress>, IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => Add(value);
    }

    private static async Task CheckProgressAsync(SignedRelease release)
    {
        var current = new Version(1, 9, 0);
        var patch = release.Increment(current)!;
        var full = release.Package.Full;
        ProgressLog log = [];
        using var http = new HttpClient(new Handler(path =>
        {
            bool incremental = path.EndsWith(patch.Name, StringComparison.Ordinal);
            var asset = incremental ? patch : full;
            Check(log[^1] == new DownloadProgress(UpdatePhase.Download, incremental, 0, asset.Size),
                "Package type and size must be reported before the first byte");
            // Equal-length invalid data reaches verification and triggers fallback.
            return new byte[asset.Size];
        }));
        var root = Directory.CreateTempSubdirectory("FluentDiff.Progress.");
        try
        {
            var work = root.CreateSubdirectory("work");
            await new ReleaseClient(http).PrepareAsync(release, current, root.FullName, work.FullName, log, default);
            throw new InvalidOperationException("Accepted invalid download");
        }
        catch (InvalidDataException) { }
        finally { root.Delete(true); }

        Check(log.SequenceEqual([
            new(UpdatePhase.Download, true, 0, patch.Size),
            new(UpdatePhase.Download, true, patch.Size, patch.Size),
            new(UpdatePhase.Verify, true, patch.Size, patch.Size),
            new(UpdatePhase.Download, false, 0, full.Size),
            new(UpdatePhase.Download, false, full.Size, full.Size),
            new(UpdatePhase.Verify, false, full.Size, full.Size)
        ]), "Missing or stale progress after delta fallback");
        Check(default(DownloadProgress).Percent == 0 &&
            new DownloadProgress(UpdatePhase.Download, true, 1, 4).Percent == 25 &&
            log[^1].Percent == 100, "Invalid progress percentage");
    }

    private sealed class Handler(Func<string, byte[]> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.AbsoluteUri;
            string prefix = ReleaseClient.Releases + "/";
            Check(url.StartsWith(prefix, StringComparison.Ordinal), "Unexpected download origin");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(response(url[prefix.Length..])) });
        }
    }
}
