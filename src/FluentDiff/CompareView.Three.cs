using Microsoft.UI.Xaml.Automation;
using Windows.System;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    sealed record ThreeRow(int Block,int Offset,string? Local,string? Base,string? Remote);
    ThreeRow[] _rowsThree=[];
    int[] _startsThree=[],_changesThree=[];
    int _currentThree,_pageThree,_conflicts;
    bool _manualThree,_wholeThree;
    Button _saveThree=null!,_stageThree=null!,_backThree=null!,_undoThree=null!,_redoThree=null!;
    TextBlock _threeBadge=null!;
    Border? _badgeHost;
    bool FreeThree=>InThree&&_three!=null&&!IsSaving&&!_manualThree&&!_staged;

    static ThreeRow[] AlignThree(ThreeWayMerge merge,out int[] starts,CancellationToken token)
    {
        var rows=new List<ThreeRow>();
        starts=new int[merge.Blocks.Count];
        static string[] Split(string text)
        {
            if(text.Length==0)return [];
            var plain=EditorText(text);
            return (plain.EndsWith('\n')?plain[..^1]:plain).Split('\n');
        }
        foreach(var block in merge.Blocks)
        {
            token.ThrowIfCancellationRequested();
            starts[block.Index]=rows.Count;
            var l=Split(block.Local);
            var b=block.Base==block.Local?l:Split(block.Base);
            var r=block.Remote==block.Local?l:Split(block.Remote);
            int count=Math.Max(1,Math.Max(b.Length,Math.Max(l.Length,r.Length)));
            for(int n=0;n<count;n++)
                rows.Add(new(block.Index,n,l.ElementAtOrDefault(n),b.ElementAtOrDefault(n),r.ElementAtOrDefault(n)));
        }
        return [..rows];
    }

    void RefreshThreeTheme()
    {
        if(!InThree||_three==null)return;
        ThreeHeader.BorderBrush=ThreeHeader.Background=ResultBar.BorderBrush=A.Border;
        ThreeLines.Background=ResultText.Background=A.Paper;
        ResultBar.Background=A.Header;
        ResultText.Foreground=ResultTitle.Foreground=A.Text;
        ThreeHeader.Children.Clear();
        for(int i=0;i<3;i++)
        {
            var ink=SideInk(i);
            var head=ThreeHeader.At(Columns(-1,0),i);
            head.Background=A.Header;
            head.Padding=new(14,0,14,0);
            head.ColumnSpacing=12;
            var tag=head.At(new Border{Background=Mix(A.Header,ink,.12),CornerRadius=new(4),Padding=new(8,3,8,3),
                VerticalAlignment=VerticalAlignment.Center},0);
            tag.Child=StrongLabel(i==0?"本地":i==1?"基准":"传入",12,ink);
            head.At(Label(Path.IsPathFullyQualified(_threeNames[i])?Path.GetFileName(_threeNames[i]):_threeNames[i],13),1);
            ToolTipService.SetToolTip(head,_threeNames[i]);
        }
        _conflicts=_three.Blocks.Count(x=>x.Kind==ThreeKind.Conflict);
        bool compact=ActualWidth>0&&ActualWidth<900;
        Actions.Children.Clear();Nav.Children.Clear();
        _backThree=Ui.Button("","\uE72B",LeaveThree,_window.MergeTool?"取消合并":"返回 (Esc)");
        Actions.Children.Add(_backThree);
        if(!compact)Actions.Children.Add(StrongLabel(_gitFile!=null||_window.MergeTool?"Git 合并":"三方合并",16));
        _threeBadge=Label("",13);
        _badgeHost=new Border{Child=_threeBadge,Padding=new(10,4,10,4),CornerRadius=new(5),Margin=new(8,0,6,0),VerticalAlignment=VerticalAlignment.Center};
        Actions.Children.Add(_badgeHost);
        foreach(var (step,glyph,tip) in new[]{(-1,"\uE70E","上一处冲突或差异 (F7)"),(1,"\uE70D","下一处冲突或差异 (F8)")})
            Actions.Children.Add(Ui.Button(compact?"":step<0?"上一处":"下一处",glyph,()=>MoveThree(step),tip));
        _undoThree=Ui.Button("","\uE7A7",()=>HistoryThree(false),"撤销");
        _redoThree=Ui.Button("","\uE7A6",()=>HistoryThree(true),"重做");
        Nav.Children.Add(_undoThree);Nav.Children.Add(_redoThree);
        _stageThree=Ui.Button("暂存解决结果","\uE73E",StageThree,"核对工作区文件与 Git 索引后执行 git add");
        Nav.Children.Add(_stageThree);
        _saveThree=new Button{Content="保存结果",Style=(Style)Application.Current.Resources["AccentButtonStyle"],
            FontSize=13,Height=32,VerticalContentAlignment=VerticalAlignment.Center,Padding=new(18,0,18,0),Margin=new(8,0,0,0),Background=A.Accent,Foreground=A.AccentText};
        _saveThree.Click+=(_,_)=>SaveThree();
        Nav.Children.Add(_saveThree);
        RefreshThreeState();
        ShowThreePage(_startsThree[_currentThree],false);
        ShowResult();
    }

    void RefreshThreeState()
    {
        if(_three==null||_badgeHost==null)return;
        int left=_three.Unresolved;
        var ink=left>0?A.Modified:A.Added;
        _threeBadge.Text=left>0?$"待解决 {left} / {_conflicts}":"已全部合并";
        _threeBadge.Foreground=ink;
        _badgeHost.Background=Mix(A.Frame,ink,.11);
        string state=_staged?"已暂存":_manualThree?"编辑中":ThreeDirty?"未保存":_written?"已保存":left>0?"待处理":"可以保存";
        StateLabel.Text=IsSaving?"保存中":state;
        StateLabel.Foreground=StateIcon.Foreground=ThreeDirty?A.Accent:A.Detail;
        StateIcon.Glyph=_staged?"\uE73E":ThreeDirty?"\uE70F":"\uE8AB";
        _backThree.IsEnabled=!IsSaving;
        _undoThree.IsEnabled=FreeThree&&_three.CanUndo;
        _redoThree.IsEnabled=FreeThree&&_three.CanRedo;
        _stageThree.Visibility=Visible(_gitFile!=null&&!_staged);
        _stageThree.IsEnabled=FreeThree&&_written&&!_needsSave;
        _saveThree.IsEnabled=FreeThree&&left==0&&(!_written||_needsSave);
        ToolTipService.SetToolTip(_saveThree,left>0?"请先解决所有冲突":_window.MergeTool?"保存并退出 (Ctrl+S)":"保存合并结果 (Ctrl+S)");
        WholeResult.IsEnabled=!IsSaving&&!_manualThree;
        Decide.IsHitTestVisible=!IsSaving;
        ThreeLines.IsHitTestVisible=!IsSaving&&!_manualThree;
        string destination=_targetPath??"另存为新文件";
        Status.Text=$"{(_gitFile!=null||_window.MergeTool?"Git":"三方比较")}　自动合并 {_changesThree.Length-_conflicts}　已解决 {_conflicts-left}　待解决 {left}　·　{state}　{destination}";
        ToolTipService.SetToolTip(Status,Status.Text+(_target?.BackupPath is {} backup?"\n备份  "+backup:""));
    }

    static SolidColorBrush SideInk(int side)=>side==0?A.Added:side==1?A.Detail:A.Accent;
    void BindThreeLine(FrameworkElement sender,DataContextChangedEventArgs args)
    {
        if(args.NewValue is not ThreeRow row||_three==null)return;
        DrawThreeRow((Grid)sender,row);
    }
    void DrawThreeRow(Grid grid,ThreeRow row)
    {
        if(_three==null)return;
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        var block=_three.Blocks[row.Block];
        bool conflict=block.Kind==ThreeKind.Conflict,selected=block.Index==_currentThree&&block.Kind!=ThreeKind.Equal;
        bool pending=conflict&&_three.Choice(row.Block)==ThreeChoice.Auto;
        grid.Background=A.Border;grid.ColumnSpacing=1;
        for(int i=0;i<3;i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            var half=grid.At(Columns(ActualWidth<900?37:48,0),i);
            var (start,line)=i switch{0=>(block.LocalLine,row.Local),1=>(block.BaseLine,row.Base),_=>(block.RemoteLine,row.Remote)};
            bool changed=conflict||block.Kind==ThreeKind.Both||i==0&&block.Kind==ThreeKind.Local||i==2&&block.Kind==ThreeKind.Remote;
            var color=i==1&&conflict?A.Modified:SideInk(i);
            half.Background=changed?Mix(A.Paper,color,selected?.18:.095):line==null?A.Stripe:A.Paper;
            if(selected||pending)
                half.At(new Border{Background=selected?color:A.Modified,HorizontalAlignment=HorizontalAlignment.Left,Width=3},0);
            var number=half.At(Label(line==null?"":(start+row.Offset).ToString(),12,changed?color:A.Detail),0);
            number.FontFamily=_mono;number.HorizontalAlignment=HorizontalAlignment.Right;number.Margin=new(0,0,11,0);
            var text=half.At(Label(line==null?"":line[..Math.Min(500,line.Length)].Replace("\t","    "),14),1);
            text.FontFamily=_mono;text.Margin=new(2,0,9,0);text.TextWrapping=TextWrapping.Wrap;text.TextTrimming=TextTrimming.None;
            if(line!=null&&line.Length>500)
            {
                text.Text=line[..500]+"…";
                ToolTipService.SetToolTip(text,"长行已截断，点击后可在下方查看整个区块。");
            }
        }
    }

    void TurnThreePage(int direction)
    {
        int start=_pageThree+direction*PageSize;
        if(start>=0&&start<_rowsThree.Length&&!_manualThree)ShowThreePage(start,true);
    }
    void ShowThreePage(int row,bool leading)
    {
        _pageThree=row/PageSize*PageSize;
        ThreeLines.ItemsSource=_rowsThree[_pageThree..Math.Min(_rowsThree.Length,_pageThree+PageSize)];
        PageLabel(_pageThree,_rowsThree.Length);
        int top=Math.Max(_pageThree,row-(leading?0:6));
        ThreeLines.ScrollIntoView(_rowsThree[top],ScrollIntoViewAlignment.Leading);
    }
    void SelectThree(int index,bool jump=true)
    {
        if(_three==null||_manualThree||IsSaving)return;
        _currentThree=index;_wholeThree=false;
        if(jump)ShowThreePage(_startsThree[index],false);
        else RepaintThree();
        ShowResult();
    }
    void RepaintThree()
    {
        if(ThreeLines.ItemsSource is not ThreeRow[] items)return;
        foreach(var item in items)
            if(ThreeLines.ContainerFromItem(item) is ListViewItem { ContentTemplateRoot:Grid grid })
                DrawThreeRow(grid,item);
    }

    void MoveThree(int step)
    {
        if(_three==null||_manualThree||IsSaving)return;
        int[] targets=_three.Unresolved>0?_changesThree.Where(i=>_three.Blocks[i].Kind==ThreeKind.Conflict&&_three.Choice(i)==ThreeChoice.Auto).ToArray():_changesThree;
        if(targets.Length==0)return;
        int next=step>0?targets.FirstOrDefault(n=>n>_currentThree,targets[0]):targets.LastOrDefault(n=>n<_currentThree,targets[^1]);
        SelectThree(next);
    }

    void HistoryThree(bool redo)
    {
        if(!FreeThree||_three==null)return;
        if((redo?_three.RedoIndex:_three.UndoIndex) is not int index)return;
        if(redo)_three.Redo();else _three.Undo();
        _needsSave=true;
        SelectThree(index);
        RefreshThreeState();_window.RenderTabs();
    }

    void ShowResult()
    {
        if(_three==null)return;
        var block=_three.Blocks[_currentThree];
        var choice=_three.Choice(_currentThree);
        bool pending=block.Kind==ThreeKind.Conflict&&choice==ThreeChoice.Auto;
        bool compact=ActualWidth>0&&ActualWidth<900;
        ResultTitle.Text=_wholeThree?"完整预览":_manualThree?"手动编辑":"合并结果";
        ResultHint.Foreground=pending&&!_manualThree?A.Modified:A.Detail;
        ResultHint.Text=_manualThree?"Ctrl+Enter 应用":_wholeThree?(_three.Unresolved>0?"冲突标记仅供预览":"可直接保存"):
            choice switch{ThreeChoice.Local=>"采用本地",ThreeChoice.Base=>"采用基准",ThreeChoice.Remote=>"采用传入",
                ThreeChoice.Manual=>"已手动编辑",ThreeChoice.LocalThenRemote=>"本地 → 传入",ThreeChoice.RemoteThenLocal=>"传入 → 本地",
                _=>pending?$"冲突  ·  第 {block.BaseLine} 行":block.Kind==ThreeKind.Equal?"相同内容":"自动合并"};
        ResultHint.Visibility=Visible(!compact);
        Decide.Children.Clear();
        WholeResult.Content=_wholeThree?"返回区块":"完整预览";
        if(_manualThree)
        {
            Decide.Children.Add(Ui.Button("取消编辑","",CancelManual));
            Decide.Children.Add(Ui.Button("应用编辑","\uE73E",ApplyManual));
            return;
        }
        ResultText.IsReadOnly=true;
        if(!_wholeThree&&!_staged&&block.Kind!=ThreeKind.Equal)
        {
            foreach(var (type,title) in new[]{(ThreeChoice.Local,"采用本地"),(ThreeChoice.Base,"采用基准"),(ThreeChoice.Remote,"采用传入")})
            {
                var btn=Ui.Button(title,"",()=>ChooseBlock(type));
                if(choice==type)btn.Background=A.Selection;
                Decide.Children.Add(btn);
            }
            var both=new DropDownButton{Content="保留双方",FontSize=13,Height=32,VerticalContentAlignment=VerticalAlignment.Center,Padding=new(9,0,9,0)};
            var menu=new MenuFlyout();
            foreach(var (type,title) in new[]{(ThreeChoice.LocalThenRemote,"先本地，后传入"),(ThreeChoice.RemoteThenLocal,"先传入，后本地"),(ThreeChoice.Auto,"还原自动判断")})
            {
                var op=new MenuFlyoutItem{Text=title};
                op.Click+=(_,_)=>ChooseBlock(type);
                menu.Items.Add(op);
            }
            both.Flyout=menu;
            Decide.Children.Add(both);
            Decide.Children.Add(Ui.Button("手动编辑",compact?"":"\uE70F",StartManual));
        }
        try
        {
            string content=_wholeThree?_three.PreviewAll():_three.Preview(_currentThree);
            ResultText.Text=content.Length>1024*1024?content[..(1024*1024)]+"\n… 预览仅显示前 1 Mi 个字符":content;
            ResultText.PlaceholderText=pending?"待解决冲突":"此区块为空";
            ResultText.Select(0,0);
        }
        catch(InvalidDataException ex){ResultText.Text="";AlertUser(ex.Message);}
    }
    void ChooseBlock(ThreeChoice choice,string? text=null)
    {
        if(_three==null||_staged||IsSaving||_manualThree&&choice!=ThreeChoice.Manual)return;
        try
        {
            _three.Choose(_currentThree,choice,text);
            _manualThree=false;_needsSave=true;
            Alert.Visibility=Visibility.Collapsed;
            RepaintThree();ShowResult();RefreshThreeState();_window.RenderTabs();
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
    void StartManual()
    {
        if(!FreeThree||_three==null)return;
        var b=_three.Blocks[_currentThree];
        var text=b.Kind==ThreeKind.Conflict&&_three.Choice(b.Index)==ThreeChoice.Auto?b.Local:_three.Preview(b.Index);
        if(text.Length>1024*1024){AlertUser("该区块超出手动编辑上限，请选择完整版本。");return;}
        try
        {
            ResultText.Text=text;
            if(EditorText(ResultText.Text)!=EditorText(text))throw new InvalidDataException("无法完整载入此区块，请选择原始版本。");
        }
        catch(Exception ex){ShowResult();AlertUser(ex.Message);return;}
        _manualThree=true;ResultText.IsReadOnly=false;
        ShowResult();RefreshThreeState();_window.RenderTabs();
        ResultText.Focus(FocusState.Programmatic);
    }
    void ApplyManual()
    {
        if(!_manualThree||_three==null)return;
        var text=EditorText(ResultText.Text);
        if(text.Length>1024*1024){AlertUser("手动编辑的区块不能超过 1,048,576 个字符。");return;}
        if(text.Split('\n').Any(x=>x.StartsWith("<<<<<<<",StringComparison.Ordinal)||x.StartsWith(">>>>>>>",StringComparison.Ordinal)||x is "||||||| BASE" or "======="))
        {AlertUser("请先清除冲突标记，再应用编辑。");return;}
        ChooseBlock(ThreeChoice.Manual,text.Replace("\n",_three.PreferredEnding));
    }
    async void CancelManual()
    {
        if(!_manualThree)return;
        if(await _window.AskAsync("取消编辑？","将放弃当前区块未应用的文字。","放弃编辑")!=ContentDialogResult.Primary)return;
        _manualThree=false;ShowResult();RefreshThreeState();_window.RenderTabs();
    }
    async void LeaveThree()
    {
        if(!await CanLeaveAsync())return;
        if(_window.MergeTool)_window.FinishTool(false);
        else Home();
    }
    bool HandleThreeKey(VirtualKey key,bool ctrl,bool alt)
    {
        if(key==VirtualKey.Escape){if(_manualThree)CancelManual();else LeaveThree();}
        else if(ctrl&&key==VirtualKey.Enter&&_manualThree)ApplyManual();
        else if(_manualThree)return false;
        else if(key==VirtualKey.F7||alt&&key==VirtualKey.Up)MoveThree(-1);
        else if(key==VirtualKey.F8||alt&&key==VirtualKey.Down)MoveThree(1);
        else if(ctrl&&key is VirtualKey.PageUp or VirtualKey.PageDown)TurnPage(key==VirtualKey.PageUp?-1:1);
        else if(ctrl&&key==VirtualKey.S)SaveThree();
        else if(ctrl&&key is VirtualKey.Z or VirtualKey.Y)HistoryThree(key==VirtualKey.Y);
        else return false;
        return true;
    }
}
