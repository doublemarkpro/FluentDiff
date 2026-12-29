using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FluentDiff.Core;

public static partial class SyncIO
{
    // Domain tag, distinct from the SHA256 of a zero-byte ordinary file.
    private static readonly string EmptyFolderHash =
        Convert.ToHexString(SHA256.HashData("FluentDiff:empty-directory:v1"u8));

    public static Task<SyncStamp?> InspectEmptyAsync(string root, string relativePath, CancellationToken token = default) =>
        Task.Run(() =>
        {
            using var dirs = new DirectoryLocks();
            var folder = Root(root);
            dirs.Require(folder);
            return InspectEmpty(dirs, Path.Combine(folder, Relative(relativePath)), token);
        }, token);

    private static SyncStamp? InspectEmpty(DirectoryLocks dirs, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        dirs.Resolve(path, false, out bool found);
        if (!found) return null;
        var handle = dirs.Handle(path);
        if (!TryId(handle, out var id))
            throw new IOException("无法核对空目录身份，请重新预览。");
        DateTime modified = File.GetLastWriteTimeUtc(handle);
        // The default overload includes hidden and system entries and throws
        // on access failure. Nothing in an unreadable directory is presumed empty.
        if (Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("目录已有内容，不再是空目录。");
        if (File.GetLastWriteTimeUtc(handle) != modified)
            throw new IOException("目录在检查期间发生变化，请重新预览。");
        token.ThrowIfCancellationRequested();
        return new SyncStamp(0, modified, EmptyFolderHash, $"D-{id.Volume:X16}-{id.High:X16}{id.Low:X16}");
    }

    private static void CreateEmpty(DirectoryLocks dirs, string source, string target, SyncStamp expected,
        CancellationToken token)
    {
        void EnsureCurrent()
        {
            try
            {
                if (InspectEmpty(dirs, source, token) == expected && InspectEmpty(dirs, target, token) == null) return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"空目录或访问状态可能已变化，请重新预览。{e.Message}", e);
            }
            throw new IOException("空目录在预览后发生变化，请重新预览。");
        }

        EnsureCurrent();
        dirs.Resolve(Path.GetDirectoryName(target)!, true, out _);
        EnsureCurrent();
        token.ThrowIfCancellationRequested();
        // Directory.CreateDirectory also succeeds on an existing directory.
        // The reviewed leaf must instead be created exclusively, with no fallback.
        if (!CreateDirectoryW(NativePath(target), 0))
            throw new IOException("创建空目录失败，目标可能已发生变化。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint attributes);
}
