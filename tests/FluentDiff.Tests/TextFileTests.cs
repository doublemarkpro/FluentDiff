using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class TextFileTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("FluentDiff-TextSave-");
        try
        {
            await EncodingsAsync(temp);
            await PreconditionChecksAsync(temp);
            await CreateAndRaceAsync(temp);
            await LinksAsync(temp);
            var sensitive = await TextFileSnapshot.CreateAsync(Path.Join(temp.FullName, ".env"), "token=A");
            static void RequirePrivate(string path)
            {
                var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
                var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                using var user = WindowsIdentity.GetCurrent();
                // ReplaceFile may set the DACL auto-inherited flag even on a
                // protected ACL. Check real grants rather than SDDL spelling.
                Check(security.AreAccessRulesProtected && rules.Count > 0, "draft has a protected ACL");
                foreach (FileSystemAccessRule rule in rules)
                    Check(rule.IdentityReference.Equals(user.User) && rule.AccessControlType == AccessControlType.Allow &&
                        rule.FileSystemRights == FileSystemRights.FullControl && !rule.IsInherited,
                        "access is limited to the current user");
            }
            RequirePrivate(sensitive.Path);
            var secured = await sensitive.SaveAsync("token=B");
            RequirePrivate(secured.Path);
            RequirePrivate(secured.BackupPath!);
            Check(!temp.EnumerateFiles("*.tmp").Any(), "never leave drafts in the source directory");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static async Task EncodingsAsync(DirectoryInfo temp)
    {
        (Encoding Format, TextCodec Codec, string Label)[] cases = [
            (new UTF8Encoding(false, true), TextCodec.Auto, "UTF-8"),
            (new UTF8Encoding(true, true), TextCodec.Auto, "UTF-8 BOM"),
            (new UnicodeEncoding(false, true, true), TextCodec.Auto, "UTF-16 LE BOM"),
            (new UnicodeEncoding(true, true, true), TextCodec.Auto, "UTF-16 BE BOM"),
            (new UnicodeEncoding(false, false, true), TextCodec.Utf16LE, "UTF-16 LE"),
            (new UnicodeEncoding(true, false, true), TextCodec.Utf16BE, "UTF-16 BE"),
            (CodePagesEncodingProvider.Instance.GetEncoding(936)!, TextCodec.Auto, "GBK")
        ];
        const string source = "温度\r\n缓存\r行尾空白  \n无尾换行";
        const string changed = "温度\r\n新数据\n行尾空白  \r";
        foreach (var (encoding, codec, label) in cases)
        {
            var path = Path.Combine(temp.FullName, label + " 输入.txt");
            byte[] Encode(string value) => [.. encoding.GetPreamble(), .. encoding.GetBytes(value)];
            await File.WriteAllBytesAsync(path, Encode(source));
            var input = await TextFileSnapshot.LoadAsync(path, codec);
            Check(input.Content == source && input.EncodingName == label && input.BackupPath == null, "decode " + label);
            Check(ReferenceEquals(input, await input.SaveAsync(source)), "no-op " + label);
            var output = await input.SaveAsync(changed);
            Check(output.Content == changed && output.EncodingName == label && output.BackupPath != null &&
                Path.GetDirectoryName(output.BackupPath) == temp.FullName && output.BackupPath.EndsWith(".bak") &&
                File.ReadAllBytes(output.BackupPath).SequenceEqual(Encode(source)) &&
                File.ReadAllBytes(path).SequenceEqual(Encode(changed)), "BOM, mixed endings, and backup " + label);
            Check(!input.BytesEqual(output) && output.BytesEqual(await TextFileSnapshot.LoadAsync(path, codec)),
                "independent raw bytes " + label);
            var next = await output.SaveAsync("中文");
            Check(next.BackupPath != output.BackupPath && File.ReadAllBytes(next.BackupPath!).SequenceEqual(Encode(changed)) &&
                File.ReadAllBytes(output.BackupPath!).SequenceEqual(Encode(source)), "successive backups " + label);
            if (label == "GBK")
            {
                await RejectAsync<InvalidDataException>(() => next.SaveAsync("中文🙂"));
                Check(File.ReadAllBytes(path).SequenceEqual(Encode("中文")), "GBK rejection keeps exact bytes");
            }
        }
        var invalid = Path.Combine(temp.FullName, "bad-text.txt");
        await File.WriteAllBytesAsync(invalid, [0xEF, 0xBB, 0xBF, 0xFF]);
        await RejectAsync<InvalidDataException>(() => TextFileSnapshot.LoadAsync(invalid));
        await File.WriteAllBytesAsync(invalid, [0xFF, 0xFE, 0x00, 0x00]);
        await RejectAsync<InvalidDataException>(() => TextFileSnapshot.LoadAsync(invalid));
        await File.WriteAllBytesAsync(invalid, [0x00, 0x01, 0x02]);
        await RejectAsync<InvalidDataException>(() => TextFileSnapshot.LoadAsync(invalid));
        using (var large = File.Create(invalid)) large.SetLength(TextComparer.MaxFileBytes + 1L);
        await RejectAsync<InvalidDataException>(() => TextFileSnapshot.LoadAsync(invalid));
    }

    private static async Task PreconditionChecksAsync(DirectoryInfo temp)
    {
        string path = Path.Combine(temp.FullName, "state.txt");
        var input = await TextFileSnapshot.CreateAsync(path, "old");
        DateTime timestamp = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "ext");
        File.SetLastWriteTimeUtc(path, timestamp);
        await RejectAsync<IOException>(() => input.SaveAsync("edit"));
        Check(await File.ReadAllTextAsync(path) == "ext", "same size and time are insufficient");

        input = await TextFileSnapshot.LoadAsync(path);
        string other = Path.Combine(temp.FullName, "other.txt");
        File.Move(path, other);
        File.Copy(other, path);
        await RejectAsync<IOException>(() => input.SaveAsync("edit"));
        Check(File.ReadAllText(path) == "ext", "replaced object with identical bytes rejected");
        input = await TextFileSnapshot.LoadAsync(path);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        try
        {
            var readOnly = await TextFileSnapshot.LoadAsync(path);
            Check(readOnly.IsReadOnly, "load read-only for comparison");
            await RejectAsync<UnauthorizedAccessException>(() => readOnly.SaveAsync("edit"));
            await RejectAsync<UnauthorizedAccessException>(() => input.SaveAsync("edit"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        input = await TextFileSnapshot.LoadAsync(path);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await RejectAsync<IOException>(() => input.SaveAsync("edit"));
        await RejectAsync<InvalidDataException>(() => input.SaveAsync("bad\0text"));
        await RejectAsync<InvalidDataException>(() => input.SaveAsync("\uD800"));
        await RejectAsync<OperationCanceledException>(() => input.SaveAsync("cancelled", new(true)));
        await RejectAsync<OperationCanceledException>(() => TextFileSnapshot.LoadAsync(path, token: new(true)));
        await RejectAsync<IOException>(() => TextFileSnapshot.CreateAsync(path + ":stream", "alternate"));
        foreach (var name in new[] { "NUL.txt", "COM¹.log", "aux .ini", "trailing.", "trailing " })
            await RejectAsync<IOException>(() => TextFileSnapshot.CreateAsync(Path.Join(temp.FullName, name), "invalid"));
        string folder = temp.CreateSubdirectory("regular").FullName;
        await RejectAsync<IOException>(() => TextFileSnapshot.CreateAsync(Path.Join(folder + ".", "result.txt"), "invalid"));
        Check(!Directory.EnumerateFileSystemEntries(folder).Any(), "ambiguous parent must stay unchanged");
        File.Delete(path);
        await RejectAsync<IOException>(() => input.SaveAsync("gone"));
        Check(!File.Exists(path) && !temp.EnumerateFiles("state.txt.*.bak").Any(), "failed saves retain no drafts or backups");
    }

    private static async Task CreateAndRaceAsync(DirectoryInfo temp)
    {
        string path = Path.Combine(temp.FullName, "new.txt");
        await RejectAsync<OperationCanceledException>(() => TextFileSnapshot.CreateAsync(path, "cancel", new(true)));
        await RejectAsync<InvalidDataException>(() => TextFileSnapshot.CreateAsync(path, "\0"));
        Check(!File.Exists(path), "failed create leaves nothing");
        var input = await TextFileSnapshot.CreateAsync(path, "中文\n");
        Check(input.EncodingName == "UTF-8" && input.BackupPath == null &&
            File.ReadAllBytes(path).AsSpan().SequenceEqual("中文\n"u8), "create UTF-8 without BOM");
        await RejectAsync<IOException>(() => TextFileSnapshot.CreateAsync(path, "overwrite"));
        var same = await TextFileSnapshot.LoadAsync(path);
        Check(input.SameFile(same) && input.BytesEqual(same), "same physical input");
        var attempts = await Task.WhenAll(TrySaveAsync(input, "1"), TrySaveAsync(same, "2"));
        Check(attempts.Count(x => x) == 1 && File.ReadAllText(path) is "1" or "2" &&
            File.ReadAllText(temp.EnumerateFiles("new.txt.*.bak").Single().FullName) == "中文\n",
            "concurrent sessions do not overwrite each other's changes");
        static async Task<bool> TrySaveAsync(TextFileSnapshot expected, string text)
        {
            try { await expected.SaveAsync(text); return true; }
            catch (IOException) { return false; }
        }
    }

    private static async Task LinksAsync(DirectoryInfo temp)
    {
        string path = Path.Combine(temp.FullName, "plain.txt"), alias = Path.Combine(temp.FullName, "alias.txt");
        var input = await TextFileSnapshot.CreateAsync(path, "old");
        File.CreateHardLink(alias, path);
        var link = await TextFileSnapshot.LoadAsync(alias);
        Check(link.HasMultipleLinks && input.SameFile(link), "hard link alias identification");
        await RejectAsync<IOException>(() => input.SaveAsync("edit"));
        await RejectAsync<IOException>(() => link.SaveAsync("edit"));
        File.Delete(alias);
        Check(File.ReadAllText(path) == "old", "hard-linked data untouched");
        try { File.CreateSymbolicLink(alias, path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return; }
        try
        {
            await RejectAsync<IOException>(() => TextFileSnapshot.LoadAsync(alias));
            await RejectAsync<IOException>(() => TextFileSnapshot.CreateAsync(alias, "invalid"));
        }
        finally { File.Delete(alias); }
    }

    private static async Task RejectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Text save regression: expected {typeof(T).Name}.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Text save regression: " + message);
    }
}
