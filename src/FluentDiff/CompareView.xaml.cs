using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView : UserControl
{
    enum Page { Home, Input, Folders, File, Sync, Three, Batch }
    internal bool Working=>_work!=null;
    readonly MainWindow _window;
    Page _page;
    bool _closed, _changing, _paste;
    string _rootL="",_rootR="",_filterText="";
    string? _left,_right;
    CancellationTokenSource? _work;
    // Keep WinUI container realization bounded even when the first layout or
    // an automation client measures every row. Search and hunks stay global.
    const int PageSize=1000;
    int _folderStart,_lineStart;
    void PageLabel(int start,int count)
    {
        PageControls.Visibility=Visible(count>PageSize);
        PageNumber.Text=$"{start/PageSize+1} / {(count+PageSize-1)/PageSize} 页";
        PageLeft.IsEnabled=start>0;PageRight.IsEnabled=start+PageSize<count;
    }
    void TurnPage(int direction)
    {
        if(PageControls.Visibility!=Visibility.Visible)return;
        if(InSync){TurnSyncPage(direction);return;}
        if(InThree){TurnThreePage(direction);return;}
        if(IsFolder)
        {
            int target=_folderStart+direction*PageSize;
            if(target<0||target>=_visible.Count)return;
            FillFolderPage(target,null);
            Entries.ScrollIntoView(_visible[target],ScrollIntoViewAlignment.Leading);
        }
        else if(InEngineering)TurnEngineeringPage(direction);
        else if(_page==Page.File&&_comparison!=null)
        {
            int target=_lineStart+direction*PageSize;
            if(target<0||target>=_shown.Length)return;
            FillLinePage(target);SelectPageBlock();Lines.ScrollIntoView(_shown[target],ScrollIntoViewAlignment.Leading);
        }
    }
    readonly DispatcherTimer _debounce = new() { Interval=TimeSpan.FromMilliseconds(150) };
    public bool IsFolder => _page==Page.Folders;
    public string Caption => (Dirty||EditingText||ThreeDirty||InBatch&&_planDirty?"●  ":"")+(_page switch {
        Page.Batch=>"批量比较",
        Page.Three=>(_gitFile==null?"三方":"Git")+" · "+_threeName,
        Page.Home=>"新比较", Page.Input=>"粘贴文本", Page.Folders=>NameOf(_rootL), Page.Sync=>"同步 · "+NameOf(_rootL),
        _=>_paste?_entryTitle??"文本比较":NameOf(_left??_right??"") });
    public string Description => InBatch?$"批量比较 · {_jobs.Count} 个任务":InThree?string.Join("\n",_threeNames):_paste?"文本比较":LeftPath.Text+"\n"+RightPath.Text;
    static string NameOf(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is {Length:>0} n?n:path;

    public CompareView(MainWindow window)
    {
        _window=window;
        InitializeComponent();
        PageLeft.Click+=(_,_)=>TurnPage(-1);
        PageRight.Click+=(_,_)=>TurnPage(1);
        PathBox(LeftPath,LeftFrame,LeftTail);
        PathBox(RightPath,RightFrame,RightTail);
        Shell.DragOver+=(_,e)=>{
            if(InThree||_window.MergeTool||!e.DataView.Contains(StandardDataFormats.StorageItems))return;
            e.AcceptedOperation=DataPackageOperation.Copy;
            e.Handled=true;
        };
        Shell.Drop+=DropItems;
        PickLeft.Flyout=PickerMenu(true); PickRight.Flyout=PickerMenu(false);
        SwapButton.Click+=(_,_)=>Swap();
        Cancel.Click+=(_,_)=>_work?.Cancel();
        Dismiss.Click+=(_,_)=>Alert.Visibility=Visibility.Collapsed;
        RefreshButton.Click+=(_,_)=>RefreshCurrent();
        Quick.Children.Add(LaunchTile("选择文件","\uE8A5",()=>Pick(true,false,true),"选择两份文件进行比较"));
        Quick.Children.Add(LaunchTile("选择文件夹","\uE8B7",()=>Pick(true,true,true),"核对目录内容并预览同步操作"));
        Quick.Children.Add(LaunchTile("粘贴文本","\uE77F",Edit,"并排粘贴两段文本，按 Ctrl+Enter 比较"));
        Quick.Children.Add(LaunchTile("三方比较","\uE8AB",()=>ChooseThree("","",""),"选择基准、本地和传入文件"));
        Quick.Children.Add(LaunchTile("批量比较","\uE8FD",()=>OpenBatch(),"管理多组比较任务 (Ctrl+B)"));
        SetupBatch();
        RuleButton.Click+=async (_,_)=>await EditRulesAsync();
        HideBuild.Click+=(_,_)=>RenderFolder();
        _debounce.Tick+=(_,_)=>{
            _debounce.Stop();
            if (IsFolder) FlushFolderSearch();
            else if(InEngineering){if(_document!=null)FilterDocument();else if(_maps!=null)FilterMap();}
            else if (_page==Page.File) FindNext(true);
        };
        Search.TextChanged+=(_,_)=>{if(!_changing){_debounce.Stop();_debounce.Start();}};
        SetupFolders();SetupText();SetupMerge();SetupEngineering();SetupImages();SetupTools();SetupSync();SetupThree();
        void Sample(string title,Action action,string tip)
        {
            var button=Ui.Button(title,"",action,tip);
            button.Width=82;
            Advanced.Children.Add(button);
        }
        Sample("打开示例",OpenSample,"查看两版工程的目录和源代码差异");
        Sample("工程示例",_window.OpenEngineering,"比较 BIN、HEX 和 MAP");
        Sample("图片示例",OpenImages,"查看叠加和像素差异");
        Sample("数据示例",()=>_window.OpenDocuments(this),"比较 Excel、CSV、ZIP、JSON 和 XML");
        Sample("合并示例",OpenMergeSample,"在临时副本中编辑并双向合并");
        Sample("三方示例",OpenThreeDemo,"尝试解决三方合并冲突");
        Sample("同步示例",OpenSyncSample,"在临时副本中预览同步与冲突处理");
        RefreshTheme();
        Display(Page.Home);
        LoadRecent();
        SizeChanged+=(_,_)=>{ if(ActualWidth>0) ResizeColumns(); };
    }

    // When two leaf names match, preserve the distinguishing parent even if
    // both files live under the same deeply nested source directory.
    static string CompactPath(string path,string other,int limit)
    {
        if(path.Length<=limit)return path;
        var a=path.AsSpan();var b=other.AsSpan();
        int last=path.Length,depth=0;
        while(!a.IsEmpty&&!b.IsEmpty)
        {
            int i=a.LastIndexOfAny('\\','/'),j=b.LastIndexOfAny('\\','/');
            if(!a[(i+1)..].SequenceEqual(b[(j+1)..]))break;
            if(i<0||j<0)break;
            if(depth==0)last=i;
            depth++;a=a[..i];b=b[..j];
        }
        if(depth>0&&!a.SequenceEqual(b))
        {
            var folder=a[(a.LastIndexOfAny('\\','/')+1)..];
            var peer=b[(b.LastIndexOfAny('\\','/')+1)..];
            int first=a.Length-folder.Length;
            if(path.Length-first+2<=limit)return @"…\"+path[first..];
            string suffix=(depth>1?@"\…":"")+path[last..];
            int available=limit-suffix.Length-1;
            if(available>=3)
            {
                if(folder.Length<=available&&a.Length+suffix.Length<=limit)return a.ToString()+suffix;
                if(folder.Length<=available&&depth>1&&path.Length-last+folder.Length+5<=limit)
                    return @"…\"+folder.ToString()+suffix;
                int diff=folder.CommonPrefixLength(peer);
                int start=Math.Clamp(diff-available/2,0,Math.Max(0,folder.Length-available));
                int length=Math.Min(available,folder.Length-start);
                if(start>0&&char.IsLowSurrogate(folder[start])){start--;length++;}
                if(length>0&&char.IsHighSurrogate(folder[start+length-1]))length--;
                return "…"+folder.Slice(start,length).ToString()+suffix;
            }
        }
        int keep=3,startAt=path.Length-limit+keep+1;
        int sep=path.IndexOf('\\',startAt);
        if(sep>=startAt&&sep-startAt<=6)startAt=sep;
        if(char.IsHighSurrogate(path[keep-1]))keep--;
        if(char.IsLowSurrogate(path[startAt]))startAt++;
        return path[..keep]+"…"+path[startAt..];
    }
    void PathBox(TextBox box,Grid frame,TextBlock tail)
    {
        frame.Background=A.Input;
        tail.Foreground=A.Text;
        var other=box==LeftPath?RightPath:LeftPath;
        void Redraw()
        {
            bool focused=box.FocusState!=FocusState.Unfocused;
            bool preview=!focused&&box.Text.Length>0;
            frame.BorderBrush=focused?A.Accent:A.Border;
            box.Opacity=preview?0:1;
            tail.Visibility=Visible(preview);
            if(preview)tail.Text=CompactPath(box.Text,other.Text,Math.Max(16,(int)((box.ActualWidth-9)/7.6)));
            ToolTipService.SetToolTip(frame,box.Text);
        }
        box.GotFocus+=(_,_)=>Redraw();box.LostFocus+=(_,_)=>Redraw();
        box.SizeChanged+=(_,_)=>Redraw();box.TextChanged+=(_,_)=>Redraw();Redraw();
        other.TextChanged+=(_,_)=>Redraw();
    }
    public void RefreshTheme()
    {
        LeftLabel.Foreground=RightLabel.Foreground=Busy.Foreground=A.Accent;
        Search.Background=LeftInput.Background=RightInput.Background=A.Input;
        Open.Background=A.Accent;Open.Foreground=A.AccentText;
        HideBuild.Resources["CheckBoxCheckBackgroundFillChecked"]=A.Accent;
        LeftPath.Foreground=RightPath.Foreground=LeftInput.Foreground=RightInput.Foreground=A.Text;
        Surface.BorderBrush=Inspector.BorderBrush=LineInfo.BorderBrush=FileHeader.BorderBrush=Divider.Background=A.Border;
        Surface.Background=Entries.Background=Lines.Background=A.Paper;
        FolderHeader.Background=Inspector.Background=FileHeader.Background=LineInfo.Background=Ruler.Background=A.Header;
        InfoL.Foreground=InfoR.Foreground=ChangeInfo.Foreground=Details.Foreground=Hint.Foreground=FolderEmpty.Foreground=A.Detail;
        Alert.Background=Mix(A.Paper,A.Error,.09); ErrorText.Foreground=A.Error;
        Status.Foreground=A.Text;
        RefreshPaint();
        RefreshEngineering();
        if(InBatch)RenderBatch();
        RefreshImages();
        RefreshSyncTheme();
        RefreshThreeTheme();
        RefreshMerge();
        if(IsFolder) RenderFolder();
        if(_page==Page.File&&_comparison!=null&&!EditingText){RenderText();Jump(_hunk);}
    }

    void Display(Page page)
    {
        _page=page;
        PageControls.Visibility=Visibility.Collapsed;
        _changing=true;
        _debounce.Stop();
        Alert.Visibility=Visibility.Collapsed;
        bool folder=IsFolder,file=page==Page.File,input=page==Page.Input;
        HomeScroll.Visibility=Welcome.Visibility=Visible(page==Page.Home); Editing.Visibility=Visible(input);
        DirectoryPanel.Visibility=Visible(folder);FilePanel.Visibility=Visible(file&&!InEngineering&&!InImages);
        SyncPanel.Visibility=Visible(InSync);
        BatchPanel.Visibility=BatchModePicker.Visibility=BatchAdd.Visibility=Visible(InBatch);
        ThreePanel.Visibility=Visible(InThree);
        Paths.Visibility=RefreshButton.Visibility=Visible(!InThree);
        CommandBar.Margin=InThree?new(12,10,14,10):new(12,6,12,6);
        PreviewSync.Visibility=Visible(folder);
        EngineeringPanel.Visibility=Visible(InEngineering);
        PicturePanel.Visibility=Visible(InImages);
        ToolsButton.Visibility=Visible((file||folder)&&!_paste);
        ModeButton.Visibility=Visible(file&&!_paste&&_left!=null&&_right!=null);
        ModeButton.Content=ModeName(_mode);
        ExportButton.Visibility=Visible(file||folder);
        LeftPath.IsReadOnly=RightPath.IsReadOnly=_paste;
        PickLeft.Visibility=PickRight.Visibility=Visible(!_paste&&!InSync);
        LeftPath.Text=_paste?"左侧文本":file?_left??"此侧不存在":_rootL;
        RightPath.Text=_paste?"右侧文本":file?_right??"此侧不存在":_rootR;
        foreach(var box in new[]{LeftPath,RightPath})
        {
            ToolTipService.SetToolTip(box,box.Text);
            box.Select(box.Text.Length,0);
        }
        Search.Visibility=Visible(folder);Search.Text=folder?_filterText:"";
        Search.PlaceholderText=folder?"筛选路径":"查找文本";
        HideBuild.Visibility=Visible(folder);
        Actions.Children.Clear();Nav.Children.Clear();
        Actions.IsHitTestVisible=Nav.IsHitTestVisible=true;
        Actions.Opacity=Nav.Opacity=1;
        RefreshButton.IsEnabled=page!=Page.Input;
        if(page==Page.Home)
        {
            Actions.Children.Add(Ui.Button("开始比较","\uE768",RunPaths,"开始比较 (Enter)"));
            Nav.Children.Add(Ui.Button("Git 冲突","\uE8AD",ChooseRepo,"从 Git 索引读取冲突版本"));
            Nav.Children.Add(Ui.Button("资源管理器右键菜单","\uE8B7",async ()=>await _window.ShowExplorerAsync()));
            Status.Text="选择两个文件、两个目录，或直接粘贴两段文本";
        }
        else if(InBatch)RenderBatch();
        else if(input)
        {
            Actions.Children.Add(Ui.Button("返回","\uE72B",Home));
            var compare=Ui.Button("比较文本","\uE8AB",CompareInput,"比较文本 (Ctrl+Enter)");
            compare.Background=A.Selection;Actions.Children.Add(compare);
            Status.Text="按 Ctrl+Enter 开始比较。比较后可编辑、合并或另存为新文件";
        }
        else if(file) FileActions();
        _changing=false;
        RefreshMerge();
        _window.RenderTabs();
    }

    public void FocusView()
    {
        DispatcherQueue.TryEnqueue(()=>{
            if(_closed||Visibility!=Visibility.Visible)return;
            if(InSync){SyncRows.Focus(FocusState.Programmatic);return;}
            if(InBatch){LeftPath.Focus(FocusState.Programmatic);return;}
            if(InThree){(_manualThree?(Control)ResultText:ThreeLines).Focus(FocusState.Programmatic);return;}
            Control c=_page switch {Page.Folders=>Entries,Page.File when InImages=>ModeButton,Page.File when InEngineering=>EngineeringRows,Page.File when EditingText=>ActiveEditor,Page.File=>Lines,Page.Input=>LeftInput,_=>LeftPath};
            if(c==Lines&&_merge!=null&&HasSelectedBlock)
            {
                int index=Array.BinarySearch(_shown,_comparison!.Hunks[_hunk])-_lineStart;
                if(index>=0&&Lines.ContainerFromIndex(index) is ListViewItem block)c=block;
            }
            if(IsFolder&&Entries.SelectedItem!=null&&Entries.ContainerFromItem(Entries.SelectedItem) is ListViewItem item)
                item.Focus(FocusState.Programmatic);
            else if(!c.Focus(FocusState.Programmatic))
            {
                if(IsFolder)Open.Focus(FocusState.Programmatic);
                else if(InEngineering)ModeButton.Focus(FocusState.Programmatic);
                else if(_merge!=null)_editL.Focus(FocusState.Programmatic);
            }
        });
    }

    void Home()
    {
        Abort();_paste=false;_rootL=_rootR="";ClearData();
        Display(Page.Home); LoadRecent();FocusView();
    }
    void Edit()
    {
        Abort();_paste=true;Display(Page.Input);FocusView();
    }
    void CompareInput()
    {
        if(_page==Page.Input)
        {
            if(_entryLeft!=null&&EditorText(LeftInput.Text)!=EditorText(_entryLeft))_entryLeft=null;
            if(_entryRight!=null&&EditorText(RightInput.Text)!=EditorText(_entryRight))_entryRight=null;
        }
        _paste=true;_left=_right=null;ResetEngineering();
        _textOptions=_rules.Apply(new());ShowComparison();
    }

    void AlertUser(string message)
    {
        ErrorText.Text=message;ToolTipService.SetToolTip(ErrorText,message);
        Alert.Visibility=Visibility.Visible;
    }
    void Abort()
    {
        _work?.Cancel();_work=null;SetBusy(false);
    }
    void SetBusy(bool on)
    {
        if(!on)_changingText=false;
        Busy.IsActive=on;Busy.Visibility=Cancel.Visibility=Visible(on);
        RefreshMerge();
        if(InBatch)UpdateBatchButtons();
    }
    public void Stop()
    {
        _closed=true;_debounce.Stop();Abort();ClearImages(reset:true);ClearMerge();
    }
    async void Run(Func<CancellationToken,Task> run)
    {
        if(_closed||IsSaving)return;
        Abort();
        using var job=new CancellationTokenSource();
        _work=job;
        Alert.Visibility=Visibility.Collapsed;
        SetBusy(true);
        try { await run(job.Token); }
        catch(OperationCanceledException) when(job.IsCancellationRequested)
        { if(_work==job){if(_merge!=null)RenderStatus();else Status.Text="已停止，可按 F5 重试";} }
        catch(Exception ex)
        {
            if(_work==job){if(_merge!=null)RenderStatus();else Status.Text="比较未完成";AlertUser(ex.Message);}
            if(ex is not (IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException))App.Log(ex);
        }
        finally { if(_work==job){_work=null;SetBusy(false);} }
    }

    MenuFlyout PickerMenu(bool left)
    {
        var menu=new MenuFlyout();
        foreach(bool folder in new[]{false,true})
        {
            var m=new MenuFlyoutItem { Text=folder?"选择文件夹…":"选择文件…", Icon=Icon(folder?"\uE8B7":"\uE8A5") };
            m.Click+=(_,_)=>Pick(left,folder,false);
            menu.Items.Add(m);
        }
        return menu;
    }

    async void Pick(bool left,bool folder,bool both)
    {
        try
        {
            if(folder)
            {
                var dir=await new FolderPicker(_window.AppWindow.Id).PickSingleFolderAsync();
                if(dir==null)return;
                if(both)
                {
                    LeftPath.Text=dir.Path;
                    var other=await new FolderPicker(_window.AppWindow.Id).PickSingleFolderAsync();
                    if(other!=null)LoadPaths(dir.Path,other.Path);
                }
                else Place(dir.Path,left);
            }
            else
            {
                var picker=new FileOpenPicker(_window.AppWindow.Id);
                picker.FileTypeFilter.Add("*");
                if(both)
                {
                    var multiple=await picker.PickMultipleFilesAsync();
                    if(multiple==null||multiple.Count==0)return;
                    if(multiple.Count>2){AlertUser("一次只能选择两个文件。");return;}
                    if(multiple.Count==2)LoadPaths(multiple[0].Path,multiple[1].Path);
                    else Place(multiple[0].Path,true);
                }
                else if(await picker.PickSingleFileAsync() is {} file)Place(file.Path,left);
            }
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
    async void DropItems(object sender,DragEventArgs e)
    {
        if(InThree||_window.MergeTool)return;
        if(!e.DataView.Contains(StandardDataFormats.StorageItems))return;
        e.Handled=true;
        var defer=e.GetDeferral();
        try
        {
            bool left=e.GetPosition(Shell).X<ActualWidth/2;
            var items=await e.DataView.GetStorageItemsAsync();
            if(InBatch)
            {
                if(Working)return;
                if(items.Count==1&&items[0].Path.EndsWith(".json",StringComparison.OrdinalIgnoreCase))ImportJobs(items[0].Path);
                else if(items.Count==2)LoadPaths(items[0].Path,items[1].Path);
                else if(items.Count==1)Place(items[0].Path,left);
                else AlertUser("每次请拖入一对文件或目录，或导入一个 JSON 任务清单。");
            }
            else if(items.Count==1&&_page==Page.Home&&items[0].Path.EndsWith(".fluentdiff",StringComparison.OrdinalIgnoreCase))
                await _window.ImportSessionAsync(items[0].Path);
            else if(items.Count==3&&_page==Page.Home)ChooseThree(items[0].Path,items[1].Path,items[2].Path);
            else if(items.Count==2)LoadPaths(items[0].Path,items[1].Path);
            else if(items.Count==1)Place(items[0].Path,left);
            else AlertUser("请拖入一项或两项，也可在首页拖入三个文件。");
        }
        catch(Exception ex){AlertUser(ex.Message);}
        finally{defer.Complete();}
    }
    void Place(string p,bool left)
    {
        if(BlockReplacement())return;
        if(_paste)Home();
        (left?LeftPath:RightPath).Text=p;
        if(LeftPath.Text.Length>0&&RightPath.Text.Length>0)RunPaths();
        else (left?RightPath:LeftPath).Focus(FocusState.Programmatic);
    }
    public void LoadPaths(string left,string right)
    {
        if(BlockReplacement())return;
        if(_paste)Home();
        LeftPath.Text=left;RightPath.Text=right;
        if(left.Length>0&&right.Length>0)RunPaths();
    }
    public void OpenSample()
    {
        var root=Path.Join(AppContext.BaseDirectory,"Samples");
        LoadPaths(Path.Join(root,"Sensor_v1.8"),Path.Join(root,"Sensor_v1.9"));
    }
    void ClearData()
    {
        _entryTitle=_entryLeft=_entryRight=null;
        ClearThree();
        ClearSync();
        ClearMerge();_rescan=false;
        ResetEngineering();
        _folders=null;_comparison=null;_filterText="";_folderFilter=0;_folds.Clear();_restoreTop=null;
        _sortColumn=-1;_descending=false;_folderStart=0;_restoreTop=null;
        Entries.ItemsSource=null;Lines.ItemsSource=null;_visible=[];_shown=[];_blockEnds=[];
        Ruler.Children.Clear();_activeTick=null;
        _textOptions=_rules.Apply(new());_only=false;_fromFolder=false;
    }
    void RunPaths()=>RunPaths(null);
    void RunPaths(CompareTab? restore)
    {
        if(InBatch){AddJob();return;}
        if(BlockReplacement())return;
        Run(async token=>{
            var input=(LeftPath.Text,RightPath.Text);
            var a=CleanPath(LeftPath.Text);var b=CleanPath(RightPath.Text);
            Status.Text="正在检查路径…";
            bool directory=await Task.Run(()=>{
                var d1=File.GetAttributes(a).HasFlag(FileAttributes.Directory);
                var d2=File.GetAttributes(b).HasFlag(FileAttributes.Directory);
                if(d1!=d2)throw new ArgumentException("请选择两个文件或两个文件夹。");
                return d1;
            },token);
            token.ThrowIfCancellationRequested();
            if(input!=(LeftPath.Text,RightPath.Text)){Status.Text="路径已修改，请按 Enter 重新比较";return;}
            if(restore!=null&&directory!=(restore.Kind=="Folders"))throw new IOException("路径类型已变化，请手动核对。");
            _paste=false;ClearData();_rootL=a;_rootR=b;
            if(restore!=null)RestoreSettings(restore);
            else Remember(a,b);
            if(directory)
            {
                await Scan(token,restore);
                if(a==_syncSampleLeft&&_folders is {Cancelled:false}&&!token.IsCancellationRequested&&_launchSyncSample)
                {
                    _launchSyncSample=false;
                    await BuildSyncPreview(SyncMode.TwoWay,_visible.Select(x=>x.Id).ToHashSet(),null,token);
                }
            }
            else{_left=a;_right=b;await LoadComparison(token,true);if(restore!=null&&!token.IsCancellationRequested)RestorePosition(restore);}
        });
    }
    async void RefreshCurrent()
    {
        if(InBatch){RunBatch();return;}
        if(InSync){RebuildSync();return;}
        if(_changingText||EditingText||!await CanLeaveAsync())return;
        if(Dirty)ClearMerge();
        if(_page==Page.File && (_paste || (LeftPath.Text==(_left??"此侧不存在")&&RightPath.Text==(_right??"此侧不存在"))))ShowComparison();
        else if(IsFolder&&LeftPath.Text==_rootL&&RightPath.Text==_rootR)RunPaths(FolderState());
        else if(_page==Page.Input)CompareInput();
        else RunPaths();
    }
    void Swap()
    {
        if(InSync||_work!=null||EditingText||IsSaving)return;
        if(_merge!=null){Recompare(m=>m.Swap(),swap:true);return;}
        if(_paste)SwapPasteInputs();
        if(_page==Page.File)
        {
            (_left,_right)=(_right,_left);
            (_leftBase,_rightBase)=(_rightBase,_leftBase);
            _textOptions=_textOptions with{ LeftEncoding=_textOptions.RightEncoding,RightEncoding=_textOptions.LeftEncoding };
            ShowComparison();
        }
        else if(!_paste)
        {
            bool paired=IsFolder&&_folders!=null&&LeftPath.Text==_rootL&&RightPath.Text==_rootR;
            (LeftPath.Text,RightPath.Text)=(RightPath.Text,LeftPath.Text);
            if(paired)ReverseFolders();
            else if(IsFolder)RunPaths();
        }
    }

    public bool HandleKey(VirtualKey key,bool ctrl,bool shift,bool alt)
    {
        var focus=FocusManager.GetFocusedElement(XamlRoot) as TextBox;
        if(InBatch)return HandleBatchKey(key,ctrl,shift,focus);
        if(InSync)return HandleSyncKey(key,ctrl,alt);
        if(IsSaving)return true;
        if(InThree)return HandleThreeKey(key,ctrl,alt);
        if(_window.MergeTool)return true;
        if(IsFolder&&ctrl&&!shift&&key==VirtualKey.S){PreviewFiles();return true;}
        if(_merge!=null&&HandleMergeKey(key,ctrl,shift,alt,focus))return true;
        if(EditingText)return false;
        if(ctrl&&shift&&key==VirtualKey.S)Swap();
        else if(ctrl&&key is VirtualKey.PageUp or VirtualKey.PageDown)TurnPage(key==VirtualKey.PageUp?-1:1);
        else if(key==VirtualKey.F6)
        {
            if(_page==Page.Input)(focus==LeftInput?RightInput:LeftInput).Focus(FocusState.Programmatic);
            else (focus==LeftPath?RightPath:LeftPath).Focus(FocusState.Programmatic);
        }
        else if(ctrl&&key==VirtualKey.Enter&&IsFolder&&Entries.SelectedItem is FolderRow {IsDirectory:false,LeftPath:{} l,RightPath:{} r}&&Open.IsEnabled)
            _window.OpenPair(l,r,_rules);
        else if(ctrl&&key==VirtualKey.Enter&&_page==Page.Input)CompareInput();
        else if(key==VirtualKey.F5)RefreshCurrent();
        else if(ctrl&&key==VirtualKey.T&&ToolsButton.IsEnabled&&ToolsButton.Visibility==Visibility.Visible)ToolsButton.Flyout.ShowAt(ToolsButton);
        else if(InImages&&ctrl&&key==VirtualKey.Number0)FitImage();
        else if(InImages&&ctrl&&key==VirtualKey.Number1)ActualImage();
        else if(InImages&&ctrl&&(key==VirtualKey.Add||(int)key==187))ZoomImage(1.25);
        else if(InImages&&ctrl&&(key==VirtualKey.Subtract||(int)key==189))ZoomImage(0.8);
        else if(ctrl&&key==VirtualKey.E&&ExportButton.IsEnabled&&ExportButton.Visibility==Visibility.Visible)ExportButton.Flyout.ShowAt(ExportButton);
        else if(ctrl&&key==VirtualKey.F&&(_page==Page.File&&!InImages||IsFolder))FocusSearch();
        else if(key==VirtualKey.Escape)
        {
            if(InEngineering&&Search.Text.Length>0){Search.Text="";FocusView();}
            else if(_page==Page.File&&!InEngineering&&Search.Visibility==Visibility.Visible){Search.Text="";Search.Visibility=Visibility.Collapsed;FileActions();FocusView();}
            else if(IsFolder&&Search.Text.Length>0){Search.Text="";FocusView();}
            else if(_work!=null)_work.Cancel();
            else if(_page==Page.File)Back();
            else if(_page==Page.Input)Home();
            else return false;
        }
        else if(key==VirtualKey.Enter&&(focus==LeftPath||focus==RightPath)&&!_paste)RunPaths();
        else if(key==VirtualKey.Enter&&InEngineering&&(focus==_offsetL||focus==_offsetR))ApplyOffsets();
        else if(key==VirtualKey.Enter&&InEngineering&&focus==Search)SearchEngineering();
        else if(key==VirtualKey.Enter&&_document!=null)return OpenFocusedItem();
        else if(key==VirtualKey.Enter&&focus==Search&&!IsFolder){bool pending=_debounce.IsEnabled;_debounce.Stop();FindNext(pending);}
        else if(key==VirtualKey.Enter&&IsFolder&&focus==Search){FlushFolderSearch();FocusView();}
        else if(key==VirtualKey.Enter&&IsFolder)OpenEntry();
        else if(ctrl&&key==VirtualKey.D&&_page==Page.File)ToggleOnly();
        else if(_page is Page.File or Page.Folders)
        {
            int dir=key switch {
                VirtualKey.F7=>-1,VirtualKey.F8=>1,
                VirtualKey.Up when alt=>-1,VirtualKey.Down when alt=>1,
                VirtualKey.Home when alt=>-2,VirtualKey.End when alt=>2,_=>0};
            if(dir==0)return false;
            if(IsFolder)StepFolder(dir);else if(InImages)StepImage(dir);else if(InEngineering)StepEngineering(dir);else StepText(dir);
        }
        else return false;
        return true;
    }
    void FocusSearch()
    {
        Search.Visibility=Visibility.Visible;
        if(_page==Page.File&&!InEngineering)FileActions();
        Search.Focus(FocusState.Programmatic);Search.SelectAll();
    }
    // Recent locations are opt-in. Never persist pasted text.
    static readonly string HistoryFile=Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FluentDiff","recent.json");
    static readonly List<string[]> Recent=[];
    static bool _remember,_loaded;
    void LoadRecent()
    {
        if(!_loaded)
        {
            _loaded=true;
            try{
                if(File.Exists(HistoryFile)){
                    var saved=System.Text.Json.JsonSerializer.Deserialize<string[][]>(File.ReadAllText(HistoryFile));
                    Recent.AddRange((saved??[]).Where(x=>x is [not null,not null]).Take(8));_remember=true;
                }
            }catch(Exception ex){App.Log(ex);}
        }
        Recents.Children.Clear();
        var line=new StackPanel { Orientation=Orientation.Horizontal,Spacing=12,HorizontalAlignment=HorizontalAlignment.Center };
        var check=new CheckBox { Content="记住最近比较的路径", IsChecked=_remember,FontSize=13 };
        check.Click+=(_,_)=>{_remember=check.IsChecked==true;if(!_remember)Recent.Clear();SaveRecent();LoadRecent();};
        line.Children.Add(check);
        if(Recent.Count>0)line.Children.Add(Ui.Button("清空","",()=>{Recent.Clear();SaveRecent();LoadRecent();}));
        Recents.Children.Add(line);
        foreach(var pair in Recent.Take(3))
        {
            var b=Ui.Button(NameOf(pair[0])+"   ↔   "+NameOf(pair[1]),"\uE81C",()=>LoadPaths(pair[0],pair[1]),string.Join("\n",pair));
            b.MaxWidth=530;Recents.Children.Add(b);
        }
    }
    void SaveRecent()
    {
        try{
            if(!_remember){File.Delete(HistoryFile);return;}
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile)!);
            File.WriteAllText(HistoryFile,System.Text.Json.JsonSerializer.Serialize(Recent));
        }catch(Exception ex){AlertUser(ex.Message);}
    }
    void Remember(string l,string r)
    {
        if(!_remember||l==_syncSampleLeft||_sampleCopies==Path.GetDirectoryName(l)||Environment.GetEnvironmentVariable("FLUENTDIFF_DISABLE_RECENT")=="1")return;
        Recent.RemoveAll(x=>x[0]==l&&x[1]==r);Recent.Insert(0,[l,r]);
        if(Recent.Count>8)Recent.RemoveRange(8,Recent.Count-8);
        SaveRecent();
    }
}
