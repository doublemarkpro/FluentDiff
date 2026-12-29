using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentDiff.Updates;

internal sealed record FileEntry(string Name, long Size, string Sha256);
internal sealed record DeltaAsset(string From, string Name, long Size, string Sha256, FileEntry[] Removed);
internal sealed record ReleasePackage(string Id, FileEntry Full, FileEntry[] Files, DeltaAsset? Delta);
internal sealed record UpdateManifest(int Schema, string Version, ReleasePackage[] Packages);
internal sealed record SignedRelease(Version Version, ReleasePackage Package, byte[] Manifest, byte[] Signature)
{
    internal FileEntry? Increment(Version current) =>
        Package.Delta is { } d && d.From == current.ToString(3) && d.Size < Package.Full.Size
            ? new(d.Name, d.Size, d.Sha256) : null;
}

internal enum UpdatePhase { Download, Verify }

internal readonly record struct DownloadProgress(UpdatePhase Phase, bool Incremental, long Received, long Total)
{
    public double Percent => Total > 0 ? Math.Clamp(Received * 100d / Total, 0, 100) : 0;
}

internal sealed class ReleaseClient(HttpClient http, string key = ReleaseKey.SubjectPublicKey)
{
    internal const string Releases = "https://github.com/doublemarkpro/FluentDiff/releases";
    internal const string Lite = "FluentDiff-lite-x64", Portable = "FluentDiff-win-x64";
    internal const int MaxManifest = 2 * 1024 * 1024;
    internal static Version Current => Version.Parse(typeof(ReleaseClient).Assembly.GetName().Version!.ToString(3));
    internal static string Edition(string root) => File.Exists(Path.Combine(root, "coreclr.dll")) ? Portable : Lite;

    internal static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 6 })
            { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FluentDiff/" + Current.ToString(3));
        return client;
    }

    internal async Task<SignedRelease> CheckAsync(string edition, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        // Only accept stable releases. Never follow an asset URL supplied by the manifest.
        using var manifest = new MemoryStream();
        using var signature = new MemoryStream();
        await Task.WhenAll(
            FetchAsync($"{Releases}/latest/download/updates.json", manifest, MaxManifest, null, timeout.Token),
            FetchAsync($"{Releases}/latest/download/updates.sig", signature, 64, null, timeout.Token));
        return Verify(manifest.ToArray(), signature.ToArray(), edition, key);
    }

    internal static SignedRelease Verify(byte[] bytes, byte[] signature, string edition,
        string key = ReleaseKey.SubjectPublicKey)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
        if (bytes.Length is 0 or > MaxManifest || signature.Length != 64 ||
            !ecdsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("更新清单签名无效，已停止更新。");

        UpdateManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<UpdateManifest>(bytes, ManifestOptions); }
        catch (JsonException e) { throw new InvalidDataException("更新清单格式错误。", e); }
        if (manifest is not { Schema: 1, Packages.Length: >= 1 and <= 2 } ||
            !IsVersion(manifest.Version, out var version) || edition is not (Lite or Portable))
            throw new InvalidDataException("未找到与当前版本匹配的更新清单。");

        var editions = new HashSet<string>();
        foreach (var p in manifest.Packages)
        {
            if (p == null || p.Id is not (Lite or Portable) || !editions.Add(p.Id) ||
                p.Full?.Name != p.Id + ".zip" || !ValidAsset(p.Full.Size, p.Full.Sha256) ||
                p.Files is not { Length: >= 1 and <= 4096 } ||
                RequiredFiles.Any(name => !p.Files.Any(f => f?.Name == name)) ||
                p.Files.Any(f => string.Equals(f?.Name, "coreclr.dll", StringComparison.OrdinalIgnoreCase)) != (p.Id == Portable))
                throw new InvalidDataException("完整更新包信息不正确。");
            if (p.Delta is { } delta && (!IsVersion(delta.From, out var previous) || previous >= version ||
                delta.Name != $"{p.Id}-from-{delta.From}.zip" || !ValidAsset(delta.Size, delta.Sha256) ||
                delta.Removed is not { Length: <= 4096 }))
                throw new InvalidDataException("增量更新包信息不正确。");
            PackageInstaller.ValidateManifest(p);
        }

        var selected = manifest.Packages.FirstOrDefault(p => p.Id == edition)
            ?? throw new InvalidDataException("未找到与当前版本匹配的更新包。");
        return new SignedRelease(version, selected, bytes, signature);
    }

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        MaxDepth = 12
    };

    internal static readonly string[] RequiredFiles =
    [
        "FluentDiff.exe", "FluentDiff.dll", "FluentDiff.Core.dll", "FluentDiff.Engineering.dll",
        "FluentDiff.pri", "App.xbf", "MainWindow.xbf", "CompareView.xbf",
        "Controls/UpdateDialog.xbf", "Controls/UpdateArt.xbf"
    ];

    private static bool IsVersion(string value, out Version version) =>
        Version.TryParse(value, out version!) && version.Build >= 0 && version.Revision == -1 &&
        value == version.ToString(3);

    private static bool ValidAsset(long size, string hash) =>
        size is > 0 and <= 384 * 1024 * 1024 && hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    internal async Task<bool> PrepareAsync(SignedRelease release, Version current, string install, string work,
        IProgress<DownloadProgress> progress, CancellationToken token)
    {
        if (release.Version <= current) throw new InvalidOperationException("已安装相同或更高的版本。");
        var delta = release.Increment(current);
        await WriteAsync("updates.json", release.Manifest);
        await WriteAsync("updates.sig", release.Signature);
        async Task WriteAsync(string name, byte[] bytes)
        {
            await using var output = new FileStream(Path.Combine(work, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await output.WriteAsync(bytes, token);
        }
        if (delta != null)
        {
            try
            {
                await DownloadAsync(delta, true);
                return true;
            }
            catch (Exception e) when (!token.IsCancellationRequested &&
                e is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                // The full download below reports its own total and starts at zero.
            }
        }
        token.ThrowIfCancellationRequested();
        await DownloadAsync(release.Package.Full, false);
        return false;

        async Task DownloadAsync(FileEntry asset, bool incremental)
        {
            string archive = Path.Combine(work, asset.Name);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            await using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                progress.Report(new(UpdatePhase.Download, incremental, 0, asset.Size));
                await FetchAsync($"{Releases}/download/v{release.Version}/{asset.Name}", output, asset.Size,
                    n => progress.Report(new(UpdatePhase.Download, incremental, n, asset.Size)), deadline.Token);
                if (output.Length != asset.Size) throw new InvalidDataException("下载文件不完整。");
            }
            progress.Report(new(UpdatePhase.Verify, incremental, asset.Size, asset.Size));
            string stage = Path.Combine(work, incremental ? "delta" : "full");
            await Task.Run(() => PackageInstaller.Prepare(release.Package, incremental, archive, install, stage, token), token);
        }
    }

    private async Task FetchAsync(string url, Stream target, long limit, Action<long>? report, CancellationToken token)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新文件超出预期大小。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[65536];
        long total = 0, last = 0;
        while (true)
        {
            int n = await input.ReadAsync(buffer, token);
            if (n == 0) break;
            total += n;
            if (total > limit) throw new InvalidDataException("更新文件超出预期大小。");
            await target.WriteAsync(buffer.AsMemory(0, n), token);
            if (report != null && total * 100 / limit != last)
            {
                last = total * 100 / limit;
                report(total);
            }
        }
    }
}
