using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653, Views/ExternalTools.cs. The settings contain
// only executable paths. There are no command templates, Git config or shell.
public sealed record ToolSettings(string Editor = "", string Comparer = "")
{
    public static string Profile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentDiff");

    private static string FileName(string profile)
    {
        if (!Path.IsPathFullyQualified(profile)) throw new IOException("本地应用数据目录不可用。");
        return Path.Combine(profile, "external-tools.json");
    }

    public static ToolSettings Load(string profile)
    {
        try
        {
            using var file = File.OpenRead(FileName(profile));
            if (file.Length > 256 * 1024) throw new InvalidDataException("外部工具设置文件过大，请重新配置。");
            return JsonSerializer.Deserialize<ToolSettings>(file) is { Editor: not null, Comparer: not null } settings
                ? settings : throw new InvalidDataException("外部工具设置不完整，请重新配置。");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
        catch (JsonException ex) { throw new InvalidDataException("外部工具设置无法读取，请重新配置。", ex); }
    }

    public void Save(string profile)
    {
        string path = FileName(profile);
        var editor = Editor.Length == 0 ? null : ExternalTools.Describe(Editor);
        var comparer = Comparer.Length == 0 ? null : ExternalTools.Describe(Comparer);
        if (editor is { CanEdit: false }) throw new InvalidOperationException("请选择可打开单个文件的编辑器。");
        if (comparer is { CanCompare: false }) throw new InvalidOperationException("请选择支持双文件比较的程序。");
        var normalized = new ToolSettings(editor?.Executable ?? "", comparer?.Executable ?? "");
        Directory.CreateDirectory(profile);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, normalized);
            File.Move(staging, path, overwrite: true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}

public sealed record ExternalProgram(string Name, string Executable, bool CanEdit, bool CanCompare, bool FilesOnly = false)
{
    public override string ToString() => Name;
}

public static class ExternalTools
{
    // Probe installation paths and named App Paths only. Never search PATH,
    // compared projects, the current directory or registry shell commands.
    public static IReadOnlyList<ExternalProgram> Detect()
    {
        var found = new List<ExternalProgram>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Probe(string path)
        {
            if (!Path.IsPathFullyQualified(path) || !visited.Add(path)) return;
            try { found.Add(Describe(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or NotSupportedException) { }
        }
        Probe(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots = [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Join(local, "Programs"), local
        ];
        foreach (string relative in new[]
        {
            @"WinMerge\WinMergeU.exe", @"Beyond Compare 5\BCompare.exe", @"Beyond Compare 4\BCompare.exe",
            @"Beyond Compare 3\BCompare.exe", @"KDiff3\kdiff3.exe", @"Notepad++\notepad++.exe",
            @"Microsoft VS Code\Code.exe", @"Microsoft VS Code Insiders\Code - Insiders.exe"
        })
            foreach (string root in roots) Probe(Path.Join(root, relative));
        // A per-user installation can live on a different drive. Read only its
        // default value and require the expected binary name, with no arguments.
        if (OperatingSystem.IsWindows())
        {
            foreach (string exe in new[] { "WinMergeU.exe", "BCompare.exe", "kdiff3.exe",
                "notepad++.exe", "Code.exe", "Code - Insiders.exe" })
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                    if (key?.GetValue(null) is not string value) continue;
                    string path = value.Trim();
                    if (path is ['"', .., '"']) path = path[1..^1];
                    if (Path.GetFileName(path).Equals(exe, StringComparison.OrdinalIgnoreCase)) Probe(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        return found;
    }

    public static ExternalProgram Describe(string executable)
    {
        var path = FullPath(executable);
        var name = Path.GetFileNameWithoutExtension(path);
        if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("请选择本机已安装的 .exe 文件，不要填写命令或启动参数。");
        if (name.ToLowerInvariant() is "cmd" or "powershell" or "powershell_ise" or "pwsh" or "wscript" or
            "cscript" or "mshta" or "rundll32" or "fluentdiff" ||
            path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请直接选择编辑器或比较程序，不支持命令解释器或 FluentDiff 本身。");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidOperationException("请选择本机安装的程序，不能从网络驱动器启动。");
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到程序，请重新选择。{path}", path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("请选择实际程序文件，不要使用链接。");
        return name.ToLowerInvariant() switch
        {
            "notepad" => new("记事本", path, true, false),
            "notepad++" => new("Notepad++", path, true, false),
            "code" => new("VS Code", path, true, true, true),
            "code - insiders" => new("VS Code Insiders", path, true, true, true),
            "winmergeu" or "winmerge" => new("WinMerge", path, false, true),
            "bcompare" or "bcomp" => new("Beyond Compare", path, false, true),
            "kdiff3" => new("KDiff3", path, false, true),
            _ => new(name, path, true, true)
        };
    }

    public static ProcessStartInfo Editor(string executable, string file)
    {
        var tool = Describe(executable);
        if (!tool.CanEdit) throw new InvalidOperationException("该工具不支持单文件编辑。");
        var info = StartInfo(tool);
        info.ArgumentList.Add(Existing(file, false));
        return info;
    }

    public static ProcessStartInfo Compare(string executable, string left, string right, bool folders)
    {
        var tool = Describe(executable);
        if (!tool.CanCompare) throw new InvalidOperationException("该程序不支持双侧比较。");
        if (folders && tool.FilesOnly) throw new InvalidOperationException("VS Code 仅支持文件比较，请为目录选择其他比较器。");
        var info = StartInfo(tool);
        if (tool.FilesOnly) info.ArgumentList.Add("--diff");
        info.ArgumentList.Add(Existing(left, folders));
        info.ArgumentList.Add(Existing(right, folders));
        return info;
    }

    // Existing filenames are single absolute arguments, even if they start with
    // a dash or contain shell metacharacters. Do not inherit a project as CWD.
    private static ProcessStartInfo StartInfo(ExternalProgram tool) => new(tool.Executable)
    {
        WorkingDirectory = Path.GetDirectoryName(tool.Executable)!,
        UseShellExecute = false, CreateNoWindow = true
    };

    private static string FullPath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) ||
            value.Any(char.IsControl) || value.Contains('"') ||
            value.StartsWith(@"\\?\", StringComparison.Ordinal) || value.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("请提供完整路径，不要包含引号、启动参数或设备路径。");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':'))
            throw new ArgumentException("不支持备用数据流路径。");
        return path;
    }

    private static string Existing(string value, bool folder)
    {
        var path = FullPath(value);
        if (folder ? !Directory.Exists(path) : !File.Exists(path))
            throw new IOException($"找不到指定的{(folder ? "文件夹" : "文件")}，或类型已更改。{path}");
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("外部工具不会跟随重解析点，请直接选择原始路径。");
        return path;
    }
}
