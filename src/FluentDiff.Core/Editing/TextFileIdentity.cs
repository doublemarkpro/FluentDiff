using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

// Metadata is read from the file we actually opened. A path, size and timestamp
// alone cannot distinguish replacing the original with a different file.
internal readonly record struct TextFileIdentity(
    uint Volume, ulong Id, long Created, long Modified, long Length, uint Links, FileAttributes Attributes)
{
    internal bool SameObject(TextFileIdentity other) => Volume == other.Volume && Id == other.Id;

    internal void RequireWritable()
    {
        if (Attributes.HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException("目标文件为只读，未写入。");
        if (Links != 1) throw new IOException("目标文件包含硬链接或链接数未知，无法安全替换。");
    }

    internal static TextFileIdentity Read(SafeFileHandle file)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("安全文本快照需要 Windows 文件标识。");
        if (!GetFileInformationByHandle(file, out var info))
            throw new IOException("无法核对文件标识，请重新打开。", new Win32Exception(Marshal.GetLastWin32Error()));
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("仅支持普通文件，不能写入目录、设备或链接。");
        if ((info.IndexHigh | info.IndexLow) == 0) throw new IOException("无法取得可靠的文件标识，无法安全写回。");
        return new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.CreationHigh << 32) | info.CreationLow, ((long)info.WriteHigh << 32) | info.WriteLow,
            ((long)info.LengthHigh << 32) | info.LengthLow, info.Links, info.Attributes);
    }

    // Never write the draft under a more permissive inherited ACL. ReplaceFile
    // preserves the destination's ACL and moves the actual original to .bak.
    internal static FileStream CreateDraft(string path, bool encrypted)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("安全写入需要 Windows 文件权限。");
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("无法确定当前用户，未创建临时文件。");
        var permissions = new FileSecurity();
        permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        permissions.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        var options = FileOptions.Asynchronous | (encrypted ? FileOptions.Encrypted : FileOptions.None);
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 65536,
            options, permissions);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal FileAttributes Attributes;
        internal uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
}
