using FluentDiff.Engineering;
using FluentDiff.Updates;
using System.Text;

// A console-subsystem launcher gives PowerShell and CI a real waitable process,
// stdout/stderr, Ctrl+C and exit codes, without starting WinUI.
Console.OutputEncoding = new UTF8Encoding(false);
using var stop = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.CancelKeyPress += cancel;
try
{
    using var active = InstanceGate.TryRegister(AppContext.BaseDirectory);
    if (active == null)
    {
        Console.Error.WriteLine(InstanceGate.Busy);
        return 2;
    }
    return await Automation.RunAsync(args, Console.Out, Console.Error, stop.Token);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
{
    Console.Error.WriteLine("FluentDiff · " + ex.Message);
    return 2;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
