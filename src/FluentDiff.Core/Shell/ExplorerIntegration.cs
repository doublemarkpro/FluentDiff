using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace FluentDiff.Core;

public enum ExplorerMenuState { Disabled, Enabled, Incomplete, OtherCopy, Occupied }
public sealed record ExplorerSelection(string Path, bool Directory, DateTimeOffset When);
public sealed record ExplorerStatus(ExplorerMenuState State, string? Owner,
    ExplorerSelection? Left = null, string? SelectionError = null);

// Static per-user verbs work without loading a shell extension into Explorer.
// Keep the choice on our first verb so removing this registration also erases it.
[SupportedOSPlatform("windows")]
public sealed class ExplorerIntegration
{
    public const string SelectArg = "--explorer-left", CompareArg = "--explorer-compare";
    const string OwnerValue = "FluentDiffOwner", LeftValue = "LeftSelection";
    const string SelectLabel = "FluentDiff · 选为左侧", CompareLabel = "FluentDiff · 与已选项比较";
    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    sealed record Verb(string Key, string Label, string Argument)
    {
        public string Command(string executable) => $"\"{executable}\" {Argument} \"%1\"";
    }

    static readonly Verb[] Verbs = new[] { "*", "Directory" }.SelectMany(kind => new[] {
        new Verb($@"Software\Classes\{kind}\shell\FluentDiff.SelectLeft", SelectLabel, SelectArg),
        new Verb($@"Software\Classes\{kind}\shell\FluentDiff.Compare", CompareLabel, CompareArg)
    }).ToArray();

    readonly RegistryKey _root;
    readonly TimeProvider _clock;
    readonly bool _notify;
    public string Executable { get; }

    public ExplorerIntegration(string executable, RegistryKey? isolatedRoot = null, TimeProvider? clock = null)
    {
        if (!Path.IsPathFullyQualified(executable) || !Same.Equals(Path.GetFileName(executable), "FluentDiff.exe") ||
            executable.IndexOfAny(['%', '"', '\0']) >= 0)
            throw new ArgumentException("右键菜单需要 FluentDiff.exe 的完整路径，安装路径不能含百分号或引号。");
        Executable = Path.GetFullPath(executable);
        _root = isolatedRoot ?? Registry.CurrentUser;
        _notify = isolatedRoot is null;
        _clock = clock ?? TimeProvider.System;
    }

    [DllImport("shell32.dll")]
    static extern void SHChangeNotify(int change, uint flags, nint item1, nint item2);

