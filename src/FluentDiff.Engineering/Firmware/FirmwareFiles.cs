namespace FluentDiff.Engineering;

internal static class FirmwareFiles
{
    internal const string SizeMessage = "每个文件最多支持 32 MiB。";

    private static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("请选择普通文件。固件比较不跟随链接。");
        return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    // Windows denies writes and renames during the paired read. Both handles
    // are released before the more expensive parsing and range calculation.
    internal static async Task<(byte[] Left, byte[] Right)> ReadPairAsync(
        string left, string right, bool raw, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var a = Open(left);
        using var b = Open(right);
        long n = a.Length, m = b.Length;
        if (n > BinaryDifference.MaxBytes || m > BinaryDifference.MaxBytes)
        {
            if (raw) throw new IOException(SizeMessage);
            throw new InvalidDataException(SizeMessage);
        }
        var before = new byte[(int)n];
        var after = new byte[(int)m];
        await a.ReadExactlyAsync(before, token).ConfigureAwait(false);
        await b.ReadExactlyAsync(after, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (a.Length != n || b.Length != m) throw new IOException("文件长度在读取期间发生变化，请重新比较。");
        return (before, after);
    }
}
