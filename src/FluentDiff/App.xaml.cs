using Microsoft.UI.Xaml;
using FluentDiff.Updates;
namespace FluentDiff;
public partial class App : Application
{
    private MainWindow? _window;
    private InstanceGate? _instance;
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log(e.Exception);
    }
    internal static void Log(Exception ex)
    {
        try
        {
            var dir = Directory.CreateDirectory(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentDiff"));
            File.AppendAllText(Path.Join(dir.FullName, "app.log"), $"{DateTime.Now:u} {ex}\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var command=Environment.GetCommandLineArgs();
        if(Engineering.Automation.Handles(command[1..]))
        {
            try
            {
                Console.OutputEncoding=new System.Text.UTF8Encoding(false);
                using var active=InstanceGate.TryRegister(UpdateProcess.Root);
                if(active==null)
                {
                    Console.Error.WriteLine(InstanceGate.Busy);
                    Environment.ExitCode=2;
                    return;
                }
                Environment.ExitCode=await Task.Run(()=>Engineering.Automation.RunAsync(command[1..],Console.Out,Console.Error));
            }
            catch(Exception ex){Log(ex);Environment.ExitCode=2;}
            finally{Exit();}
            return;
        }
        if(command.ElementAtOrDefault(1)=="--mergetool")Environment.ExitCode=1;
        if(UpdateProcess.IsInstaller(command))
        {
            try { await Task.Run(()=>UpdateProcess.Install(command)); }
            catch(Exception ex){Log(ex);Environment.ExitCode=1;}
            finally{ Exit(); }
            return;
        }
        try
        {
            _instance=UpdateProcess.RegisterInstance(command);
            if(_instance==null){Environment.ExitCode=1;Exit();return;}
            _window = new MainWindow();
            _window.OnUpdateLaunch(command);
            _window.Activate();
        }
        catch (Exception ex) { Log(ex); throw; }
    }
}
