namespace FluentDiff;

public sealed partial class MainWindow
{
    static ExplorerIntegration ExplorerMenu() =>
        new(Path.Combine(AppContext.BaseDirectory, "FluentDiff.exe"));

    internal bool HandleExplorerArgs(string[] args, CompareView view)
    {
        if (args.Length == 0 || args[0] is not (ExplorerIntegration.SelectArg or ExplorerIntegration.CompareArg))
            return false;
        _ = OpenFromExplorerAsync(args, view);
        return true;
    }

    async Task OpenFromExplorerAsync(string[] args, CompareView view)
    {
        // On a slow share keep the newly opened window from accepting other work.
        _dialog = true;
        Root.IsHitTestVisible = false;
        bool selected = false;
        try
        {
            if (args.Length != 2) throw new ArgumentException("请在资源管理器中一次选择一个文件或文件夹。");
            var menu = ExplorerMenu();
            if (args[0] == ExplorerIntegration.SelectArg)
            {
                await Task.Run(() => menu.SelectLeft(args[1]));
                selected = true;
            }
            else
            {
                var pair = await Task.Run(() => menu.CompareWith(args[1]));
                view.LoadPaths(pair.Left, pair.Right);
            }
        }
        catch (Exception ex)
        {
            Root.IsHitTestVisible = true;
            try
            {
                await new ContentDialog {
                    XamlRoot = Root.XamlRoot, RequestedTheme = A.Theme, Title = "无法使用右键菜单",
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                        Text = ex.Message + "\n\n在「资源管理器右键菜单」中可以查看菜单状态和左侧选择。" },
                    CloseButtonText = "知道了"
                }.ShowAsync();
            }
            catch (Exception failure) { App.Log(failure); }
        }
        finally { Root.IsHitTestVisible = true; _dialog = false; }
        if (selected) Close();
    }

    internal async Task ShowExplorerAsync()
    {
        if (_dialog || _current?._toolsDialog == true) return;
        _dialog = true;
        try
        {
            const string title = "资源管理器右键菜单";
            var panel = new StackPanel { Spacing = 12, Width = Math.Min(405, Root.XamlRoot.Size.Width * .65) };
            TextBlock Label(string text, double size = 14)
            {
                var label = new TextBlock { Text = text, FontSize = size, Foreground = A.Text,
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                panel.Children.Add(label);
                return label;
            }

            var status = Label("正在检查菜单…", 16);
            var owner = Label("", 13);
            owner.Foreground = A.Detail;
            Label("仅为当前 Windows 用户添加文件和文件夹菜单。Windows 11 请先右键单击，再点「显示更多选项」。");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            panel.Children.Add(actions);
            var enable = new Button { Content = "启用右键菜单" };
            var disable = new Button { Content = "禁用右键菜单" };
            actions.Children.Add(enable);
            actions.Children.Add(disable);
            panel.Children.Add(new Border { Background = A.Border, Height = 1 });
            Label("左侧选择", 16);
            var selection = Label("", 13);
            var clear = new Button { Content = "清除选择" };
            panel.Children.Add(clear);
            Label("先右键选择「FluentDiff · 选为左侧」，再右键单击另一项，选择「FluentDiff · 与已选项比较」。左侧选择在 24 小时内有效，可重复比较。", 13).Foreground = A.Detail;
            var error = Label("", 13);
            error.Foreground = A.Error;
            var dialog = new ContentDialog { Title = title, Content = panel, XamlRoot = Root.XamlRoot,
                RequestedTheme = A.Theme, CloseButtonText = "关闭" };
            bool busy = false;
            string? replace = null;
            dialog.Closing += (_, e) => e.Cancel = busy;

            async Task RefreshMenuAsync(Action<ExplorerIntegration>? apply = null)
            {
                if (busy) return;
                busy = true;
                enable.IsEnabled = disable.IsEnabled = clear.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    var menu = ExplorerMenu();
                    var info = await Task.Run(() =>
                    {
                        apply?.Invoke(menu);
                        return menu.Inspect();
                    });
                    var state = info.State;
                    replace = state == ExplorerMenuState.OtherCopy ? info.Owner : null;
                    status.Text = state switch {
                        ExplorerMenuState.Enabled => "已启用",
                        ExplorerMenuState.Disabled => "未启用",
                        ExplorerMenuState.OtherCopy => "已由另一个 FluentDiff 副本启用",
                        ExplorerMenuState.Incomplete => "右键菜单不完整",
                        _ => "同名菜单项已被修改，无法安全替换"
                    };
                    owner.Text = replace == null ? menu.Executable :
                        $"当前使用　{replace}\n改用此副本会清除原选择。\n{menu.Executable}";
                    enable.Content = replace != null ? "改用此副本" :
                        state == ExplorerMenuState.Incomplete ? "修复右键菜单" : "启用右键菜单";
                    enable.Visibility = Ui.Visible(state is ExplorerMenuState.Disabled or ExplorerMenuState.OtherCopy or ExplorerMenuState.Incomplete);
                    disable.Visibility = Ui.Visible(state is ExplorerMenuState.Enabled or ExplorerMenuState.Incomplete);
                    selection.Text = info.Left is { } left
                        ? $"{(left.Directory ? "文件夹" : "文件")}　{left.Path}\n{info.SelectionError ?? $"有效期至 {left.When.AddHours(24).ToLocalTime():M 月 d 日 HH:mm}"}"
                        : info.SelectionError ?? "尚未选择";
                    clear.Visibility = Ui.Visible(info.Left != null || info.SelectionError != null);
                    enable.IsEnabled = disable.IsEnabled = clear.IsEnabled = true;
                }
                catch (Exception ex)
                {
                    status.Text = "无法设置右键菜单";
                    error.Text = ex.Message + "\n请检查权限后重新打开设置。";
                    error.Visibility = Visibility.Visible;
                }
                finally { busy = false; }
            }

            enable.Click += async (_, _) => await RefreshMenuAsync(m => m.Enable(replace));
            disable.Click += async (_, _) => await RefreshMenuAsync(m => m.Disable());
            clear.Click += async (_, _) => await RefreshMenuAsync(m => m.ClearSelection());
            await RefreshMenuAsync();
            await dialog.ShowAsync();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _dialog = false; }
    }
}
