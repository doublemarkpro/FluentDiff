using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
namespace FluentDiff;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    readonly List<CompareView> _tabs = [];
    CompareView? _current;
    bool _dialog, _allowClose;
    internal bool MergeTool { get; }=Environment.GetCommandLineArgs().ElementAtOrDefault(1)=="--mergetool";
    internal bool CanRestartForUpdate()=>!MergeTool&&!_tabs.Any(v=>v.IsSaving||v.HasChanges||v.HasSyncChoices||v._toolsDialog||v.Working);
    internal void FinishTool(bool saved)
    {
        if(!MergeTool)return;
        Environment.ExitCode=saved?0:1;
        _allowClose=true;
        Close();
    }
    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        var icon = Path.Join(AppContext.BaseDirectory, "Assets", "FluentDiff.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(1180 * scale), (int)(area.Width * .95));
        int h = Math.Min((int)(776 * scale), (int)(area.Height * .94));
        AppWindow.MoveAndResize(new RectInt32(area.X+(area.Width-w)/2,area.Y+(area.Height-h)/2,w,h));
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = Math.Min(w,(int)(720*scale));
            p.PreferredMinimumHeight = Math.Min(h,(int)(480*scale));
        }
        Root.SizeChanged += (_,_) => SizeBar();
        Root.PreviewKeyDown += OnKey;
        Help.Click += async (_,_) => await Dialog(false);
        NewButton.Visibility=MergeTool?Visibility.Collapsed:Visibility.Visible;
        SessionButton.Visibility=NewButton.Visibility;
        SessionButton.Click+=async (_,_)=>await ManageSessionsAsync();
        UpdatesButton.Click+=async (_,_)=>{
            if(_dialog||_current?._toolsDialog==true)return;
            _dialog=true;
            try{await CheckForUpdatesAsync();}
            catch(Exception ex){App.Log(ex);}
            finally{_dialog=false;}
        };
        Settings.Click += async (_,_) => await Dialog(true);
        A.Changed += Refresh;
        Refresh();
        Root.Loaded += Start;
        AppWindow.Closing += OnClosing;
        Closed += (_,_) => { _noticeTimer.Stop(); Checkpoint(); A.Changed -= Refresh; foreach (var view in _tabs) view.Stop(); };
    }
    void SizeBar()
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        CaptionSpace.Width = Math.Max(140, AppWindow.TitleBar.RightInset / scale + 4);
        SessionLabel.Visibility=Ui.Visible(Root.ActualWidth>=870);
        TabScroller.MaxWidth = Math.Max(104, Root.ActualWidth - CaptionSpace.Width - (Root.ActualWidth>=870?472:435));
    }
    void Start(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= Start;
        double scale=Root.XamlRoot.RasterizationScale;
        Root.XamlRoot.Changed += (_,_) => {
            SizeBar();
            if(scale==Root.XamlRoot.RasterizationScale)return;
            scale=Root.XamlRoot.RasterizationScale;
            foreach(var tab in _tabs)tab.DpiChanged();
        };
        SizeBar();
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        _skipCheckpoint=MergeTool||args is ["--difftool" or "--explorer-left",..];
        var view = NewTab();
        if (HandleExplorerArgs(args, view)) return;
        if (args is ["--session",var session]) { _=ImportSessionAsync(session);return; }
        if (args is [var file]&&file.EndsWith(".fluentdiff",StringComparison.OrdinalIgnoreCase)){_=ImportSessionAsync(file);return;}
        if (args is ["--three-demo"]) view.OpenThreeDemo();
        else if (args is ["--three",var basis,var local,var remote]) view.OpenThree(basis,local,remote);
        else if (args is ["--three" or "--mergetool",var b,var l1,var r1,var dest]) view.OpenThree(b,l1,r1,dest);
        else if (MergeTool) view.InvalidTool();
        else if (args is ["--git",var repo]) view.OpenGit(repo);
        else if (args is ["--git",var root,var path]) view.OpenGit(root,path);
        else if (args is ["--difftool",var a,var b2]) view.LoadPaths(a,b2);
        else if (args is ["--sample"]) view.OpenSample();
        else if (args is ["--merge"]) view.OpenMergeSample();
        else if (args is ["--sync"]) view.OpenSyncSample();
        else if (args is ["--images"]) view.OpenImages();
        else if (args is ["--engineering"]) OpenEngineering(view);
        else if (args is ["--documents"]) OpenDocuments(view);
        else if (args is ["--batch-ui"]) view.OpenBatch();
        else if (args is ["--batch-ui",var plan]) view.OpenBatch(path:plan);
        else if (args is ["--batch-demo"]) view.OpenBatch(demo:true);
        else if (args is ["--update-started" or "--update-restored",..]) return;
        else if (args is [var l,var r]) view.LoadPaths(l,r);
        else if (args is [var single]) view.LoadPaths(single,"");
    }
    void Refresh()
    {
        Root.RequestedTheme = A.Theme;
        Root.Background = A.Frame;
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = A.Text.Color;
        bar.ButtonHoverForegroundColor = A.Text.Color;
        bar.ButtonHoverBackgroundColor = A.Hover.Color;
        foreach (var view in _tabs) view.RefreshTheme();
        RenderTabs();
    }
    void NewClicked(object sender,RoutedEventArgs e) => NewTab();
    internal void OpenPair(string left,string right,CompareRules? rules=null)
    {
        var view=NewTab();
        if(rules!=null)view.SetRules(rules);
        view.LoadPaths(left,right);
    }
    internal bool SyncRunning=>_tabs.Any(v=>v.SyncRunning);
    internal bool SyncBlocked(IReadOnlySet<string> paths)=>_tabs.Any(v=>v.IsSaving||v.HasPendingFile(paths));
    internal void OpenEngineering()=>OpenEngineering(NewTab());
    void OpenEngineering(CompareView first)
    {
        string Sample(string version,string ext)=>Path.Join(AppContext.BaseDirectory,"Samples","Sensor_v"+version,"Release","Sensor."+ext);
        first.LoadPaths(Sample("1.8","bin"),Sample("1.9","bin"));
        foreach(string ext in new[]{"hex","map"})OpenPair(Sample("1.8",ext),Sample("1.9",ext));
    }
    CompareView NewTab()
    {
        var view = new CompareView(this);
        _tabs.Add(view);
        Sessions.Children.Add(view);
        ActivateView(view);
        return view;
    }
    internal void RenderTabs()
    {
        Tabs.Children.Clear();
        foreach (var view in _tabs)
        {
            var active = view == _current;
            var group = new Grid { Height=30, CornerRadius=new(5), Background=active ? A.Paper : null };
            var panel = new StackPanel { Orientation=Orientation.Horizontal };
            var btn = Ui.Button(view.Caption, view.InBatch?"\uE8FD":view.IsFolder ? "\uE8B7" : "\uE8A5", () => ActivateView(view), view.Description);
            if (btn.Content is StackPanel content && content.Children.Last() is TextBlock label)
            {
                label.MaxWidth = 133;
                label.Foreground = active ? A.Text : A.Detail;
            }
            panel.Children.Add(btn);
            var close = Ui.Button("", "\uE711", () => CloseView(view), "关闭比较 (Ctrl+W)");
            close.Width=25; close.Padding=new Thickness(2);
            panel.Children.Add(close);
            group.Children.Add(panel);
            if (active) group.Children.Add(new Border { Background=A.Accent, Width=28, Height=2, VerticalAlignment=VerticalAlignment.Bottom, CornerRadius=new(2) });
            Tabs.Children.Add(group);
            if (active) group.Loaded += (_,_) => group.StartBringIntoView();
        }
    }
    void ActivateView(CompareView view)
    {
        _current=view;
        foreach (var v in _tabs) v.Visibility = v == view ? Visibility.Visible : Visibility.Collapsed;
        RenderTabs(); view.FocusView();
    }
    async void CloseView(CompareView view)
    {
        if (_dialog || !await view.CanLeaveAsync()) return;
        if(MergeTool){FinishTool(false);return;}
        int i=_tabs.IndexOf(view);
        if (i<0) return;
        view.Stop();
        Sessions.Children.Remove(view);
        _tabs.Remove(view);
        if (_tabs.Count==0) NewTab();
        else if (view==_current) ActivateView(_tabs[Math.Min(i,_tabs.Count-1)]);
        else RenderTabs();
    }
    async void OnClosing(AppWindow window, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        if (_dialog || _tabs.Any(v=>v.IsSaving || v._toolsDialog)) { args.Cancel=true; return; }
        var changed=_tabs.Where(v=>v.HasChanges||v.HasSyncChoices).ToList();
        if (changed.Count==0) return;
        args.Cancel=true;
        var names=string.Join("\n",changed.Take(5).Select(v=>v.Caption));
        if (await AskAsync("关闭 FluentDiff？",$"{changed.Count} 个比较中还有未保存的编辑、批量任务或同步选择。关闭将放弃这些更改。\n\n{names}","放弃更改")==ContentDialogResult.Primary)
        {
            _allowClose=true;
            Close();
        }
    }
    internal Task<ContentDialogResult> AskAsync(string title,string description,string primary,string secondary="")=>
        AskContentAsync(title,new TextBlock{TextWrapping=TextWrapping.Wrap, Text=description, IsTextSelectionEnabled=true},primary,secondary);
    internal async Task<ContentDialogResult> AskContentAsync(string title,FrameworkElement content,string primary,string secondary="")
    {
        if (_dialog || _current?._toolsDialog==true) return ContentDialogResult.None;
        _dialog=true;
        try
        {
            return await new ContentDialog {
                XamlRoot=Root.XamlRoot, RequestedTheme=A.Theme, Title=title,
                Content=content,
                PrimaryButtonText=primary, SecondaryButtonText=secondary, CloseButtonText="取消",
                DefaultButton=ContentDialogButton.Close }.ShowAsync();
        }
        catch(Exception ex) { App.Log(ex); return ContentDialogResult.None; }
        finally { _dialog=false; }
    }
    async Task Dialog(bool settings)
    {
        if (_dialog) return;
        _dialog=true;
        try
        {
            if (settings) await A.ShowAsync(Root.XamlRoot);
            else await new ContentDialog {
                XamlRoot=Root.XamlRoot, RequestedTheme=A.Theme, Title="FluentDiff  0.9.0",
                Content=new TextBlock { TextWrapping=TextWrapping.Wrap, LineHeight=27, Text=
                  "拖入两个文件或目录开始比较。超过 32 MiB 的普通文件自动分块比较。Ctrl+B 打开批量比较。三方比较可拖入三个文件，核对基准、本地和传入版本。F7 / F8 定位冲突，全部解决后按 Ctrl+S 保存。\n\nCtrl+O　会话管理　　　Ctrl+Alt+S　保存会话\nCtrl+R　比较规则　　　首页可启用资源管理器右键菜单\nCtrl+N　新建比较　　　Ctrl+W　关闭当前比较\nCtrl+Tab　切换比较　　Ctrl+,　个性化\nEnter　打开选中项　　 Esc　返回或关闭查找\nF7 / F8　上一处 / 下一处差异（也可用 Alt+↑ / ↓）\nAlt+Home / End　第一处 / 最后一处差异\nCtrl+F　筛选或定位　　F5　重新比较\nCtrl+D　仅看差异　　　Ctrl+Shift+S　交换左右\nAlt+← / →　将当前差异块复制到左侧 / 右侧\nCtrl+Z / Y　撤销 / 重做　　Ctrl+S　保存或同步预览\nCtrl+Enter　比较、应用编辑或核对同步计划\n同步预览中，Alt+← / → 设定方向，F7 / F8 定位冲突。\nCtrl+E　导出报告　　　Ctrl+T　外部工具\nCtrl+0 / 1　适应窗口 / 实际大小\n滚轮缩放图片，拖动平移，点击差异区域定位。\n\n固件偏移使用十六进制。BIN 填基址，HEX 填地址增量。" },
                CloseButtonText="知道了" }.ShowAsync();
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _dialog=false; }
    }
    async void OnKey(object sender,KeyRoutedEventArgs e)
    {
        if (_dialog || _current==null || _current._toolsDialog) return;
        static bool Key(VirtualKey k) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k)&CoreVirtualKeyStates.Down)!=0;
        bool ctrl=Key(VirtualKey.Control),shift=Key(VirtualKey.Shift),alt=Key(VirtualKey.Menu);
        e.Handled=true;
        if (!MergeTool&&ctrl&&e.Key==VirtualKey.O) await ManageSessionsAsync();
        else if (!MergeTool&&ctrl&&alt&&e.Key==VirtualKey.S) await ManageSessionsAsync(true);
        else if (!MergeTool&&ctrl&&e.Key==VirtualKey.R) await _current.EditRulesAsync();
        else if (!MergeTool&&ctrl&&e.Key==VirtualKey.B) NewTab().OpenBatch();
        else if (ctrl && e.Key==VirtualKey.N) { if(!MergeTool)NewTab(); }
        else if (ctrl && e.Key==VirtualKey.W) CloseView(_current);
        else if (ctrl && e.Key==VirtualKey.Tab) ActivateView(_tabs[(_tabs.IndexOf(_current)+(shift?_tabs.Count-1:1))%_tabs.Count]);
        else if (e.Key==VirtualKey.F1 || (ctrl && (int)e.Key==188)) await Dialog(e.Key!=VirtualKey.F1);
        else e.Handled=_current.HandleKey(e.Key,ctrl,shift,alt);
    }
}
