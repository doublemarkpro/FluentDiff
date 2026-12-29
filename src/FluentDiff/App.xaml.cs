using Microsoft.UI.Xaml;
using FluentDiff.Updates;
namespace FluentDiff;
public partial class App : Application
{
    private MainWindow? _window;
    private Mutex? _instance, _running;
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
            _running=new Mutex(false,@"Local\FluentDiff.06B7D21A.Running");
            _window = new MainWindow();
            _window.OnUpdateLaunch(command);
            _window.Activate();
        }
        catch (Exception ex) { Log(ex); throw; }
    }
}
