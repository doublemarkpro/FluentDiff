using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace FluentDiff.Updates;

// The verified, staged copy runs the installer so it never needs to overwrite
// its own mapped executable or use a script, scheduled task or privileged service.
internal static class UpdateProcess
{
    private const string Prefix = ".fluentdiff-update-";
    private const string ApplyFlag = "--apply-update";
    private const string HealthFlag = "--update-started";
    private const string RollbackFlag = "--update-restored";
    private static string EventName(string id, string purpose) => @$"Local\FluentDiff.{id}.{purpose}";
    internal static string Root => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FluentDiff_is1";

    // A handle (not thread-affine mutex ownership) stays live for the lifetime
    // of each instance. Each installation has its own pair of named objects.
    // The helper opens the update gate before the old app closes, checks that
    // no instances remain, and keeps it closed until the next app is ready.
    private static string Gate(string install, string role)
    {
        string name = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install)).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        return @$"Global\FluentDiff.{id}.{role}";
    }

    internal static Mutex? RegisterInstance(string[] command) => RegisterInstance(command, Root);

    internal static Mutex? RegisterInstance(string[] command, string install)
    {
        var handle = new Mutex(false, Gate(install, "Instances"));
        try
        {
            if (!Mutex.TryOpenExisting(Gate(install, "Updating"), out var updating)) return handle;
            using (updating)
            using (var restart = RestartSignal(command, install))
                if (restart != null) return handle;
            handle.Dispose();
            return null;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static Mutex? BeginInstall(string install)
    {
        var gate = new Mutex(false, Gate(install, "Updating"), out bool created);
        if (created) return gate;
        gate.Dispose();
        return null;
    }

    internal static void RequireIdle(string install)
    {
        if (!Mutex.TryOpenExisting(Gate(install, "Instances"), out var active)) return;
        active.Dispose();
        throw new InvalidOperationException(OtherInstances);
    }

    internal const string OtherInstances = "请先关闭此目录下的其他 FluentDiff 窗口，再重新检查更新。";
    internal static bool HasOtherInstances(string install, int owner)
    {
        string exe = Path.Combine(install, "FluentDiff.exe");
        bool found = false;
        foreach (var process in Process.GetProcessesByName("FluentDiff"))
        {
            using (process)
            {
                try
                {
                    if (process.Id != owner && string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                        found = true;
                }
                // The final gate and exclusive file probes remain authoritative.
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return found;
    }

    private static EventWaitHandle? RestartSignal(string[] args, string install)
    {
        if (args.Length != 4 || args[1] is not (HealthFlag or RollbackFlag) || args[2] != Path.GetFileName(args[2]) ||
            !IsWorkspace(args[2]) || !int.TryParse(args[3], out int pid) || pid <= 0) return null;
        try
        {
            using var worker = Process.GetProcessById(pid);
            var exe = worker.MainModule?.FileName;
            string work = Path.Combine(install, args[2]);
            if (!string.Equals(exe, Path.Combine(work, "delta", "FluentDiff.exe"), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(exe, Path.Combine(work, "full", "FluentDiff.exe"), StringComparison.OrdinalIgnoreCase))
                return null;
            return EventWaitHandle.TryOpenExisting(EventName(args[2], args[1]), out var signal) ? signal : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    // The installed edition shares the self-contained payload. A portable
    // copy must never change the registration of a separate Setup install.
    internal static bool IsInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") is string path &&
                string.Equals(Path.TrimEndingDirectorySeparator(path), Root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static void RefreshInstalledVersion()
    {
        if (!IsInstalled()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
            key?.SetValue("DisplayVersion", ReleaseClient.Current.ToString(), RegistryValueKind.String);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Debug.WriteLine(e);
        }
    }

    internal static string CreateWorkspace()
    {
        string work = Path.Combine(Root, Prefix + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(work) || File.Exists(work)) throw new IOException("更新目录已存在。");
        Directory.CreateDirectory(work);
        return work;
    }

    private static bool IsWorkspace(string work) =>
        Path.GetFileName(work).StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(Path.GetFileName(work)[Prefix.Length..], "N", out _);

    internal static void Cleanup(string work)
    {
        if (!IsWorkspace(work) || !string.Equals(Path.GetDirectoryName(work), Root, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (Directory.Exists(work) && !File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint) &&
                !File.Exists(Path.Combine(work, "keep-backup"))) Directory.Delete(work, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Process Launch(string location, params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(location, "FluentDiff.exe"))
            { UseShellExecute = false, WorkingDirectory = location };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动更新程序。");
    }

    private static bool AwaitSignal(EventWaitHandle ready, Process child, bool terminateOnTimeout = true)
    {
        for (int i = 0; i < 300; i++)
        {
            if (ready.WaitOne(100)) return !child.HasExited;
            if (child.HasExited) return false;
        }
        if (terminateOnTimeout && !child.HasExited)
        {
            child.Kill();
            child.WaitForExit(10000);
        }
        return false;
    }

    internal static Task StartInstallerAsync(string work, bool delta) => Task.Run(() =>
    {
        if (HasOtherInstances(Root, Environment.ProcessId)) throw new InvalidOperationException(OtherInstances);
        string id = Path.GetFileName(work);
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, "ready"));
        using var helper = Launch(Path.Combine(work, delta ? "delta" : "full"), ApplyFlag, Environment.ProcessId.ToString());
        if (!AwaitSignal(ready, helper)) throw new InvalidOperationException("更新程序未能启动，当前安装未更改。");
    });

    internal static bool IsNewVersion(string[] args) => args.Length == 4 && args[1] == HealthFlag;
    internal static bool IsInstaller(string[] args) => args.Length > 1 && args[1] == ApplyFlag;

    internal static void Install(string[] args)
    {
        if (args.Length != 3 || !int.TryParse(args[2], out int pid)) return;
        string stage = Root;
        if (Path.GetFileName(stage) is not ("delta" or "full")) return;
        string work = Path.GetDirectoryName(stage)!;
        if (!IsWorkspace(work)) return;
        string id = Path.GetFileName(work);
        string install = Path.GetDirectoryName(work)!;
        using var owner = Process.GetProcessById(pid);
        if (!string.Equals(owner.MainModule?.FileName, Path.Combine(install, "FluentDiff.exe"),
                StringComparison.OrdinalIgnoreCase) || File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint)) return;

        string manifest = Path.Combine(work, "updates.json");
        string signature = Path.Combine(work, "updates.sig");
        if (new FileInfo(manifest).Length > ReleaseClient.MaxManifest || new FileInfo(signature).Length != 64) return;
        var release = ReleaseClient.Verify(File.ReadAllBytes(manifest), File.ReadAllBytes(signature), ReleaseClient.Edition(install));
        if (release.Version != ReleaseClient.Current || ReleaseClient.Edition(stage) != release.Package.Id) return;
        var previous = FileVersionInfo.GetVersionInfo(Path.Combine(install, "FluentDiff.exe"));
        var previousVersion = new Version(previous.FileMajorPart, previous.FileMinorPart, previous.FileBuildPart);
        if (previousVersion >= release.Version ||
            Path.GetFileName(stage) == "delta" && release.Increment(previousVersion) == null) return;
        using var updating = BeginInstall(install);
        if (updating == null || HasOtherInstances(install, pid)) return;

        using var ready = EventWaitHandle.OpenExisting(EventName(id, "ready"));
        // Keep Setup and Uninstall out while replacing the main process.
        using var running = new Mutex(false, @"Local\FluentDiff.06B7D21A.Running");
        ready.Set();
        if (!owner.WaitForExit(120000)) return;
        try
        {
            RequireIdle(install);
            if (HasOtherInstances(install, pid)) throw new InvalidOperationException(OtherInstances);
            PackageInstaller.Apply(release.Package, install, stage, Path.Combine(work, "backup"), () =>
            {
                using var healthy = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, HealthFlag));
                using var next = Launch(install, HealthFlag, id, Environment.ProcessId.ToString());
                return AwaitSignal(healthy, next);
            });
        }
        catch (Exception e)
        {
            // Never discard the backups if a locked file prevented full recovery.
            if (e is AggregateException) File.WriteAllText(Path.Combine(work, "keep-backup"), e.Message);
            using var restored = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(id, RollbackFlag));
            using var fallback = Launch(install, RollbackFlag, id, Environment.ProcessId.ToString());
            AwaitSignal(restored, fallback, terminateOnTimeout: false);
        }
    }

    // Only a child that reached WinUI's Loaded event may confirm the upgrade.
    internal static string? Complete(string[] args)
    {
        using var signal = RestartSignal(args, Root);
        if (signal == null) return null;
        int pid = int.Parse(args[3]);
        string work = Path.Combine(Root, args[2]);
        signal.Set();
        if (args[1] == HealthFlag) RefreshInstalledVersion();
        bool incomplete = File.Exists(Path.Combine(work, "keep-backup"));
        if (!incomplete) _ = Task.Run(() =>
        {
            try
            {
                using var worker = Process.GetProcessById(pid);
                if (!worker.WaitForExit(60000)) return;
            }
            catch (ArgumentException) { }
            Cleanup(work);
        });
        return args[1] == HealthFlag ? $"已更新至 v{ReleaseClient.Current}" :
            incomplete ? $"更新未完成，备份保留在 {work}" : "更新未完成，已恢复原版本";
    }
}
