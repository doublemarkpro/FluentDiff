using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FluentDiff.Core;

public static class ReportDestination
{
    private const string InputFile = "报告不能覆盖参与比较的文件。请换一个文件名。";
    private const string InputFolder = "请将报告保存到比较目录及其子目录之外。";
    private const string Linked = "报告不能保存到链接文件或链接目录。请直接选择普通文件夹。";
    private const string Invalid = "无法确认报告保存位置。请选择现有、可访问的普通文件夹。";

    // Run on a worker thread: resolving a network path can block. Compare
    // both lexical and physical locations, including the parent of a new file.
    public static void Validate(string path, IEnumerable<string?> files, IEnumerable<string?> folders)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException(Invalid);
            SyncIO.ValidatePathSpelling(path);
            string output = Path.GetFullPath(path);
            string name = Path.GetFileName(output);
            if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException(Invalid);

            var folder = new DirectoryInfo(Path.GetDirectoryName(output)!);
            for (var parent = folder; parent != null; parent = parent.Parent)
            {
                if (!parent.Exists) throw new InvalidDataException(Invalid);
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0 && parent.LinkTarget != null)
                    throw new InvalidDataException(Linked);
            }

            string physicalParent = Resolve(folder.FullName, directory: true);
            string physicalOutput = Path.Combine(physicalParent, name);
            if (Attributes(output) is { } attributes)
            {
                if ((attributes & FileAttributes.Directory) != 0) throw new InvalidDataException(Invalid);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(Linked);
                physicalOutput = Resolve(output, directory: false, checkLinks: true);
            }

            foreach (string? file in files)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                string input = Path.GetFullPath(file);
                if (output.Equals(input, PathComparison) ||
                    Attributes(input) != null && physicalOutput.Equals(Resolve(input, directory: false), PathComparison))
                    throw new InvalidDataException(InputFile);
            }

            foreach (string? source in folders)
            {
                if (string.IsNullOrWhiteSpace(source)) continue;
                string input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
                if (Within(output, input) || Within(physicalOutput, Resolve(input, directory: true)))
                    throw new InvalidDataException(InputFolder);
            }
        }
        catch (Exception ex) when (ex is not InvalidDataException && FileVerification.IsFileError(ex))
        {
            throw new InvalidDataException(Invalid, ex);
        }
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Within(string file, string folder)
    {
        if (!Path.EndsInDirectorySeparator(folder)) folder += Path.DirectorySeparatorChar;
        return file.StartsWith(folder, PathComparison);
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string Resolve(string path, bool directory, bool checkLinks = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            var target = directory ? Directory.ResolveLinkTarget(path, true) : File.ResolveLinkTarget(path, true);
            return target?.FullName ?? path;
        }

        // Ask for metadata only. FILE_FLAG_BACKUP_SEMANTICS permits directory
        // handles; the default final path normalizes 8.3 aliases and junctions.
        const uint backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            FileMode.Open, backupSemantics, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (checkLinks)
        {
            const int fileStandardInfo = 1;
            if (!GetFileInformationByHandleEx(handle, fileStandardInfo, out var info, Marshal.SizeOf<StandardInfo>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (info.Links > 1) throw new InvalidDataException(Linked);
        }

        char[] buffer = new char[512];
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length < buffer.Length) return new string(buffer, 0, (int)length);
            buffer = new char[length + 1];
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        internal long AllocationSize, EndOfFile;
        internal uint Links;
        internal byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out StandardInfo info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);
}
