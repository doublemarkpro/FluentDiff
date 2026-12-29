using System.Net.Http;
using FluentDiff.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FluentDiff.Controls;

internal enum UpdateChoice { Dismiss, Install, Retry, Restarting }

public sealed partial class UpdateDialog : ContentDialog
{
    private readonly Version _current;
    private UpdateChoice _action, _result;
    private (UpdatePhase Phase, bool Incremental)? _lastPhase;
    private bool _starting, _closed;

    internal UpdateDialog(XamlRoot root, string edition, Version current)
    {
        InitializeComponent();
        XamlRoot = root;
        RequestedTheme = A.Theme;
        if (!A.HighContrast) ApplyPalette();
        else Art.Visibility = Visibility.Collapsed;
        _current = current;
        Edition.Text = edition;
        Notes.NavigateUri = new Uri(ReleaseClient.Releases + "/latest");
        Card.Width = Math.Min(468, Math.Max(300, root.Size.Width - 52));
        if (Card.Width < 425) Art.Visibility = Visibility.Collapsed;
        Checking();
    }

    private void ApplyPalette()
    {
        var palette = (ResourceDictionary)Resources.ThemeDictionaries[A.Dark ? "Default" : "Light"];
        void Brush(string key, Color color) => ((SolidColorBrush)palette[key]).Color = color;
        var accent = A.Accent.Color;
        var paper = A.Paper.Color;
        static Color Blend(Color from, Color to, double ratio)
        {
            byte Mix(byte a, byte b) => (byte)Math.Round(a + ratio * (b - a));
            return Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
        }
        Brush("Surface", paper);
        Brush("Footer", A.Header.Color);
        Brush("TextStrong", A.Text.Color);
        Brush("TextQuiet", A.Detail.Color);
        Brush("Line", A.Border.Color);
        Brush("ActionInk", Blend(accent, A.Text.Color, .09));
        Brush("ActionFill", A.Hover.Color);
        Brush("PrimaryFill", accent);
        Brush("AccentWave", Color.FromArgb(34, accent.R, accent.G, accent.B));
        Brush("AccentButtonBackgroundPointerOver", Blend(accent, A.Text.Color, .13));
        Brush("AccentButtonBackgroundPressed", Blend(accent, A.Text.Color, .22));
        foreach (string key in new[] { "PrimaryText", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed" })
            Brush(key, A.AccentText.Color);
        var sky = ((LinearGradientBrush)palette["Sky"]).GradientStops;
        sky[0].Color = Blend(paper, accent, .11);
        sky[1].Color = Blend(paper, accent, .06);
        sky[2].Color = Blend(paper, accent, .27);
        sky[3].Color = Blend(paper, Color.FromArgb(255, 16, 192, 167), .28);
        var fade = ((LinearGradientBrush)palette["Fade"]).GradientStops;
        fade[0].Color = Color.FromArgb(0, paper.R, paper.G, paper.B);
        fade[1].Color = paper;
    }

    private static string Size(long bytes) => bytes < 1048576
        ? $"{bytes / 1024d:0.#} KiB" : $"{bytes / 1048576d:0.0} MiB";

    private void Status(FrameworkElement icon, string headline, string detail)
    {
        BusyRing.IsActive = icon == BusyRing;
        foreach (var element in new FrameworkElement[] { BusyRing, Success, Download, Warning })
            element.Visibility = element == icon ? Visibility.Visible : Visibility.Collapsed;
        Headline.Text = headline;
        Detail.Text = detail;
        AutomationProperties.SetName(this, $"FluentDiff · {headline}");
    }

    private void Actions(string? dismiss, string? primary = null, UpdateChoice action = UpdateChoice.Dismiss)
    {
        _action = action;
        Action.Content = primary;
        Action.Visibility = primary == null ? Visibility.Collapsed : Visibility.Visible;
        if (dismiss == null && primary != null && Dismiss.FocusState != FocusState.Unfocused)
            Action.Focus(Dismiss.FocusState);
        Dismiss.Content = dismiss;
        Dismiss.Visibility = dismiss == null ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(Dismiss, primary == null ? 2 : 1);
    }

    private void Checking()
    {
        Status(BusyRing, "正在检查更新", $"当前版本 v{_current}   ·   正在连接 GitHub");
        Actions("取消");
    }

    internal void ShowRelease(SignedRelease release, string? blocked = null)
    {
        if (release.Version <= _current)
        {
            Status(Success, "已是最新版本", $"v{_current}   ·   上次检查 {DateTime.Now:HH:mm}");
            Actions(null, "完成");
        }
        else
        {
            Notes.NavigateUri = new Uri($"{ReleaseClient.Releases}/tag/v{release.Version}");
            var delta = release.Increment(_current);
            var full = release.Package.Full;
            Status(Download, "发现新版本", $"v{_current}    →    v{release.Version}");
            Package.Text = delta == null ? $"完整包  {Size(full.Size)}" : $"增量包  {Size(delta.Size)}";
            Badge.Visibility = Visibility.Visible;
            Explanation.Text = (delta == null ? "" : $"若增量包不适用，将下载 {Size(full.Size)} 的完整包。\n")
                + (blocked ?? "更新将关闭所有比较并重启 FluentDiff。个性化、外部工具设置与同步记录将保留。");
            Explanation.Visibility = Visibility.Visible;
            if (blocked == null) Actions("稍后", "下载并重启", UpdateChoice.Install);
            else Actions("关闭", "重新检查", UpdateChoice.Retry);
        }
    }

    internal void ShowRestart(bool updated, string message)
    {
        Status(updated ? Success : Warning, updated ? "更新完成" : "更新未完成", message);
        Actions(null, "完成");
    }

    internal void ShowProgress(SignedRelease release, DownloadProgress update)
    {
        if (_closed || _starting || _action == UpdateChoice.Retry) return;
        bool verify = update.Phase == UpdatePhase.Verify;
        if (_lastPhase != (update.Phase, update.Incremental))
        {
            _lastPhase = (update.Phase, update.Incremental);
            var kind = update.Incremental ? "增量包" : "完整包";
            var fallback = !update.Incremental && release.Increment(_current) != null;
            Status(verify ? BusyRing : Download, verify ? "正在校验文件" : $"正在下载{kind}", verify
                ? $"正在验证 v{release.Version} 的{kind}并准备安装"
                : fallback ? "增量更新未完成，已切换到完整包" : $"FluentDiff  v{release.Version}");
            Transfer.Visibility = verify ? Visibility.Collapsed : Visibility.Visible;
            Actions("取消更新");
        }
        if (verify) return;
        Meter.Value = update.Percent;
        Amount.Text = update.Total < 1048576
            ? $"{update.Received / 1024d:0.#} / {Size(update.Total)}"
            : $"{update.Received / 1048576d:0.0} / {Size(update.Total)}";
        Percent.Text = $"{(int)update.Percent}%";
    }

    internal void Starting()
    {
        _starting = true;
        Status(BusyRing, "正在准备重启", "文件校验通过，正在启动更新程序");
        Transfer.Visibility = Visibility.Collapsed;
        Actions(null);
    }

    internal void Complete()
    {
        _result = UpdateChoice.Restarting;
        Hide();
    }

    internal void ShowFailure(Exception error)
    {
        _starting = false;
        var message = error switch
        {
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "GitHub 上暂未找到更新文件，请稍后重试。",
            HttpRequestException or OperationCanceledException => "暂时无法连接 GitHub，请检查网络后重试。",
            UnauthorizedAccessException => "当前目录不可写，请检查权限或使用安装程序更新。",
            InvalidDataException or InvalidOperationException => error.Message,
            _ => "请检查可用磁盘空间，或从 GitHub 下载完整安装包。"
        };
        Status(Warning, "更新未完成", message);
        Transfer.Visibility = Badge.Visibility = Visibility.Collapsed;
        Explanation.Text = $"当前版本 v{_current} 未更改。";
        Explanation.Visibility = Visibility.Visible;
        Actions("关闭", "重新检查", UpdateChoice.Retry);
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        _result = _action;
        Hide();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Hide();

    // Keep one native modal open from the initial check to its result. On
    // cancellation wait for the worker to stop before releasing HTTP or files.
    internal async Task<UpdateChoice> RunAsync(Func<CancellationToken, Task> operation)
    {
        using var stop = new CancellationTokenSource();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Opened += (_, _) =>
        {
            (Dismiss.Visibility == Visibility.Visible ? Dismiss : Action).Focus(FocusState.Pointer);
            opened.TrySetResult();
        };
        Closing += (_, args) =>
        {
            if (_starting && _result != UpdateChoice.Restarting) { args.Cancel = true; return; }
            _closed = true;
            stop.Cancel();
        };
        var display = ShowAsync().AsTask();
        if (await Task.WhenAny(opened.Task, display) != display && !_closed)
        {
            try { await operation(stop.Token); }
            catch (Exception ex)
            {
                if (!_closed) ShowFailure(ex);
            }
        }
        await display;
        return _result;
    }
}
