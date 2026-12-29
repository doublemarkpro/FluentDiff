using FluentDiff.Core;
using Microsoft.Win32;
using System.Runtime.Versioning;

namespace FluentDiff.Tests;

public static class ExplorerTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Explorer: " + name);
    }

    static void Reject(Action run, string message)
    {
        try { run(); }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Check(ex.Message.Contains(message), "Unexpected refusal: " + ex.Message);
            return;
        }
        throw new Exception("Explorer accepted " + message);
    }

    public static Task RunAsync()
    {
        if (OperatingSystem.IsWindows()) RunWindows();
        return Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    static void RunWindows()
    {
        string branch = @"Software\FluentDiff.ExplorerTests." + Guid.NewGuid().ToString("N");
        var temp = Directory.CreateTempSubdirectory("FluentDiff.Explorer-");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(branch);
            var clock = new Clock();
            string Make(string relative, string text = "example")
            {
                string path = Path.Join(temp.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                return path;
            }

            var file = Make(@"原稿 数据\A & B 100%.c");
            var other = Make(@"第二 版\B! (2).c");
            var exe = Make(@"版本 一\FluentDiff.exe");
            var a = new ExplorerIntegration(exe, root, clock);
            var b = new ExplorerIntegration(Make(@"副本\FluentDiff.exe"), root, clock);
            const string first = @"Software\Classes\*\shell\FluentDiff.SelectLeft";
            Check(a.Inspect().State == ExplorerMenuState.Disabled && root.SubKeyCount == 0, "read-only initial state");
            Reject(() => a.SelectLeft(file), "启用");
            Reject(() => new ExplorerIntegration("FluentDiff.exe", root), "完整路径");
            Reject(() => new ExplorerIntegration(Make(@"%1\FluentDiff.exe"), root), "百分号");

            a.Enable();
            a.Enable();
            Check(a.Inspect().State == ExplorerMenuState.Enabled, "idempotent registration");
            foreach (var kind in new[] { "*", "Directory" })
            foreach (var (verb, arg) in new[] { ("SelectLeft", "--explorer-left"), ("Compare", "--explorer-compare") })
            {
                using var key = root.OpenSubKey($@"Software\Classes\{kind}\shell\FluentDiff.{verb}")!;
                using var command = key.OpenSubKey("command")!;
                Check(key.GetValue("MultiSelectModel") as string == "Single" &&
                    key.GetValue("FluentDiffOwner") as string == exe && command.GetValueKind("") == RegistryValueKind.String &&
                    command.GetValue("") as string == $"\"{exe}\" {arg} \"%1\"", "quoted command " + kind + verb);
            }
            Reject(() => a.CompareWith(file), "请先");
            Reject(() => a.SelectLeft("relative.txt"), "请选择");
            Reject(() => a.SelectLeft(file + "\" --other"), "请选择");
            a.SelectLeft(file);
            var secondWindow = new ExplorerIntegration(exe, root, clock);
            Check(secondWindow.CompareWith(other) == (file, other), "shared file selection");
            Reject(() => a.CompareWith(file), "同一");
            Reject(() => a.CompareWith(temp.FullName), "文件");
            clock.Now = clock.Now.AddHours(24);
            Reject(() => a.CompareWith(other), "过期");
            a.ClearSelection();
            Check(a.Inspect().Left == null, "clearing expired selection");
            a.SelectLeft(file);
            File.Delete(file);
            Reject(() => a.CompareWith(other), "失效");
            Directory.CreateDirectory(file);
            Reject(() => a.CompareWith(other), "类型");
            var folder = Path.GetDirectoryName(other)!;
            a.SelectLeft(file + "\\");
            Check(a.CompareWith(folder + "\\") == (file, folder), "paired folders");
            Reject(() => a.CompareWith(other), "文件夹");

            Check(b.Inspect().State == ExplorerMenuState.OtherCopy && b.Inspect().Left == null, "other owner");
            Reject(() => b.Enable(), "另一个");
            Reject(() => b.Disable(), "归属");
            Reject(() => b.Enable(b.Executable), "另一个");
            b.Enable(exe);
            Check(b.Inspect().State == ExplorerMenuState.Enabled && b.Inspect().Left == null, "explicit takeover");
            b.SelectLeft(other);
            Reject(() => a.ClearSelection(), "启用");
            Reject(() => a.Disable(), "归属");
            Check(b.Inspect().Left?.Path == other, "stale copy cannot mutate selection");

            using (var key = root.OpenSubKey(first, true)!) key.SetValue("LeftSelection", "invalid");
            Reject(() => b.CompareWith(other), "失效");
            b.ClearSelection();
            root.DeleteSubKeyTree(first + @"\command");
            Check(b.Inspect().State == ExplorerMenuState.Incomplete, "incomplete menu");
            b.Enable();
            using (var key = root.OpenSubKey(first + @"\command", true)!) key.SetValue("", "foreign");
            Check(b.Inspect().State == ExplorerMenuState.Occupied, "modified command");
            Reject(() => b.Disable(), "归属");
            Reject(() => b.Enable(), "修改");
            using (var key = root.OpenSubKey(first + @"\command", true)!)
            {
                Check(key.GetValue("") as string == "foreign", "conflicting command preserved");
                key.SetValue("", $"\"{b.Executable}\" --explorer-left \"%1\"");
            }
            using (var key = root.CreateSubKey(@"Software\Classes\*\shell\OtherApp")) key.SetValue("", "untouched");
            b.Disable();
            b.Disable();
            Check(b.Inspect().State == ExplorerMenuState.Disabled, "removed verbs");
            using var neighbor = root.OpenSubKey(@"Software\Classes\*\shell\OtherApp");
            Check(neighbor?.GetValue("") as string == "untouched", "neighbor preserved");
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(branch, throwOnMissingSubKey: false); }
            finally { temp.Delete(true); }
        }
    }
}
