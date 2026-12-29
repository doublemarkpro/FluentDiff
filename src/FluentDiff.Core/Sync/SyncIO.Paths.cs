using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

public static partial class SyncIO
{
    public static void ValidateRoots(string leftRoot, string rightRoot)
    {
        using var dirs = new DirectoryLocks();
        CheckRoots(dirs, Root(leftRoot), Root(rightRoot), null);
    }

    private static void CheckRoots(DirectoryLocks dirs, string left, string right, string? backup)
    {
        var a = dirs.Require(left);
        var b = dirs.Require(right);
        static bool Overlap(string p, string q)
        {
            p = p.TrimEnd('\\') + '\\';
            q = q.TrimEnd('\\') + '\\';
            return p.StartsWith(q, StringComparison.OrdinalIgnoreCase) || q.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }
        if (Overlap(a, b) || dirs.Contains(left, right) || dirs.Contains(right, left))
            throw new IOException("同步目录不能相同或互相嵌套。");
        if (backup == null) return;
        string dest = dirs.Resolve(backup, create: false, out _);
        if (Overlap(a, dest) || Overlap(b, dest) || dirs.Contains(left, backup) || dirs.Contains(right, backup)
            || dirs.Contains(backup, left) || dirs.Contains(backup, right))
            throw new IOException("备份位置不能与任一同步目录重叠。");
    }

    private static string Root(string root)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("安全同步需要 Windows 文件标识。");
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new IOException("请选择完整的本地目录或共享目录路径。");
        ValidatePathSpelling(root);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException("同步不支持设备路径。");
        string tail = full[Path.GetPathRoot(full)!.Length..].TrimStart('\\');
        if (tail.Length > 0) foreach (string part in tail.Split('\\')) CheckName(part);
        return full;
    }

    private static string Relative(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || Path.IsPathRooted(relative))
            throw new IOException("同步需要以 / 分隔的安全相对路径。");
        foreach (string part in relative.Split('/')) CheckName(part);
        return relative.Replace('/', Path.DirectorySeparatorChar);
    }

    private static readonly char[] InvalidNames = Path.GetInvalidFileNameChars();

    /// <summary>Reject ambiguous Windows names before resolving a user-supplied path.</summary>
    public static void ValidatePathSpelling(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        // GetFullPath strips a trailing dot or space, even on an intermediate
        // directory. Refuse these aliases before resolving the requested path.
        foreach (var part in path.AsSpan().SplitAny("/\\"))
        {
            var name = path.AsSpan(part);
            if (!name.IsEmpty && name[^1] is ('.' or ' ') && !name.SequenceEqual(".") && !name.SequenceEqual(".."))
                throw new IOException("路径中的名称不能以空格或句点结尾。");
        }
    }

    internal static void CheckName(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(InvalidNames) >= 0)
            throw new IOException("路径含非法字符、空段或有歧义的名称。");
        var stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
            throw new IOException("不能使用保留的设备名称。");
    }

    // Open every ancestor without following reparses or sharing DELETE. Keep
    // these handles through the commit so a parent cannot be renamed away.
    internal sealed class DirectoryLocks : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> _handles = new(StringComparer.Ordinal);

        public SafeFileHandle Handle(string path) => _handles[path];

        // A share and a local drive can name the same directory even when their
        // normalized names differ. Also compare IDs along the existing prefixes.
        public bool Contains(string root, string child)
        {
            if (!_handles.TryGetValue(root, out var handle) || !TryId(handle, out var rootId)) return false;
            for (var p = new DirectoryInfo(child); p != null; p = p.Parent)
                if (_handles.TryGetValue(p.FullName, out var h) && TryId(h, out var id) && rootId == id) return true;
            return false;
        }

        public string Require(string path)
        {
            string final = Resolve(path, false, out bool found);
            return found ? final : throw new DirectoryNotFoundException($"目录不存在或已发生变化。{path}");
        }

        public string Resolve(string path, bool create, out bool found)
        {
            var components = new Stack<string>();
            for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
                components.Push(current.FullName);

            string? existing = null;
            while (components.TryPop(out string? folder))
            {
                if (!_handles.ContainsKey(folder))
                {
                    var handle = OpenDirectory(folder);
                    if (handle == null && create && existing != null)
                    {
                        Directory.CreateDirectory(folder);
                        handle = OpenDirectory(folder);
                    }
                    if (handle == null)
                    {
                        if (existing == null || create) throw new DirectoryNotFoundException($"目录不存在。{folder}");
                        found = false;
                        return Path.Join(Canonical(_handles[existing]), Path.GetRelativePath(existing, path));
                    }
                    _handles.Add(folder, handle);
                }
                existing = folder;
            }
            found = true;
            return Canonical(_handles[existing!]);
        }

        public void Dispose()
        {
            foreach (var handle in _handles.Values) handle.Dispose();
        }
    }

    private const uint OpenReparse = 0x00200000, BackupSemantics = 0x02000000;
    private static SafeFileHandle? OpenDirectory(string path)
    {
        // Attribute-only handles do not participate in Windows share checks.
        // FILE_LIST_DIRECTORY makes the absence of FILE_SHARE_DELETE effective.
        const uint listDirectory = 1, readAttributes = 0x80;
        var handle = CreateFileW(NativePath(path), listDirectory | readAttributes, FileShare.ReadWrite, 0,
            FileMode.Open, BackupSemantics | OpenReparse, 0);
        if (handle.IsInvalid) return MissingOrThrow(handle, path);
        try
        {
            var flags = File.GetAttributes(handle);
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException($"路径包含链接、重解析点或非目录。{path}");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static string Canonical(SafeFileHandle handle)
    {
        // Resolve short names and drive aliases before testing containment.
        var buffer = new StringBuilder(512);
        uint count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (count >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)count + 1));
            count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (count == 0 || count >= buffer.Capacity)
            throw new IOException("无法核对目录的真实位置。", new Win32Exception(Marshal.GetLastWin32Error()));
        return buffer.ToString();
    }

    private static SafeFileHandle? MissingOrThrow(SafeFileHandle handle, string path)
    {
        int code = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (code is 2 or 3) return null;
        throw new IOException($"无法访问路径。{path}", new Win32Exception(code));
    }

    private static string NativePath(string full) => full.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DirectoryId(ulong Volume, ulong Low, ulong High);

    private static bool TryId(SafeFileHandle handle, out DirectoryId id) =>
        GetFileInformationByHandleEx(handle, 18, out id, 24) && (id.Low | id.High) != 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out DirectoryId id, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint count, uint flags);
}
