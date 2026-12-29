using FluentDiff.Controls;
using FluentDiff.Updates;
using Microsoft.UI.Xaml;

namespace FluentDiff;

public sealed partial class MainWindow
{
    internal void OnUpdateLaunch(string[] command)
    {
        if (command.Length != 4) return;
        async void Loaded(object sender, RoutedEventArgs args)
        {
            Root.Loaded -= Loaded;
            try
            {
                if (UpdateProcess.Complete(command) is not { } message || _dialog) return;
                _dialog = true;
                try
                {
                    var result = new UpdateDialog(Root.XamlRoot, UpdateLabel(), ReleaseClient.Current);
                    result.ShowRestart(UpdateProcess.IsNewVersion(command), message);
                    await result.RunAsync(_ => Task.CompletedTask);
                }
                finally { _dialog = false; }
            }
            catch (Exception ex) { App.Log(ex); }
        }
        Root.Loaded += Loaded;
    }

    private static string UpdateLabel()
    {
        bool installed = UpdateProcess.IsInstalled();
        return ReleaseClient.Edition(UpdateProcess.Root) == ReleaseClient.Lite
            ? (installed ? "轻量安装版" : "轻量版")
            : (installed ? "离线安装版" : "便携版");
    }

    private string? RestartBlocked()
    {
        if (!CanRestartForUpdate())
            return "请保存编辑、处理未执行的同步选择，并等待同步或 Git 合并结束后再检查更新。";
        return UpdateProcess.HasOtherInstances(UpdateProcess.Root, Environment.ProcessId)
            ? UpdateProcess.OtherInstances : null;
    }

    internal async Task CheckForUpdatesAsync()
    {
        string install = UpdateProcess.Root;
        string edition = ReleaseClient.Edition(install);
        string label = UpdateLabel();
        Version current = ReleaseClient.Current;
        using var http = ReleaseClient.CreateClient();
        var client = new ReleaseClient(http);
        while (true)
        {
            var check = new UpdateDialog(Root.XamlRoot, label, current);
            SignedRelease? release = null;
            var choice = await check.RunAsync(async token =>
            {
                release = await client.CheckAsync(edition, token);
                token.ThrowIfCancellationRequested();
                check.ShowRelease(release, release.Version > current ? RestartBlocked() : null);
            });
            if (choice == UpdateChoice.Retry) continue;
            if (choice != UpdateChoice.Install || release == null) return;

            var transfer = new UpdateDialog(Root.XamlRoot, label, current);
            var delta = release.Increment(current);
            transfer.ShowProgress(release, new(UpdatePhase.Download, delta != null, 0,
                (delta ?? release.Package.Full).Size));
            string? work = null;
            try
            {
                choice = await transfer.RunAsync(async token =>
                {
                    if (RestartBlocked() is { } blocked) throw new InvalidOperationException(blocked);
                    work = UpdateProcess.CreateWorkspace();
                    var progress = new Progress<DownloadProgress>(p => transfer.ShowProgress(release, p));
                    bool incremental = await client.PrepareAsync(release, current, install, work, progress, token);
                    token.ThrowIfCancellationRequested();
                    if (RestartBlocked() is { } busy) throw new InvalidOperationException(busy);
                    transfer.Starting();
                    await UpdateProcess.StartInstallerAsync(work, incremental);
                    work = null; // The verified helper owns the workspace from here.
                    transfer.Complete();
                });
            }
            finally { if (work != null) UpdateProcess.Cleanup(work); }
            if (choice == UpdateChoice.Retry) continue;
            if (choice == UpdateChoice.Restarting)
            {
                _allowClose = true;
                Close();
            }
            return;
        }
    }
}
