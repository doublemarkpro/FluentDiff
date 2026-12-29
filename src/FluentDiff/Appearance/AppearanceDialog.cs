using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentDiff;

internal static partial class Appearance
{
    private static bool _dialogOpen;

    // Model the dialog as a transaction, as in FluentSnap's AppearanceDialog.
    // Closing via Escape, window dismissal or Cancel restores the same snapshot.
    public static async Task ShowAsync(XamlRoot root)
    {
        if (_dialogOpen) return;
        var original = _current;
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = Theme, Language = "zh-CN",
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            CornerRadius = new(12), Background = Paper
        };
        dialog.Resources["ContentDialogPadding"] = new Thickness(0);
        dialog.Resources["ContentDialogSeparatorThickness"] = new Thickness(0);
        dialog.Resources["ContentDialogTopOverlay"] = Paper;
        AutomationProperties.SetName(dialog, "个性化");
        var subtle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        var updates = new List<Action>();
        bool saved = false;

        Button MakeButton(string name, UIElement content, Action click)
        {
            var button = new Button
            {
                Style = subtle, Padding = new(0), BorderThickness = new(0),
                MinWidth = 0, MinHeight = 0, CornerRadius = new(6), Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => click();
            return button;
        }

        Border Segments(params (string Label, Func<bool> Active, Action Choose)[] choices)
        {
            var group = new StackPanel { Spacing = 3, Orientation = Orientation.Horizontal };
            foreach (var choice in choices)
            {
                var label = new TextBlock { Text = choice.Label, FontSize = 13 };
                var tile = new Border { Padding = new(11, 6, 11, 6), CornerRadius = new(5), Child = label };
                var button = MakeButton(choice.Label, tile, choice.Choose);
                group.Children.Add(button);
                updates.Add(() =>
                {
                    bool active = choice.Active();
                    tile.Background = active ? Accent : null;
                    label.Foreground = active ? AccentText : Text;
                    AutomationProperties.SetItemStatus(button, active ? "已选中" : "");
                });
            }
            return new Border
            {
                BorderBrush = Border, BorderThickness = new(1), CornerRadius = new(8),
                Padding = new(3), Child = group
            };
        }

        Button Swatch(ThemeScheme scheme)
        {
            var ink = new SolidColorBrush();
            var tint = new SolidColorBrush();
            var check = new FontIcon
            {
                Glyph = "\uE73E", FontSize = 11, Foreground = ink, HorizontalAlignment = HorizontalAlignment.Right
            };
            var sample = new Grid
            {
                Height = 28, CornerRadius = new(5), Padding = new(7), Background = tint,
                Children =
                {
                    new Border { Height = 5, CornerRadius = new(3), Width = 25, VerticalAlignment = VerticalAlignment.Top,
                        HorizontalAlignment = HorizontalAlignment.Left, Background = ink },
                    new Border { Height = 3, CornerRadius = new(2), Margin = new(0,0,17,0), Opacity = .60,
                        VerticalAlignment = VerticalAlignment.Bottom, Background = ink },
                    check
                }
            };
            var name = new TextBlock { Text = scheme.Name, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center };
            var tile = new Border
            {
                BorderThickness = new(2), Padding = new(6), CornerRadius = new(7),
                Child = new StackPanel { Spacing = 4, Children = { sample, name } }
            };
            var button = MakeButton(scheme.Name, tile, () => Apply(_current with { Scheme = scheme.Id }));
            updates.Add(() =>
            {
                var colors = scheme.For(Dark);
                bool selected = scheme.Id == _current.Scheme;
                tint.Color = HighContrast ? Paper.Color : Rgb(colors.Alternate);
                ink.Color = HighContrast ? Text.Color : Rgb(colors.Accent);
                tile.BorderBrush = selected ? Accent : null;
                tile.Background = selected ? Hover : null;
                name.Foreground = selected ? Accent : Text;
                check.Opacity = selected ? 1 : 0;
                AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
            });
            return button;
        }

        var swatches = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int i = 0; i < 4; i++) swatches.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < 2; i++) swatches.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < ThemeScheme.All.Length; i++)
        {
            var button = Swatch(ThemeScheme.All[i]);
            Grid.SetRow(button, i / 4);
            Grid.SetColumn(button, i % 4);
            swatches.Children.Add(button);
        }

        var hex = new TextBlock
        {
            Foreground = Detail, FontFamily = new FontFamily("Consolas"), FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        var reset = MakeButton("恢复默认", new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Margin = new(9, 6, 9, 6),
            Children =
            {
                new FontIcon { Glyph = "\uE777", FontSize = 14, Foreground = Text },
                new TextBlock { Text = "恢复默认", FontSize = 13, Foreground = Text }
            }
        }, () => Apply(new Options()));
        var modes = Segments(
            ("跟随系统", () => _current.Mode == "System", () => Apply(_current with { Mode = "System" })),
            ("浅色", () => _current.Mode == "Light", () => Apply(_current with { Mode = "Light" })),
            ("深色", () => _current.Mode == "Dark", () => Apply(_current with { Mode = "Dark" })));
        var density = Segments(
            ("紧凑", () => RowHeight == 26, () => Apply(_current with { RowHeight = 26 })),
            ("标准", () => RowHeight == 32, () => Apply(_current with { RowHeight = 32 })),
            ("宽松", () => RowHeight == 40, () => Apply(_current with { RowHeight = 40 })));

        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = Error, Visibility = Visibility.Collapsed
        };
        var cancel = new Button { Content = "取消", MinWidth = 100, MinHeight = 34, CornerRadius = new(6) };
        var save = new Button
        {
            Content = "保存", MinWidth = 100, MinHeight = 34, CornerRadius = new(6),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Foreground = AccentText, Background = Accent
        };
        save.Resources["AccentButtonBackgroundPointerOver"] = Accent;
        save.Resources["AccentButtonBackgroundPressed"] = Accent;
        save.Resources["AccentButtonForegroundPointerOver"] = AccentText;
        save.Resources["AccentButtonForegroundPressed"] = AccentText;
        cancel.Click += (_, _) => dialog.Hide();
        save.Click += (_, _) =>
        {
            try
            {
                _current.Save();
                saved = true;
                dialog.Hide();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                message.Text = "无法保存外观设置，请检查本地应用数据目录的写入权限和磁盘空间。";
                message.Visibility = Visibility.Visible;
            }
        };
        var options = new StackPanel
        {
            Padding = new(24, 20, 24, 16), Spacing = 12, Background = Paper,
            Children =
            {
                Field("个性化", reset, 22),
                Field("外观模式", modes),
                Field("主题配色", hex),
                swatches,
                Field("目录行高", density),
                message
            }
        };
        var footer = new Border
        {
            Background = Header, BorderBrush = Border, BorderThickness = new(0, 1, 0, 0), Padding = new(22, 14, 22, 14),
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                Orientation = Orientation.Horizontal, Spacing = 10, Children = { cancel, save }
            }
        };
        dialog.Content = new StackPanel { Width = 488, Children = { options, footer } };

        void RefreshDialog()
        {
            dialog.RequestedTheme = Theme;
            hex.Text = HighContrast ? "系统高对比度" : $"#{Accent.Color.R:X2}{Accent.Color.G:X2}{Accent.Color.B:X2}";
            foreach (var update in updates) update();
        }

        _dialogOpen = true;
        Changed += RefreshDialog;
        try
        {
            RefreshDialog();
            await dialog.ShowAsync();
        }
        finally
        {
            Changed -= RefreshDialog;
            _dialogOpen = false;
            if (!saved) Apply(original);
        }
    }

    private static Grid Field(string label, FrameworkElement content, double size = 13)
    {
        var heading = new TextBlock
        {
            Text = label, Foreground = Text, FontWeight = FontWeights.SemiBold,
            FontSize = size, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(content, 1);
        return new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { heading, content }
        };
    }
}
