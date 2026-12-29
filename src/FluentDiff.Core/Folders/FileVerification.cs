using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

internal static class FileVerification
{
    // Keep both handles open and deny writes/deletion for the whole check.
    // Compare fresh handle metadata with the scan and check the same identity
    // again even when length or an early mismatching byte settled the result.
    public static async Task<FolderRow> VerifyAsync(FolderRow row, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var a = Open(row.LeftPath!);
            using var b = Open(row.RightPath!);
            var left = Stamp.Read(a.SafeFileHandle);
            var right = Stamp.Read(b.SafeFileHandle);
            if (!left.Matches(row.LeftSize, row.LeftTime) || !right.Matches(row.RightSize, row.RightTime))
                return Changed(row);

            bool equalLengths = left.Size == right.Size;
            bool same = equalLengths && await SameBytesAsync(a, b, left.Size, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (left != Stamp.Read(a.SafeFileHandle) || right != Stamp.Read(b.SafeFileHandle))
                return Changed(row);

            return row with
            {
                Status = same ? FolderStatus.Same : FolderStatus.Different,
                Detail = same ? "已逐字节核验，内容相同" : equalLengths ? "文件中存在不同字节" : "文件长度不同"
            };
        }
        catch (Exception e) when (IsFileError(e))
        {
            return row with { Status = FolderStatus.Error, Detail = $"无法核验，请重试。{e.Message}" };
        }
    }

    private static FolderRow Changed(FolderRow row) =>
        row with { Status = FolderStatus.Error, Detail = "文件在扫描或核验期间发生变化，请重新比较" };

    internal static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException
        or Win32Exception or System.Security.SecurityException or NotSupportedException or ArgumentException;

    private static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("文件类型已改变。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async Task<bool> SameBytesAsync(FileStream left, FileStream right, long size, CancellationToken token)
    {
        const int block = 64 * 1024;
        if (size == 0) return true;
        var a = ArrayPool<byte>.Shared.Rent(block);
        var b = ArrayPool<byte>.Shared.Rent(block);
        try
        {
            while (size > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(block, size);
                await left.ReadExactlyAsync(a.AsMemory(0, count), token).ConfigureAwait(false);
                await right.ReadExactlyAsync(b.AsMemory(0, count), token).ConfigureAwait(false);
                if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count))) return false;
                size -= count;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(a);
            ArrayPool<byte>.Shared.Return(b);
        }
    }

    private readonly record struct Stamp(long Size, DateTime ModifiedUtc, uint Volume, ulong FileId)
    {
        internal bool Matches(long? size, DateTime? modified) =>
            Size == size && ModifiedUtc == modified?.ToUniversalTime();

        internal static Stamp Read(SafeFileHandle file)
        {
            if (!OperatingSystem.IsWindows())
                return new(RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file), 0, 0);
            if (!GetFileInformationByHandle(file, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            long time = ((long)info.ModifiedHigh << 32) | info.ModifiedLow;
            return new(((long)info.SizeHigh << 32) | info.SizeLow, DateTime.FromFileTimeUtc(time),
                info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, ModifiedLow, ModifiedHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    // Called only if the directory contains names that need case folding.
    // Unknown filesystem capabilities must not produce a guessed match.
    internal static bool? IsCaseSensitive(string directory)
    {
        if (!OperatingSystem.IsWindows()) return true;
        const uint readAttributes = 0x80, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(directory, readAttributes, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid) return null;
        const int caseSensitiveInfo = 23;
        if (GetFileInformationByHandleEx(handle, caseSensitiveInfo, out uint flags, sizeof(uint)))
            return (flags & 1) != 0;
        return null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint flags, uint size);
}