    T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, _notify ? @"Local\FluentDiff.06B7D21A.Explorer" : null);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("另一个窗口正在更新右键菜单，请重试。");
        }
        catch (AbandonedMutexException) { }
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }

    static string? Read(RegistryKey key, string name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

    ExplorerStatus InspectMenu()
    {
        string? owner = null;
        int complete = 0;
        foreach (var verb in Verbs)
        {
            using var key = _root.OpenSubKey(verb.Key);
            if (key == null) continue;
            var path = Read(key, OwnerValue);
            using var command = key.OpenSubKey("command");
            // Never replace an unrelated verb or a command changed by another program.
            if (path == null || !Path.IsPathFullyQualified(path) || !Same.Equals(Path.GetFileName(path), "FluentDiff.exe") ||
                owner != null && !Same.Equals(owner, path) ||
                command != null && !Same.Equals(Read(command, ""), verb.Command(path)))
                return new(ExplorerMenuState.Occupied, null);
            owner = path;
            if (command != null && Read(key, "") == verb.Label && Read(key, "MultiSelectModel") == "Single" &&
                Same.Equals(Read(key, "Icon"), $"\"{path}\",0")) complete++;
        }
        if (owner == null) return new(ExplorerMenuState.Disabled, null);
        if (!Same.Equals(owner, Executable)) return new(ExplorerMenuState.OtherCopy, owner);
        return new(complete == Verbs.Length ? ExplorerMenuState.Enabled : ExplorerMenuState.Incomplete, owner);
    }

    public void Enable(string? replaceOwner = null)
    {
        if (!File.Exists(Executable)) throw new FileNotFoundException("当前副本的 FluentDiff.exe 不存在。");
        Locked(() =>
        {
            var status = InspectMenu();
            if (status.State == ExplorerMenuState.Occupied)
                throw new IOException("同名菜单项已被其他程序修改，未覆盖。");
            if (status.State == ExplorerMenuState.OtherCopy && !Same.Equals(status.Owner, replaceOwner))
                throw new IOException("右键菜单已由另一个副本管理，请重新打开设置并确认要改用此副本。");
            if (status.State == ExplorerMenuState.Enabled) return false;
            foreach (var verb in Verbs)
            {
                using var key = _root.CreateSubKey(verb.Key);
                if (verb == Verbs[0] && status.State == ExplorerMenuState.OtherCopy)
                    key.DeleteValue(LeftValue, false);
                key.SetValue(OwnerValue, Executable);
                key.SetValue("", verb.Label);
                key.SetValue("Icon", $"\"{Executable}\",0");
                key.SetValue("MultiSelectModel", "Single");
                using var command = key.CreateSubKey("command");
                command.SetValue("", verb.Command(Executable), RegistryValueKind.String);
            }
            if (_notify) SHChangeNotify(0x08000000, 0x2000, 0, 0); // ASSOCCHANGED, FLUSHNOWAIT
            return true;
        });
    }

    public void Disable() => Locked(() =>
    {
        var status = InspectMenu();
        if (status.State == ExplorerMenuState.Disabled) return false;
        if (status.State is not (ExplorerMenuState.Enabled or ExplorerMenuState.Incomplete))
            throw new IOException("右键菜单归属已变化，未移除其他副本的注册。");
        foreach (var verb in Verbs)
        {
            using var key = _root.OpenSubKey(verb.Key, writable: true);
            if (key == null || !Same.Equals(Read(key, OwnerValue), Executable)) continue;
            using (var command = key.OpenSubKey("command", writable: true))
            {
                if (command != null)
                {
                    if (!Same.Equals(Read(command, ""), verb.Command(Executable))) continue;
                    command.DeleteValue("", false);
                    if (command.ValueCount == 0 && command.SubKeyCount == 0) key.DeleteSubKey("command", false);
                }
            }
            foreach (string name in new[] { "", OwnerValue, "Icon", "MultiSelectModel" }) key.DeleteValue(name, false);
            if (verb == Verbs[0]) key.DeleteValue(LeftValue, false);
            if (key.ValueCount == 0 && key.SubKeyCount == 0) _root.DeleteSubKey(verb.Key, false);
        }
        if (_notify) SHChangeNotify(0x08000000, 0x2000, 0, 0);
        return true;
    });

    static (string Path, bool Directory) Item(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || !Path.IsPathFullyQualified(input) || input.Contains('"') ||
            input.StartsWith(@"\\.\") || input.StartsWith(@"\\?\") || input.AsSpan(2).Contains(':'))
            throw new ArgumentException("请选择资源管理器中的文件或文件夹。");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        try { return (path, File.GetAttributes(path).HasFlag(FileAttributes.Directory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("路径已失效或无法访问，请重新选择。\n" + path, ex);
        }
    }

    void SetSelection(ExplorerSelection? selection) => Locked(() =>
    {
        if (InspectMenu().State != ExplorerMenuState.Enabled)
            throw new IOException("请先在当前副本启用资源管理器右键菜单。");
        using var key = _root.OpenSubKey(Verbs[0].Key, writable: true);
        if (key == null || !Same.Equals(Read(key, OwnerValue), Executable))
            throw new IOException("右键菜单归属已变化，请重新启用。");
        if (selection == null) key.DeleteValue(LeftValue, false);
        else key.SetValue(LeftValue, JsonSerializer.Serialize(selection));
        return true;
    });

    public void SelectLeft(string input)
    {
        var item = Item(input);
        SetSelection(new(item.Path, item.Directory, _clock.GetUtcNow()));
    }

    public void ClearSelection() => SetSelection(null);

    public ExplorerStatus Inspect()
    {
        var (status, raw) = Locked(() =>
        {
            var menu = InspectMenu();
            using var key = menu.State == ExplorerMenuState.Enabled ? _root.OpenSubKey(Verbs[0].Key) : null;
            return (menu, key?.GetValue(LeftValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        });
        if (raw == null) return status;
        try
        {
            if (raw is not string json || json.Length > 256 * 1024 ||
                JsonSerializer.Deserialize<ExplorerSelection>(json) is not { Path.Length: > 0 } left)
                throw new JsonException();
            status = status with { Left = left };
            var now = _clock.GetUtcNow();
            if (left.When > now || now - left.When >= TimeSpan.FromHours(24))
                return status with { SelectionError = "左侧选择已过期，请重新选择。" };
            var current = Item(left.Path);
            if (left.Directory != current.Directory || !Same.Equals(left.Path, current.Path))
                return status with { SelectionError = "左侧路径或类型已变化，请重新选择。" };
            return status;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException)
        {
            return status with { SelectionError = "左侧记录已失效，请重新选择。" };
        }
    }

    public (string Left, string Right) CompareWith(string input)
    {
        var status = Inspect();
        if (status.State != ExplorerMenuState.Enabled)
            throw new IOException("当前副本的右键菜单未启用，请重新检查设置。");
        if (status.SelectionError != null) throw new IOException(status.SelectionError);
        if (status.Left is not { } left) throw new IOException("请先右键单击第一项，选择「" + SelectLabel + "」。");
        var right = Item(input);
        if (left.Directory != right.Directory) throw new IOException(left.Directory
            ? "左侧是文件夹，请再选一个文件夹。" : "左侧是文件，请再选一个文件。");
        if (Same.Equals(left.Path, right.Path)) throw new IOException("左右两侧指向同一路径，请选择另一项。");
        return (left.Path, right.Path);
    }
}
