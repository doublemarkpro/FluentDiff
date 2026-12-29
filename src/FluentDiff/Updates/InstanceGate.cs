using System.Security.Cryptography;
using System.Text;

namespace FluentDiff.Updates;

// Compiled into both executables. The Windows installer watches Running. The
// updater uses a per-installation gate, so a separate portable copy can keep
// running. These are lifetime handles, not thread-affine mutex ownership.
internal sealed class InstanceGate : IDisposable
{
    internal const string SetupName = @"Local\FluentDiff.06B7D21A.Running";
    internal const string Busy = "FluentDiff 正在更新，请稍后重试。";
    readonly Mutex _instances;
    readonly Mutex _running;

    InstanceGate(Mutex instances)
    {
        _instances = instances;
        _running = new Mutex(false, SetupName);
    }

    internal static string Name(string install, string role)
    {
        string name = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install)).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        return @$"Global\FluentDiff.{id}.{role}";
    }

    // Register first, then test the installer gate. The updater opens its
    // gate first and checks for remaining instances before changing any file.
    // Only the GUI can authenticate a restart initiated by the installer.
    internal static InstanceGate? TryRegister(string install, Func<EventWaitHandle?>? restartSignal = null)
    {
        var instances = new Mutex(false, Name(install, "Instances"));
        try
        {
            if (Mutex.TryOpenExisting(Name(install, "Updating"), out var updating))
            {
                using var updateHandle = updating;
                using var restart = restartSignal?.Invoke();
                if (restart == null)
                {
                    instances.Dispose();
                    return null;
                }
            }
            return new InstanceGate(instances);
        }
        catch { instances.Dispose(); throw; }
    }

    public void Dispose()
    {
        _instances.Dispose();
        _running.Dispose();
    }
}
