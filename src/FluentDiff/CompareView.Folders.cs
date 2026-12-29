using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Text;
using static FluentDiff.Ui;
using FS=FluentDiff.Core.FolderStatus;
namespace FluentDiff;

public sealed partial class CompareView
{
    FolderResult? _folders;
    bool _fromFolder,_refreshing;
    int _folderFilter, _widthMode=-1;
    readonly HashSet<int> _folds=[];
    List<FolderRow> _visible=[];
    readonly int[] _counts=new int[7];
    readonly string[] _categories=["全部","不同","仅左","仅右","相同","异常","待核验"];
    static int Category(FS status)=>status switch {
        FS.Different=>1,FS.LeftOnly=>2,FS.RightOnly=>3,FS.Same=>4,FS.Error or FS.Skipped=>5,FS.Pending=>6,_=>0
    };
    void SetupFolders()
    {
        Entries.DoubleTapped+=(_,e)=>{ if(Ancestor<ListViewItem>(e.OriginalSource as DependencyObject)!=null)OpenEntry(); };
        Entries.SelectionChanged+=(_,e)=>{
            if(_refreshing)return;
            foreach(var obj in e.AddedItems.Concat(e.RemovedItems))
                if(Entries.ContainerFromItem(obj) is ListViewItem item && FindChild<Grid>(item, "PairRow") is {} g && obj is FolderRow row)
                    PaintFolder(g,row);
            ShowEntry();
        };
        Open.Click+=(_,_)=>OpenEntry();
    }
    static T? Ancestor<T>(DependencyObject? child) where T:DependencyObject
    {
        while(child!=null){if(child is T t)return t;child=VisualTreeHelper.GetParent(child);}
        return null;
    }
    static T? FindChild<T>(DependencyObject parent,string? name=null) where T:FrameworkElement
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var x=VisualTreeHelper.GetChild(parent,i);
            if(x is T t && (name==null||t.Name==name))return t;
            if(FindChild<T>(x,name) is {} found)return found;
        }
        return null;
    }
    CompareTab FolderState()=>new("Folders",_rootL,_rootR,_rules,HideBuild:HideBuild.IsChecked==true,
        Categories:_folderFilter,Search:IsFolder?Search.Text:_filterText,Sort:_sortColumn,Descending:_descending,
        Selected:(Entries.SelectedItem as FolderRow)?.RelativePath);

    // A rescan after an edit or sync must preserve the same scope. Numeric
    // row IDs are not stable if files were added or removed in the meantime.
    Task Scan(CancellationToken token)
    {
        _folds.Clear();
        return Scan(token,FolderState());
    }
    void FlushFolderSearch()
    {
        if(!IsFolder||_filterText==Search.Text)return;
        _debounce.Stop();_filterText=Search.Text;RenderFolder();
    }
    async Task Scan(CancellationToken token,CompareTab? restore)
    {
        Display(Page.Folders);
        FolderEmpty.Text="正在枚举目录…";FolderEmpty.Visibility=Visibility.Visible;
        Details.Text="";Open.IsEnabled=false;Status.Text="正在核验内容…";
        var seen=new List<FolderRow>();
        long last=Environment.TickCount64;
        var progress=new Progress<FolderBatch>(batch=>{
            if(_work?.Token!=token || token.IsCancellationRequested||!IsFolder)return;
            foreach(var row in batch.Rows)
            {
                if(row.Id==seen.Count)seen.Add(row);
                else if(row.Id<seen.Count)seen[row.Id]=row;
            }
            if(Environment.TickCount64-last<300)return;
            last=Environment.TickCount64;
            _folders=new(seen,[],false);RenderFolder();
            Status.Text=$"正在核验　已枚举 {batch.Scanned:N0} 项　已核验 {batch.Verified:N0} 个文件";
        });
        var result=await FolderComparer.CompareAsync(_rootL,_rootR,progress,token);
        if(_work?.Token!=token||_closed)return;
        _folders=result;
        HideBuild.IsChecked=restore?.HideBuild??(result.ProjectTypes.Count>0);
        RenderFolder();
        if(restore?.Selected is {} selected&&_visible.FindIndex(x=>x.RelativePath==selected) is int index&&index>=0)
        {
            FillFolderPage(index,_visible[index]);
            Entries.ScrollIntoView(_visible[index]);
        }
        FocusView();
    }
    static string Size(long? n)=>n switch{
        null=>"—", <1024=>$"{n} B", <1048576=>$"{n/1024d:0.#} KB", <1073741824=>$"{n/1048576d:0.#} MB",_=>$"{n/1073741824d:0.##} GB"
    };
    void ResizeColumns()
    {
        int mode=ActualWidth<795?0:ActualWidth<1010?1:2;
        Search.Width=mode==2?156:114;
        bool ascii=ActualWidth>=1150||ActualWidth is >=840 and <1010;
        if(ascii!=_ascii)
        {
            _ascii=ascii;
            if(_widthMode==mode&&_bytes!=null)RenderBytes();
            if(_widthMode==mode&&_large!=null)RenderLarge();
        }
        if(_widthMode==mode)return;
        _widthMode=mode;
        if(InBatch)RenderBatch();
        RefreshRulesButton();
        foreach(var button in CopyActions.Children.OfType<Button>())
            if(button.Content is StackPanel panel&&panel.Children.Last() is TextBlock title)
            {
                string full=AutomationProperties.GetName(button);
                title.Text=mode==2?full+"原文":full[2..];
            }
        if(!EditingText)
            foreach(var button in MergeActions.Children.OfType<Button>())
                if(button.Content is StackPanel panel&&panel.Children.Last() is TextBlock label)
                {
                    string name=AutomationProperties.GetName(button);
                    label.Text=mode==0&&name.StartsWith("全部到")?name[..^1]:name;
                }
        ExportCaption.Visibility=Visible(mode>=1);
        ToolsCaption.Visibility=Visible(mode==2);
        if(IsFolder&&_folders!=null)RenderFolder();
        if(InSync)RenderSync();
        if(InThree)RefreshThreeTheme();
        if(_page==Page.File){FileActions();ResizeEngineering();if(!EditingText&&_comparison!=null)UpdateBlock();}
    }

    // IDs arrive in DFS order. Propagate counts to parents in a single reverse pass.
    int[] _matches=[];
    double? _restoreTop;
    int _sortColumn=-1;
    bool _descending;
    // Sort siblings, never the flattened view: both sides and their children move together.
    IEnumerable<FolderRow> Ordered(IReadOnlyList<FolderRow> source,int[] parents)
    {
        if(_sortColumn<0)return source;
        var groups=new Dictionary<int,List<FolderRow>>();
        foreach(var r in source)
        {
            if(!groups.TryGetValue(parents[r.Id],out var siblings))groups[parents[r.Id]]=siblings=[];
            siblings.Add(r);
        }
        var output=new List<FolderRow>(source.Count);
        var pending=new Stack<int>();
        pending.Push(-1);
        while(pending.TryPop(out var id))
        {
            if(id>=0)output.Add(source[id]);
            if(!groups.TryGetValue(id,out var children))continue;
            children.Sort((a,b)=>{
                if(a.IsDirectory!=b.IsDirectory)return a.IsDirectory?-1:1;
                int cmp=_sortColumn switch{
                    1=>Nullable.Compare(a.LeftSize,b.LeftSize),
                    2=>Nullable.Compare(a.LeftTime,b.LeftTime),
                    4=>Nullable.Compare(a.RightSize,b.RightSize),
                    5=>Nullable.Compare(a.RightTime,b.RightTime),
                    _=>0};
                if(cmp==0)cmp=StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath,b.RelativePath);
                return _descending?-cmp:cmp;
            });
            for(int i=children.Count-1;i>=0;i--)pending.Push(children[i].Id);
        }
        return output;
    }
    Button SortHeader(string name,int column)
    {
        var b=Ui.Button(name+(_sortColumn==column?(_descending?"  ↓":"  ↑"):""),"",()=>{
            _descending=_sortColumn==column&&!_descending;
            _sortColumn=column;RenderFolder();
        },"按"+name+"排列两侧");
        b.HorizontalAlignment=column%3==0?HorizontalAlignment.Left:HorizontalAlignment.Right;
        b.Padding=new(10,0,12,0);
        return b;
    }
    void ReverseFolders()
    {
        if(_folders==null)return;
        (_rootL,_rootR)=(_rootR,_rootL);
        _folders=_folders with {Rows=_folders.Rows.Select(row=>row with {
            LeftPath=row.RightPath,RightPath=row.LeftPath,
            LeftTime=row.RightTime,RightTime=row.LeftTime,
            LeftSize=row.RightSize,RightSize=row.LeftSize,
            Status=row.Status switch{FS.LeftOnly=>FS.RightOnly,FS.RightOnly=>FS.LeftOnly,_=>row.Status}
        }).ToArray()};
        int left=1<<2,right=1<<3;
        _folderFilter=(_folderFilter&~(left|right))|((_folderFilter&left)<<1)|((_folderFilter&right)>>1);
        RenderFolder();_window.RenderTabs();
    }
    void RenderFolder()
    {
        if(!IsFolder||_folders==null)return;
        var source=_folders.Rows;
        var selected=(Entries.SelectedItem as FolderRow)?.Id;
        double top=_restoreTop??FindChild<ScrollViewer>(Entries)?.VerticalOffset??0;
        _restoreTop=null;
        _matches=new int[source.Count];
        Array.Clear(_counts);
        var included=new bool[source.Count];
        var parents=new int[source.Count];
        var stack=new List<int>();
        int hidden=0,problem=0,changes=0,total=0;
        bool remove=HideBuild.IsChecked==true;
        var query=_filterText.Trim().Replace('\\','/');
        for(int i=0;i<source.Count;i++)
        {
            var r=source[i];int cat=Category(r.Status);
            while(stack.Count>r.Depth)stack.RemoveAt(stack.Count-1);
            parents[i]=stack.Count>0?stack[^1]:-1;
            if(r.IsDirectory)stack.Add(i);
            if(cat==5)problem++;
            if(remove&&r.IsIntermediate||_pathFilter!=null&&!_pathFilter.Matches(r.RelativePath,r.IsDirectory))
            {
                if(!r.IsDirectory)hidden++;
                continue;
            }
            if(query.Length>0&&!r.RelativePath.Contains(query,StringComparison.OrdinalIgnoreCase))continue;
            if(!r.IsDirectory||cat==5)
            {
                _counts[0]++;if(cat!=0)_counts[cat]++;
            }
            if(_folderFilter!=0&&(_folderFilter&(1<<cat))==0)continue;
            if(remove&&r.IsDirectory&&r.Status==FS.Directory&&i+1<source.Count&&source[i+1].Depth>r.Depth&&query.Length==0)continue;
            included[i]=true;
            if(!r.IsDirectory){_matches[i]=1;total++;if(cat is 1 or 2 or 3)changes++;}
        }
        for(int i=source.Count-1;i>=0;i--)
        {
            if(!included[i]||parents[i]<0)continue;
            included[parents[i]]=true;_matches[parents[i]]+=_matches[i];
        }
        var next=new List<FolderRow>();
        int skip=int.MaxValue;
        foreach(var r in Ordered(source,parents))
        {
            if(r.Depth>skip||!included[r.Id])continue;
            skip=_folds.Contains(r.Id)?r.Depth:int.MaxValue;
            next.Add(r);
        }
        _visible=next;
        Actions.Children.Clear();
        for(int i=0;i<_categories.Length;i++)
        {
            int filter=i;
            bool active=i==0?_folderFilter==0:(_folderFilter&(1<<i))!=0;
            if(i==6&&_counts[i]==0&&!active)continue;
            var b=Ui.Button(_categories[i]+(_widthMode==0?"":$"  {_counts[i]:N0}"),"",()=>{
                bool ctrl=(Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)&Windows.UI.Core.CoreVirtualKeyStates.Down)!=0;
                _folderFilter=filter==0?0:ctrl?_folderFilter^(1<<filter):1<<filter;
                RenderFolder();
            },"按住 Ctrl 组合筛选");
            if(_widthMode<2)b.Padding=new(5,0,5,0);
            if(active)
            {
                b.Background=A.Selection;
                if(b.Content is StackPanel s&&s.Children[0] is TextBlock t){t.Foreground=A.Accent;t.FontWeight=FontWeights.SemiBold;}
            }
            Actions.Children.Add(b);
        }
        FolderHeader.Children.Clear();FolderHeader.Children.Add(FolderGrid(null));
        int current=selected==null?-1:next.FindIndex(r=>r.Id==selected);
        FillFolderPage(Math.Max(0,current),current<0?null:next[current]);
        if(top>0)DispatcherQueue.TryEnqueue(()=>{if(ReferenceEquals(_visible,next))FindChild<ScrollViewer>(Entries)?.ChangeView(null,top,null,true);});
        FolderEmpty.Text=_folders.Cancelled?"已停止，按 F5 重新核验":"没有匹配项";
        FolderEmpty.Visibility=Visible(next.Count==0);
        HideBuild.Visibility=Visible(_folders.ProjectTypes.Count>0||source.Any(x=>x.IsIntermediate));
        string projects=string.Join(" / ",_folders.ProjectTypes);
        Status.Text=(_folders.Cancelled?"已停止　":"")+(projects.Length>0?projects+"　":"")+
            $"{total:N0} 个文件　{changes:N0} 项差异"+(hidden>0?$"　隐藏 {hidden:N0} 个文件":"")+
            (problem>0?$"　全局异常或跳过 {problem:N0} 项":"")+(_counts[6]>0?$"　待核验 {_counts[6]:N0} 项":"");
        ToolTipService.SetToolTip(Status,Status.Text);
        ShowEntry();
    }

    void FillFolderPage(int index,FolderRow? selection)
    {
        _folderStart=index/PageSize*PageSize;
        var page=_visible.GetRange(_folderStart,Math.Min(PageSize,_visible.Count-_folderStart));
        _refreshing=true;
        Entries.ItemsSource=page;
        Entries.SelectedItem=selection??page.FirstOrDefault(x=>x.Status==FS.Different)
            ??page.FirstOrDefault(x=>!x.IsDirectory)??page.FirstOrDefault();
        _refreshing=false;
        PageLabel(_folderStart,_visible.Count);ShowEntry();
    }
    void OnFolderBind(FrameworkElement sender,DataContextChangedEventArgs e)
    {
        if(sender is not Grid host||e.NewValue is not FolderRow row)return;
        host.Children.Clear();
        var content=FolderGrid(row);
        content.Name="PairRow";
        host.Children.Add(content);
        PaintFolder(content,row);
    }
    void PaintFolder(Grid g,FolderRow r)
    {
        bool selected=(Entries.SelectedItem as FolderRow)?.Id==r.Id;
        g.Background=selected?A.Selection:(r.Id%2==0?A.Paper:A.Stripe);
        if(g.Children.Last() is Border indicator)indicator.Opacity=selected?1:0;
    }
    Grid FolderGrid(FolderRow? r)
    {
        bool narrow=_widthMode==0;
        var grid=Columns(0,narrow?76:100,0);
        grid.Height=r==null?32:A.RowHeight;
        for(int side=0;side<2;side++)
        {
            var half=grid.At(Columns(0,_widthMode>=1?80:1,_widthMode>=2?119:1),side*2);
            if(r==null)
            {
                half.At(SortHeader("名称",side*3),0);
                if(_widthMode>=1)half.At(SortHeader("大小",side*3+1),1);
                if(_widthMode>=2)half.At(SortHeader("修改日期",side*3+2),2);
                continue;
            }
            var path=side==0?r?.LeftPath:r?.RightPath;
            if(r!=null&&path==null){half.Background=A.Header;continue;}
            bool dir=r?.IsDirectory==true;
            double indent=13+Math.Min(7,r?.Depth??0)*16;
            var nameArea=half.At(Columns(-1,-1,0),0);
            nameArea.Margin=new(indent,0,6,0);
            if(r!=null)
            {
                if(dir&&r.Status is not(FS.Error or FS.Skipped))
                {
                    var caret=Ui.Button("",_folds.Contains(r.Id)?"\uE76C":"\uE70D",()=>ToggleFolder(r),"展开或折叠");
                    caret.Width=20;caret.Padding=new(0);caret.Height=Math.Min(28,A.RowHeight);
                    nameArea.At(caret,0);
                }
                var icon=nameArea.At(Icon(dir?"\uE8B7":r.Kind==FileKind.Project?"\uE943":r.Kind is FileKind.Firmware or FileKind.Map?"\uE950":"\uE8A5",16),1);
                icon.Margin=new(0,0,8,0);
                icon.Foreground=dir?A.Modified:r.Kind==FileKind.Firmware?A.Added:A.Accent;
            }
            var label=nameArea.At(Label(r==null?"名称":NameOf(path!),r==null?12.5:13.5,r==null?A.Detail:A.Text),2);
            if(dir)label.FontWeight=FontWeights.SemiBold;
            if(path!=null)ToolTipService.SetToolTip(label,path);
            void Meta(string s,int col){
                var t=half.At(Label(s,12.5,A.Detail),col);t.Margin=new(2,0,12,0);t.TextAlignment=TextAlignment.Right;
            }
            if(_widthMode>=1)Meta(r==null?"大小":dir?"":Size(side==0?r.LeftSize:r.RightSize),1);
            if(_widthMode>=2)Meta(r==null?"修改日期":dir?"":(side==0?r.LeftTime:r.RightTime)?.ToString("MM-dd  HH:mm")??"—",2);
        }
        (string title,SolidColorBrush color)=r?.Status switch {
            FS.Same=>("=  相同",A.Detail),FS.Different=>("≠  不同",A.Modified),
            FS.LeftOnly=>("−  仅左",A.Removed),FS.RightOnly=>("+  仅右",A.Added),
            FS.Error=>("!  异常",A.Error),FS.Skipped=>("跳过",A.Detail),
            FS.Pending=>("待核验",A.Detail),FS.Directory=>($"{(_matches.Length>r.Id?_matches[r.Id]:0)} 项",A.Detail),
            _=>("比较结果",A.Detail)};
        var mid=Label(title,12.5,color);mid.HorizontalAlignment=HorizontalAlignment.Center;
        grid.At(new Border { Child=mid,BorderBrush=A.Border,BorderThickness=new(1,0,1,0) },1);
        if(r!=null)
        {
            grid.At(new Border{Background=A.Accent,Width=3,Margin=new(3,6,0,6),HorizontalAlignment=HorizontalAlignment.Left,CornerRadius=new(2)},0);
            AutomationProperties.SetName(grid,r.RelativePath+" "+title);
            grid.PointerEntered+=(_,_)=>{if(!ReferenceEquals(Entries.SelectedItem,r))grid.Background=A.Hover;};
            grid.PointerExited+=(_,_)=>PaintFolder(grid,r);
        }
        return grid;
    }
    void ShowEntry()
    {
        var r=Entries.SelectedItem as FolderRow;
        UpdateFolderOperations(r);
        Open.IsEnabled=r!=null&&r.Status is not (FS.Error or FS.Skipped);
        Open.Content=r==null?"查看差异":r.IsDirectory?(_folds.Contains(r.Id)?"展开目录":"折叠目录"):r.Status==FS.Different?"查看差异":"查看文件";
        var note=r?.Detail??"";
        if(r?.Status==FS.Different&&r.LeftSize==r.RightSize&&r.LeftTime==r.RightTime)note="大小和修改时间相同，但内容不同";
        Details.Text=r==null?"":r.RelativePath.Replace('/','\\')+(note.Length==0?"":"　·　"+note);
        ToolTipService.SetToolTip(Details,Details.Text);
    }
    void ToggleFolder(FolderRow r)
    {
        if(!_folds.Add(r.Id))_folds.Remove(r.Id);
        Entries.SelectedItem=r;RenderFolder();
    }
    void OpenEntry()
    {
        if(Entries.SelectedItem is not FolderRow r||!Open.IsEnabled)return;
        if(r.IsDirectory){ToggleFolder(r);return;}
        if(_work!=null){AlertUser("目录正在核验，请等待完成或点「停止」保留结果。");return;}
        _restoreTop=FindChild<ScrollViewer>(Entries)?.VerticalOffset;
        _left=r.LeftPath;_right=r.RightPath;_fromFolder=true;_textOptions=_rules.Apply(new());_only=false;
        ResetEngineering();
        ShowComparison();
    }
    void StepFolder(int dir)
    {
        int i=dir switch{-2=>0,2=>_visible.Count-1,_=>_folderStart+Entries.SelectedIndex+dir};
        for(;i>=0&&i<_visible.Count;i+=Math.Sign(dir))
        {
            if(_visible[i].IsDirectory||Category(_visible[i].Status) is not(1 or 2 or 3))continue;
            if(i<_folderStart||i>=_folderStart+PageSize)FillFolderPage(i,_visible[i]);
            Entries.SelectedIndex=i-_folderStart;Entries.ScrollIntoView(_visible[i]);break;
        }
    }
}
