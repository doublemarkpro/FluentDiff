using System.Diagnostics;
using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;
using static FluentDiff.Ui;

namespace FluentDiff;

public sealed partial class CompareView
{
    internal bool _toolsDialog;

    void SetupTools()
    {
        var menu = new MenuFlyout();
        ToolsButton.Flyout = menu;
        var configure = new MenuFlyoutItem { Text = "配置外部工具…", Icon = Icon("\uE713") };
        AutomationProperties.SetName(configure, configure.Text);
        configure.Click += async (_, _) => await ConfigureToolsAsync();
        menu.Items.Add(configure);

        // Rebuild when opened so a setting saved from another tab takes effect.
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            try
            {
                if (!_closed && !_paste && (IsFolder || _page == Page.File))
                    PopulateTools(menu);
            }
            catch (Exception ex) { AlertUser(ex.Message); }
            if (menu.Items.Count != 0) menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(configure);
        };
    }

    void PopulateTools(MenuFlyout menu)
    {
        var saved = ToolSettings.Load(ToolSettings.Profile);
        var installed = ExternalTools.Detect();

        ExternalProgram? Resolve(string path, bool editor)
        {
            if (path.Length == 0)
                return installed.FirstOrDefault(tool => editor ? tool.CanEdit : tool.CanCompare);
            try { return ExternalTools.Describe(path); }
            catch (Exception e) { AlertUser(e.Message); return null; }
        }

        var editor = Resolve(saved.Editor, true);
        var comparer = Resolve(saved.Comparer, false);
        var folderPage = IsFolder;
        var expectedLeft = folderPage ? _rootL : _left ?? "此侧不存在";
        var expectedRight = folderPage ? _rootR : _right ?? "此侧不存在";
        bool Ready() => !_closed && !_paste && !Dirty && !EditingText && !IsSaving && _work == null && IsFolder == folderPage &&
            _page is Page.File or Page.Folders && LeftPath.Text == expectedLeft && RightPath.Text == expectedRight;

        void Command(string caption, string glyph, string? detail = null, Func<ProcessStartInfo>? prepare = null)
        {
            var item = new MenuFlyoutItem { Text = caption, Icon = Icon(glyph), IsEnabled = prepare != null };
            if (detail != null) ToolTipService.SetToolTip(item, detail);
            if (prepare != null)
            {
                item.Click += async (_, _) =>
                {
                    if (!Ready()) { AlertUser("请等待比较完成，路径改动后按 Enter 重新比较。"); return; }
                    try
                    {
                        // Revalidate paths at click time. The process receives only the
                        // original paired paths, never unsaved edits in a path box.
                        var start = await Task.Run(prepare);
                        if (!Ready()) return;
                        using var process = Process.Start(start) ?? throw new IOException("未能启动外部工具。");
                    }
                    catch (Exception ex) { AlertUser("无法打开外部工具。 " + ex.Message); }
                };
            }
            menu.Items.Add(item);
        }

        void ComparePair(string? left, string? right, bool folders, string title)
        {
            if (left == null || right == null) return;
            if (comparer == null)
            {
                Command("请先选择比较器", "\uE8AB");
                return;
            }
            if (folders && comparer.FilesOnly)
            {
                Command(comparer.Name + " 仅支持文件比较", "\uE8B7");
                return;
            }
            Command($"{title} · {comparer.Name}", folders ? "\uE8B7" : "\uE8AB",
                $"{comparer.Executable}\n{left}\n{right}", () => ExternalTools.Compare(comparer.Executable, left, right, folders));
        }
        void EditFile(string? file, string side)
        {
            if (file == null || editor == null) return;
            Command($"打开{side}文件 · {editor.Name}", "\uE70F", $"{editor.Executable}\n{file}",
                () => ExternalTools.Editor(editor.Executable, file));
        }

        if (!Ready()) { Command("比较完成后可打开外部工具", "\uE8AB"); return; }
        string? l = _left, r = _right;
        if (folderPage)
        {
            ComparePair(_rootL, _rootR, true, "比较当前两侧目录");
            if (Entries.SelectedItem is not FolderRow row || row.Status is FolderStatus.Skipped or FolderStatus.Error) return;
            l = row.LeftPath;
            r = row.RightPath;
            if (row.IsDirectory)
            {
                if (comparer is { FilesOnly: false }) ComparePair(l, r, true, "比较所选子目录");
                return;
            }
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (editor == null) Command("请先选择编辑器", "\uE70F");
        else
        {
            EditFile(l, "左侧");
            EditFile(r, "右侧");
        }
        if (!folderPage || comparer != null) ComparePair(l, r, false, folderPage ? "比较所选文件" : "比较两侧文件");
    }

    // Like FluentGit 2432653, Views/ExternalTools.cs, a picker changes only the
    // dialog draft. Saving validates both programs, without starting either one.
    async Task ConfigureToolsAsync()
    {
        if (_toolsDialog || _closed) return;
        _toolsDialog = true;
        try
        {
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = A.Error, Visibility = Visibility.Collapsed };
            void Error(string text) { message.Text = text; message.Visibility = Visibility.Visible; }
            ToolSettings settings;
            try { settings = ToolSettings.Load(ToolSettings.Profile); }
            catch (Exception ex) { Error(ex.Message); settings = new(); }

            var tools = ExternalTools.Detect();
            var fields = new StackPanel { Spacing = 16, MinWidth = Math.Min(XamlRoot.Size.Width * .55, 392) };
            Func<string> AddChoice(bool editor, string savedPath)
            {
                string label = editor ? "文本编辑器" : "外部比较器";
                var section = new StackPanel { Spacing = 6 };
                section.Children.Add(StrongLabel(label));
                var line = Columns(0, -1);
                line.ColumnSpacing = 8;
                var select = line.At(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }, 0);
                AutomationProperties.SetName(select, label);
                var browse = line.At(new Button { Content = "浏览…", Padding = new(14, 5, 14, 5) }, 1);
                AutomationProperties.SetName(browse, "选择" + label);
                var custom = new TextBox
                {
                    Text = savedPath, FontSize = 13, PlaceholderText = "已安装程序的完整 .exe 路径",
                    IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, Background = A.Input, Foreground = A.Text
                };
                AutomationProperties.SetName(custom, label + "路径");
                var detail = Label("", 12, A.Detail);
                var choices = tools.Where(t => editor ? t.CanEdit : t.CanCompare).ToList();
                var preferred = choices.FirstOrDefault();
                string autoName = preferred == null ? "未检测到程序" : preferred.Name;
                select.Items.Add($"自动选择 · {autoName}");
                int current = savedPath.Length == 0 ? 0 : choices.Count + 1;
                foreach (var tool in choices)
                {
                    if (tool.Executable.Equals(savedPath, StringComparison.OrdinalIgnoreCase)) current = select.Items.Count;
                    var option = new ComboBoxItem { Content = tool.Name };
                    ToolTipService.SetToolTip(option, tool.Executable);
                    select.Items.Add(option);
                }
                select.Items.Add("自定义程序…");
                int customIndex = select.Items.Count - 1;
                select.SelectionChanged += (_, _) =>
                {
                    int index = select.SelectedIndex;
                    custom.Visibility = Visible(index == customIndex);
                    detail.Visibility = Visible(index != customIndex);
                    var tool = index > 0 && index < customIndex ? choices[index - 1] : preferred;
                    detail.Text = tool == null ? "可浏览本机或手动填写程序路径" :
                        (!editor && tool.FilesOnly ? "仅文件 · " : "") + tool.Executable;
                    ToolTipService.SetToolTip(detail, detail.Text);
                };
                select.SelectedIndex = current;
                browse.Click += async (_, _) =>
                {
                    try
                    {
                        var picker = new FileOpenPicker(_window.AppWindow.Id)
                        {
                            SettingsIdentifier = editor ? "fluentdiff-editor" : "fluentdiff-comparer"
                        };
                        picker.FileTypeFilter.Add(".exe");
                        if (await picker.PickSingleFileAsync() is { } file)
                        {
                            custom.Text = file.Path;
                            select.SelectedIndex = customIndex;
                            message.Visibility = Visibility.Collapsed;
                        }
                    }
                    catch (Exception e) { Error(e.Message); }
                };
                section.Children.Add(line);
                section.Children.Add(detail);
                section.Children.Add(custom);
                fields.Children.Add(section);
                return () =>
                {
                    int index = select.SelectedIndex;
                    if (index == 0) return "";
                    if (index != customIndex) return choices[index - 1].Executable;
                    if (string.IsNullOrWhiteSpace(custom.Text)) throw new ArgumentException($"请选择{label}或切换到自动选择。");
                    return custom.Text.Trim();
                };
            }

            var getEditor = AddChoice(true, settings.Editor);
            var getComparer = AddChoice(false, settings.Comparer);
            fields.Children.Add(new TextBlock
            {
                FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = A.Detail,
                Text = "自定义比较器按先左后右接收两个路径。VS Code 仅比较文件。\n只在点击打开或比较时启动程序。外部工具可修改原文件。"
            });
            fields.Children.Add(message);

            var dialog = new ContentDialog
            {
                Title = "外部工具", Content = fields, XamlRoot = XamlRoot, RequestedTheme = A.Theme,
                PrimaryButtonText = "保存", CloseButtonText = "取消", Background = A.Paper,
                CornerRadius = new(12)
            };
            dialog.Resources["AccentButtonBackground"] = A.Accent;
            dialog.Resources["AccentButtonForeground"] = A.AccentText;
            dialog.PrimaryButtonClick += (_, e) =>
            {
                try { new ToolSettings(getEditor(), getComparer()).Save(ToolSettings.Profile); }
                catch (Exception ex) { e.Cancel = true; Error(ex.Message); }
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { AlertUser(ex.Message); }
        finally { _toolsDialog = false; }
    }
}
