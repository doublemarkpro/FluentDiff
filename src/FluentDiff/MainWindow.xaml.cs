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
        TabScroller.MaxWidth = Math.Max(104, Root.ActualWidth - CaptionSpace.Width - (Root.ActualWidth>=870?433:396));
        foreach(var header in _headers.Values)header.Title.MaxWidth=Math.Min(133,TabScroller.MaxWidth-75);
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
    // Avoid replacing every WinUI button (and losing keyboard focus) on
    // each background comparison completion or active-tab change.
    sealed record TabHeader(Grid Root, Button Select, TextBlock Title, FontIcon Glyph, Border Indicator);
    readonly Dictionary<CompareView,TabHeader> _headers=[];
    TabHeader CreateHeader(CompareView view)
    {
        var root=new Grid{Height=32,CornerRadius=new(6)};
        var panel=new StackPanel{Orientation=Orientation.Horizontal};
        var select=Ui.Button(view.Caption,"\uE8A5",()=>ActivateView(view));
        var content=(StackPanel)select.Content;
        var title=(TextBlock)content.Children[1];
        title.MaxWidth=Math.Clamp(TabScroller.MaxWidth-75,30,133);
        var close=Ui.Button("","\uE711",()=>CloseView(view),"关闭比较 (Ctrl+W)");
        close.Width=26;close.Height=26;close.Padding=new(0);close.Margin=new(0,0,3,0);
        ((FontIcon)((StackPanel)close.Content).Children[0]).FontSize=12;
        panel.Children.Add(select);panel.Children.Add(close);
        var indicator=new Border{Background=A.Accent,Width=28,Height=2,VerticalAlignment=VerticalAlignment.Bottom,
            CornerRadius=new(2),IsHitTestVisible=false};
        root.Children.Add(panel);root.Children.Add(indicator);
        Tabs.Children.Add(root);
        return new(root,select,title,(FontIcon)content.Children[0],indicator);
    }
    internal void RenderTabs()
    {
        foreach(var view in _tabs)
        {
            if(!_headers.TryGetValue(view,out var h))_headers[view]=h=CreateHeader(view);
            bool active=view==_current;
            string name=view.Caption;
            bool reveal=active&&(h.Indicator.Visibility!=Visibility.Visible||h.Title.Text!=name||!h.Root.IsLoaded);
            h.Title.Text=name;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(h.Select,name);
            ToolTipService.SetToolTip(h.Select,view.Description);
            h.Title.Foreground=active?A.Text:A.Detail;
            h.Glyph.Glyph=view.InBatch?"\uE8FD":view.IsFolder?"\uE8B7":"\uE8A5";
            h.Glyph.Foreground=active?A.Accent:A.Detail;
            h.Root.Background=active?A.Paper:null;
            h.Indicator.Visibility=Ui.Visible(active);
            if(reveal)DispatcherQueue.TryEnqueue(()=>{if(_current==view&&h.Root.IsLoaded)h.Root.StartBringIntoView();});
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
        if(_headers.Remove(view,out var header))Tabs.Children.Remove(header.Root);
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
    static ScrollViewer Shortcuts()
    {
        var panel=new StackPanel{Spacing=4,MinWidth=350,Margin=new(0,0,12,0)};
        void Section(string name,string glyph)
        {
            var group=Ui.Columns(24,0);
            group.Margin=new(0,panel.Children.Count==0?0:12,0,5);
            var icon=Ui.Icon(glyph,16);icon.Foreground=A.Accent;
            group.Children.Add(icon);
            var heading=Ui.Label(name,15);heading.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;
            heading.Margin=new(6,0,0,0);Grid.SetColumn(heading,1);group.Children.Add(heading);
            panel.Children.Add(group);
        }
        void Hint(string title,string keys)
        {
            var row=Ui.Columns(0,-1);row.MinHeight=29;
            row.Children.Add(Ui.Label(title));
            var badge=new Border{Background=A.Header,BorderBrush=A.Border,BorderThickness=new(1),Padding=new(9,2,9,2),
                CornerRadius=new(5),Child=Ui.Label(keys,12,A.Detail),VerticalAlignment=VerticalAlignment.Center};
            Grid.SetColumn(badge,1);row.Children.Add(badge);panel.Children.Add(row);
        }
        Section("比较与会话","\uE8A5");
        Hint("新建比较 / 关闭标签","Ctrl+N / Ctrl+W");
        Hint("切换标签","Ctrl+Tab");
        Hint("批量比较","Ctrl+B");
        Hint("会话管理 / 保存会话","Ctrl+O / Ctrl+Alt+S");
        Hint("比较规则 / 个性化","Ctrl+R / Ctrl+,");
        Hint("交换左右","Ctrl+Shift+S");
        Hint("重新比较 / 开始批量任务","F5");
        Hint("导出报告 / 外部工具","Ctrl+E / Ctrl+T");
        Section("查看差异","\uE721");
        Hint("查找、筛选或定位十六进制偏移","Ctrl+F");
        Hint("上一处 / 下一处差异或冲突","F7 / F8");
        Hint("第一处 / 最后一处差异","Alt+Home / End");
        Hint("仅看差异 / 查看大文件区间","Ctrl+D");
        Hint("上一页 / 下一页","Ctrl+PageUp / PageDown");
        Hint("适应窗口 / 实际大小","Ctrl+0 / Ctrl+1");
        Hint("打开选中项 / 返回","Enter / Esc");
        Section("编辑、合并与同步","\uE70F");
        Hint("复制差异块或选择同步方向","Alt+← / Alt+→");
        Hint("撤销 / 重做","Ctrl+Z / Ctrl+Y");
        Hint("应用编辑或核对同步计划","Ctrl+Enter");
        Hint("保存文件、清单或预览同步","Ctrl+S");
        var note=Ui.Label("拖入三个文件可进行三方比较。大文件按字节分块读取，文本片段只供预览。固件地址与偏移量使用十六进制。",13,A.Detail);
        note.TextWrapping=TextWrapping.Wrap;note.Margin=new(0,12,0,0);panel.Children.Add(note);
        return new ScrollViewer{Content=panel,MaxHeight=410,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }
    async Task Dialog(bool settings)
    {
        if (_dialog) return;
        _dialog=true;
        try
        {
            if (settings) await A.ShowAsync(Root.XamlRoot);
            else await new ContentDialog {
                XamlRoot=Root.XamlRoot, RequestedTheme=A.Theme, Title=$"FluentDiff  {typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}",
                Content=Shortcuts(), CloseButtonText="知道了" }.ShowAsync();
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
