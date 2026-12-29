using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

public static partial class SyncIO
{
    private static readonly SemaphoreSlim Commits = new(1, 1);
    private enum Access { Read, Replace, Delete }

    public static Task<SyncStamp?> InspectAsync(string root, string relativePath, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            using var dirs = new DirectoryLocks();
            string folder = Root(root);
            dirs.Require(folder);
            string path = Path.Combine(folder, Relative(relativePath));
            using var file = await InspectOpenAsync(dirs, path, Access.Read, token).ConfigureAwait(false);
            return file?.Stamp;
        }, token);

    public static Task ApplyAsync(SyncEntry item, SyncAction action, string backupRoot,
        CancellationToken token = default) => Task.Run(async () =>
    {
        if (!item.Allows(action)) throw new IOException("此项不支持所选同步操作，请重新预览。");
        if (item.Row.IsDirectory && !(action == SyncAction.CopyToRight && item.Left != null && item.Right == null ||
                                      action == SyncAction.CopyToLeft && item.Right != null && item.Left == null))
            throw new IOException("空目录只能在缺失的一侧新建，不能删除或覆盖。");
        if (action == SyncAction.Skip) return;
        if (item.Row.Status is FolderStatus.Error or FolderStatus.Skipped or FolderStatus.Pending ||
            !item.Row.IsDirectory && item.Row.Status == FolderStatus.Directory)
            throw new IOException("同步只能操作已核验的普通文件或空目录。");
        await Commits.WaitAsync(token).ConfigureAwait(false);
        try { await CommitAsync(item, action, backupRoot, token).ConfigureAwait(false); }
        finally { Commits.Release(); }
    }, token);

    private static async Task CommitAsync(SyncEntry item, SyncAction action, string backupRoot, CancellationToken token)
    {
        using var dirs = new DirectoryLocks();
        string left = Root(item.LeftRoot), right = Root(item.RightRoot), backup = Root(backupRoot);
        string relative = Relative(item.Row.RelativePath);
        CheckRoots(dirs, left, right, backup);
        // FolderRow's absolute display paths are not trusted as an I/O authority.
        string a = Path.Combine(left, relative), b = Path.Combine(right, relative);
        bool toLeft = action is SyncAction.CopyToLeft or SyncAction.DeleteLeft;
        bool delete = action is SyncAction.DeleteLeft or SyncAction.DeleteRight;
        string targetPath = toLeft ? a : b, peerPath = toLeft ? b : a;
        if (item.Row.IsDirectory)
        {
            CreateEmpty(dirs, peerPath, targetPath, (toLeft ? item.Right : item.Left)!, token);
            return;
        }
        var access = delete ? Access.Delete : Access.Replace;
        async Task<Opened?> OpenReviewed(string path, Access mode)
        {
            try { return await InspectOpenAsync(dirs, path, mode, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"文件或访问状态可能已变化，请重新预览。{ex.Message}", ex);
            }
        }
        using var peer = await OpenReviewed(peerPath, Access.Read).ConfigureAwait(false);
        using var target = await OpenReviewed(targetPath, access).ConfigureAwait(false);
        if (peer?.Stamp != (toLeft ? item.Right : item.Left) || target?.Stamp != (toLeft ? item.Left : item.Right))
            throw Changed();
        if (target != null && peer != null && target.Identity.SameObject(peer.Identity))
            throw new IOException("两侧指向同一文件，不能同步。");

        string? backupPath = null;
        if (target != null)
            backupPath = Path.Combine(backup, toLeft ? "Left" : "Right", relative);

        token.ThrowIfCancellationRequested();
        dirs.Resolve(Path.GetDirectoryName(targetPath)!, true, out _);
        using var incoming = delete ? null :
            await Draft.CopyAsync(dirs, peer!, targetPath, token).ConfigureAwait(false);

        // Fully verify the backup at its final external location before any
        // destructive step. Keep it read-locked through the commit.
        using var verifiedBackup = backupPath == null ? null :
            await BackupAsync(dirs, target!, backupPath, token).ConfigureAwait(false);
        Recheck(dirs, peerPath, peer, Access.Read);
        Recheck(dirs, targetPath, target, access);
        token.ThrowIfCancellationRequested();
        if (delete)
        {
            // Delete the already verified object by handle, not an independently
            // resolved path that might point to a different file by now.
            byte remove = 1;
            if (!SetFileInformationByHandle(target!.Stream.SafeFileHandle, 4, ref remove, 1))
                throw new IOException($"删除失败。备份位于 {backupPath}", new Win32Exception(Marshal.GetLastWin32Error()));
            target.Dispose();
            using var check = Open(targetPath, Access.Read);
            if (check != null) throw new IOException($"删除后目标又发生变化。备份位于 {backupPath}");
        }
        else
        {
            incoming!.Publish(targetPath, replace: target != null);
            // Once published, cancellation cannot pretend the write never happened.
            using var check = await InspectOpenAsync(dirs, targetPath, Access.Read, CancellationToken.None).ConfigureAwait(false);
            if (!Matches(check, peer!.Stamp))
                throw new IOException("已写入文件，但内容复核失败，请重新预览。");
        }
    }

    private static async Task<Opened> BackupAsync(DirectoryLocks dirs, Opened original, string path, CancellationToken token)
    {
        dirs.Resolve(Path.GetDirectoryName(path)!, true, out _);
        using var draft = await Draft.CopyAsync(dirs, original, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        draft.Publish(path, replace: false);
        var backup = await InspectOpenAsync(dirs, path, Access.Read, token).ConfigureAwait(false);
        if (Matches(backup, original.Stamp)) return backup!;
        backup?.Dispose();
        throw new IOException("备份核验失败，未修改原文件。");
    }

    private sealed record Opened(FileStream Stream, TextFileIdentity Identity, SyncStamp Stamp) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    private static async Task<Opened?> InspectOpenAsync(DirectoryLocks dirs, string path, Access access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        dirs.Resolve(Path.GetDirectoryName(path)!, false, out bool found);
        if (!found) return null;
        var input = Open(path, access);
        if (input == null) return null;
        try
        {
            var id = TextFileIdentity.Read(input.SafeFileHandle);
            id.RequireWritable();
            byte[] hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
            if (TextFileIdentity.Read(input.SafeFileHandle) != id || input.Position != id.Length) throw Changed();
            return new Opened(input, id, new SyncStamp(id.Length, DateTime.FromFileTimeUtc(id.Modified),
                Convert.ToHexString(hash), $"{id.Volume:X8}-{id.Id:X16}-{id.Created:X16}"));
        }
        catch { input.Dispose(); throw; }
    }

    private static bool Matches(Opened? copy, SyncStamp source) => copy != null &&
        copy.Stamp.Length == source.Length && copy.Stamp.Hash == source.Hash && copy.Stamp.LastWriteUtc == source.LastWriteUtc;

    private static void Recheck(DirectoryLocks dirs, string path, Opened? file, Access access)
    {
        if (file != null && TextFileIdentity.Read(file.Stream.SafeFileHandle) != file.Identity) throw Changed();
        if (file != null && access != Access.Replace) return; // This handle already excludes renames.
        dirs.Resolve(Path.GetDirectoryName(path)!, false, out bool found);
        using var current = found ? Open(path, Access.Replace) : null;
        if (file == null ? current != null : current == null || TextFileIdentity.Read(current.SafeFileHandle) != file.Identity)
            throw Changed();
    }

    private static IOException Changed() => new("文件在预览后发生变化，请重新预览。");

    // Following FluentGit 2432653, GitRepository.ConflictText.cs, a same-directory
    // draft is the only input to replacement. Here every copy is streamed and
    // re-opened for a separate hash check, including the out-of-tree backup.
    private sealed class Draft(string temp, Opened verified) : IDisposable
    {
        private bool _published;

        internal static async Task<Draft> CopyAsync(DirectoryLocks dirs, Opened source, string path, CancellationToken token)
        {
            string temp = Path.Join(Path.GetDirectoryName(path), $".fluentdiff-sync-{Guid.NewGuid():N}.tmp");
            bool encrypted = source.Identity.Attributes.HasFlag(FileAttributes.Encrypted);
            FileStream output = TextFileIdentity.CreateDraft(temp, encrypted);
            try
            {
                await using (output)
                {
                    source.Stream.Position = 0;
                    await source.Stream.CopyToAsync(output, 131072, token).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                    File.SetLastWriteTimeUtc(output.SafeFileHandle, source.Stamp.LastWriteUtc);
                }
                var check = await InspectOpenAsync(dirs, temp, Access.Read, token).ConfigureAwait(false);
                if (Matches(check, source.Stamp)) return new Draft(temp, check!);
                check?.Dispose();
                throw new IOException("暂存文件内容或修改时间核验失败，未修改原文件。");
            }
            catch { File.Delete(temp); throw; }
        }

        internal void Publish(string path, bool replace)
        {
            if (TextFileIdentity.Read(verified.Stream.SafeFileHandle) != verified.Identity) throw Changed();
            verified.Dispose();
            if (replace) File.Replace(temp, path, null, ignoreMetadataErrors: false);
            else File.Move(temp, path, overwrite: false);
            _published = true;
        }

        public void Dispose()
        {
            verified.Dispose();
            if (!_published) File.Delete(temp);
        }
    }

    // Text editing uses the same atomic open of the directory entry itself.
    // A path attribute check followed by File.Open could follow a newly created link.
    internal static FileStream OpenSnapshot(string path, bool allowRename = false) =>
        Open(path, allowRename ? Access.Replace : Access.Read) ?? throw new FileNotFoundException("文件已不存在，请重新加载。", path);

    private static FileStream? Open(string path, Access access)
    {
        const uint read = 0x80000000, delete = 0x10000, sequential = 0x08000000, asyncIO = 0x40000000;
        var share = access switch
        {
            Access.Delete => FileShare.None,
            Access.Replace => FileShare.Read | FileShare.Delete,
            _ => FileShare.Read
        };
        var handle = CreateFileW(NativePath(path), access == Access.Delete ? read | delete : read, share, 0,
            FileMode.Open, OpenReparse | sequential | asyncIO, 0);
        if (handle.IsInvalid) { MissingOrThrow(handle, path); return null; }
        try
        {
            if (File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("不支持链接或重解析点。");
            return new FileStream(handle, FileAccess.Read, 65536, isAsync: true);
        }
        catch { handle.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte info, uint size);
}
