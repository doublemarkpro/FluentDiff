using Microsoft.UI.Xaml.Automation;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    static string ActionName(SyncAction action)=>action switch {
        SyncAction.CopyToLeft=>"复制到左侧", SyncAction.CopyToRight=>"复制到右侧",
        SyncAction.DeleteLeft=>"删除左侧",SyncAction.DeleteRight=>"删除右侧",
        SyncAction.Conflict=>"待处理冲突",_=>"跳过"
    };
    static string ModeTitle(SyncMode mode)=>mode switch {
        SyncMode.TwoWay=>"双向同步",SyncMode.LeftToRight=>"左到右",SyncMode.RightToLeft=>"右到左",_=>"手动选择"
    };
    static SolidColorBrush SyncColor(SyncAction action)=>action switch {
        SyncAction.CopyToRight=>A.Accent,SyncAction.CopyToLeft=>A.Added,SyncAction.Conflict=>A.Modified,
        SyncAction.DeleteLeft or SyncAction.DeleteRight=>A.Error,_=>A.Detail
    };
    static string SyncGlyph(SyncAction action)=>action switch {
        SyncAction.CopyToLeft=>"\uE72B",SyncAction.CopyToRight=>"\uE72A",SyncAction.Conflict=>"\uE7BA",
        SyncAction.DeleteLeft or SyncAction.DeleteRight=>"\uE74D",_=>"\uE711"
    };
    void RefreshSyncTheme()
    {
        SyncHeader.Background=SyncInspector.Background=A.Header;
        SyncHeader.BorderBrush=SyncInspector.BorderBrush=A.Border;
        SyncRows.Background=SyncOverview.Background=A.Paper;
        SyncTitle.Foreground=SyncDetails.Foreground=A.Text;
        SyncEmpty.Foreground=SyncScope.Foreground=A.Detail;
        if(InSync)RenderSync();
    }
    void RenderSync(bool initial=false)
    {
        if(!InSync||_review==null)return;
        bool done=_outcome!=null;
        bool small=_widthMode==0;
        int? selected=initial?_decisions.FirstOrDefault(x=>x.Action==SyncAction.Conflict)?.Row.Id:
            (SyncRows.SelectedItem as SyncEntry)?.Row.Id;
        if(done&&initial)selected=_outcome?.FailedId;
        Actions.Children.Clear();Nav.Children.Clear();SyncHeader.Children.Clear();
        Actions.Children.Add(Ui.Button("返回目录","\uE72B",ReturnToFolders));
        Actions.Children.Add(new Border{Background=A.Border,Width=1,Height=17,Margin=new(7,0,7,0)});
        _executeSync=_skipConflicts=null;
        SyncTitle.Text=done?"执行结果":"同步预览";
        if(!done)
        {
            foreach(var mode in Enum.GetValues<SyncMode>())
            {
                var glyph=mode switch {SyncMode.TwoWay=>"\uE895",SyncMode.LeftToRight=>"\uE72A",SyncMode.RightToLeft=>"\uE72B",_=>"\uE70F"};
                var b=Ui.Button(ModeTitle(mode),small?"":glyph,()=>ChangeMode(mode),"按此模式重新生成计划，重置手动选择");
                if(_review.Mode==mode)b.Background=A.Selection;
                Actions.Children.Add(b);
            }
            _skipConflicts=Ui.Button("跳过所有冲突","",SkipUnresolved);
            Nav.Children.Add(_skipConflicts);
            _executeSync=new Button{Content="执行同步",FontSize=13,Style=(Style)Application.Current.Resources["AccentButtonStyle"],
                Background=A.Accent,Foreground=A.AccentText,Height=32,VerticalContentAlignment=VerticalAlignment.Center,Padding=new(17,0,17,0),Margin=new(6,0,0,0)};
            AutomationProperties.SetName(_executeSync,"执行同步");
            ToolTipService.SetToolTip(_executeSync,"核对清单后确认执行 (Ctrl+Enter)");
            _executeSync.Click+=(_,_)=>ExecuteSync();
            Nav.Children.Add(_executeSync);
        }
        else
        {
            Actions.Children.Add(StrongLabel(ModeTitle(_review.Mode)));
            Nav.Children.Add(Ui.Button("重新预览","\uE72C",RebuildSync));
        }
        SyncHeader.Children.Add(SyncGrid(null));
        RefreshPlan(selected);
    }
    void RefreshPlan(int? selected=null,int? fallback=null)
    {
        if(!InSync||_review==null)return;
        var all=_decisions;
        int left=all.Count(x=>x.Action==SyncAction.CopyToLeft),right=all.Count(x=>x.Action==SyncAction.CopyToRight);
        int conflicts=all.Count(x=>x.Action==SyncAction.Conflict),deletes=all.Count(x=>x.Deleting);
        int changes=all.Count(x=>!x.Equal||x.Planned);
        bool done=_outcome!=null;
        SyncFilters.Children.Clear();
        void Filter(SyncFilter filter,string text,int count,SolidColorBrush ink)
        {
            var b=Ui.Button(text+"  "+count,"",()=>{
                if(_work!=null||IsSaving)return;
                _syncFilter=filter;_syncStart=0;RefreshPlan();
            });
            if(_widthMode==0)b.Padding=new(5,0,5,0);
            if(_syncFilter==filter)b.Background=A.Selection;
            if(b.Content is StackPanel p&&p.Children[0] is TextBlock t)t.Foreground=count>0?ink:A.Detail;
            SyncFilters.Children.Add(b);
        }
        Filter(SyncFilter.Changes,"变更",changes,A.Text);
        if(!done)Filter(SyncFilter.Conflicts,"冲突",conflicts,A.Modified);
        Filter(SyncFilter.ToLeft,"到左侧",left,A.Added);
        Filter(SyncFilter.ToRight,"到右侧",right,A.Accent);
        Filter(SyncFilter.Deletes,"删除",deletes,A.Error);
        Filter(SyncFilter.All,"全部",all.Length,A.Text);
        SyncScope.Visibility=Visible(_widthMode==2);
        SyncScope.Text=(all.Length==1?"选中项":_scope?.Count==_folders?.Rows.Count?"完整目录":"当前列表")+"　·　"+
            (done?"执行前快照":$"{all.Count(x=>x.Overwrites)} 项覆盖");
        _syncShown=all.Where(e=>_syncFilter switch {
            SyncFilter.Changes=>!e.Equal||e.Planned,SyncFilter.Conflicts=>e.Action==SyncAction.Conflict,
            SyncFilter.ToLeft=>e.Action==SyncAction.CopyToLeft,SyncFilter.ToRight=>e.Action==SyncAction.CopyToRight,
            SyncFilter.Deletes=>e.Deleting,_=>true
        }).ToArray();
        int pos=selected.HasValue?Array.FindIndex(_syncShown,x=>x.Row.Id==selected):-1;
        FillSync(pos<0?Math.Clamp(fallback??_syncStart,0,Math.Max(0,_syncShown.Length-1)):pos);
        if(_outcome is {} result)
        {
            string title=result.Cancelled?"已停止":result.Succeeded?"同步完成":"同步中止";
            int failedOperation=all.Any(e=>e.Planned&&e.Row.Id==result.FailedId)?1:0;
            Status.Text=$"{title}　成功 {result.Completed.Count}　失败 {(result.Error!=null?1:0)}　未执行 {Math.Max(0,left+right+deletes-result.Completed.Count-failedOperation)}"+
                (result.StateWarning==null?"":"　共同版本未记录，请手动核对下次预览");
        }
        else Status.Text=$"同步预览　复制 {left+right}　删除 {deletes}　冲突 {conflicts}　跳过 {all.Length-left-right-deletes-conflicts}"+
            (conflicts>0?"　请为每个冲突选择操作或跳过":"　确认执行前不会写入文件");
        ToolTipService.SetToolTip(Status,Status.Text);
        SyncAvailability();
    }
    void FillSync(int index)
    {
        _updatingRows=true;
        _syncStart=index/PageSize*PageSize;
        SyncRows.ItemsSource=_syncShown[_syncStart..Math.Min(_syncShown.Length,_syncStart+PageSize)];
        SyncRows.SelectedItem=_syncShown.ElementAtOrDefault(index);
        PageLabel(_syncStart,_syncShown.Length);
        SyncEmpty.Visibility=Visible(_syncShown.Length==0);
        SyncEmpty.Text=_syncFilter==SyncFilter.Conflicts?"冲突已全部处理，可切回「变更」核对清单":"此筛选下没有文件";
        _updatingRows=false;
        ShowSyncEntry();
        if(SyncRows.SelectedItem is {} target)SyncRows.ScrollIntoView(target);
    }
    void TurnSyncPage(int direction)
    {
        int pos=_syncStart+direction*PageSize;
        if(pos>=0&&pos<_syncShown.Length)FillSync(pos);
    }
    void StepSync(int direction)
    {
        int index=_syncStart+SyncRows.SelectedIndex;
        bool conflict=_syncShown.Any(x=>x.Action==SyncAction.Conflict);
        for(int i=1;i<=_syncShown.Length;i++)
        {
            int next=(index+i*direction+_syncShown.Length)%_syncShown.Length;
            if(conflict&&_syncShown[next].Action!=SyncAction.Conflict)continue;
            FillSync(next);break;
        }
    }
    void BindSyncRow(FrameworkElement sender,DataContextChangedEventArgs args)
    {
        if(sender is not Grid host||args.NewValue is not SyncEntry item)return;
        host.Children.Clear();
        var grid=SyncGrid(item);grid.Name="SyncRow";
        grid.PointerEntered+=(_,_)=>{if(!ReferenceEquals(item,SyncRows.SelectedItem))grid.Background=A.Hover;};
        grid.PointerExited+=(_,_)=>PaintSyncRow(grid,item);
        host.Children.Add(grid);PaintSyncRow(grid,item);
    }
    void PaintSyncRow(Grid grid,SyncEntry item)
    {
        bool selected=ReferenceEquals(item,SyncRows.SelectedItem);
        grid.Background=selected?A.Selection:item.Row.Id%2==0?A.Paper:A.Stripe;
        grid.BorderBrush=A.Accent;
        grid.BorderThickness=new(selected?3:0,0,0,0);
        grid.Padding=new(selected?5:8,0,8,0);
    }
    string SyncReason(SyncEntry item)
    {
        if(_outcome==null)return item.Reason;
        if(_outcome.Completed.Contains(item.Row.Id))return item.Deleting?"已备份并删除":item.Overwrites?"已备份并覆盖":"已复制";
        if(_outcome.FailedId==item.Row.Id)return _outcome.Error??"执行失败";
        return item.Planned?"未执行":item.Reason;
    }
    Grid SyncGrid(SyncEntry? item)
    {
        double side=_widthMode==2?166:_widthMode==1?105:72;
        var grid=Columns(0,side,136,side,_widthMode==2?261:_widthMode==1?189:150);
        grid.Padding=new(8,0,8,0);
        if(item==null)
        {
            string[] titles=["相对路径","左侧",_outcome==null?"计划操作":"原计划","右侧",_outcome==null?"判断依据":"执行情况"];
            for(int i=0;i<titles.Length;i++)
            {
                var text=grid.At(Label(titles[i],12.5,A.Detail),i);
                if(i is 1 or 2 or 3)text.HorizontalAlignment=HorizontalAlignment.Center;
                else text.Margin=new(9,0,0,0);
            }
            return grid;
        }
        grid.Height=Math.Max(A.RowHeight+10,41);
        var path=item.Row.RelativePath;
        var file=Ui.Button(path,item.Row.IsDirectory?"\uE8B7":"\uE8A5",()=>SyncRows.SelectedItem=item,path);
        AutomationProperties.SetName(file,"选择 "+path);
        file.HorizontalAlignment=HorizontalAlignment.Stretch;file.HorizontalContentAlignment=HorizontalAlignment.Left;
        if(file.Content is StackPanel panel&&panel.Children.Last() is TextBlock label)
        {
            // Let the label trim inside the available column, not under the size.
            var icon=(FontIcon)panel.Children[0];panel.Children.Clear();
            var content=Columns(22,0);content.At(icon,0);content.At(label,1);
            file.Content=content;file.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        }
        grid.At(file,0);
        void Stamp(int col,SyncStamp? stamp)
        {
            string time=stamp?.LastWriteUtc.ToLocalTime().ToString("MM-dd HH:mm")??"";
            string value=stamp==null?"—":(item.Row.IsDirectory?"空目录":Size(stamp.Length))+(_widthMode==2?"   "+time:"");
            var label=grid.At(Label(value,12.5,A.Detail),col);
            label.HorizontalAlignment=HorizontalAlignment.Center;
            if(stamp!=null)ToolTipService.SetToolTip(label,$"{stamp.Length:N0} 字节　{stamp.LastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        }
        Stamp(1,item.Left);Stamp(3,item.Right);
        var action=item.Action;
        var color=SyncColor(action);
        var badge=new StackPanel{Spacing=6,Orientation=Orientation.Horizontal};
        var symbol=Icon(SyncGlyph(action),13);symbol.Foreground=color;
        badge.Children.Add(symbol);
        string name=item.Blocked?"已排除":item.Equal&&!item.Planned?"相同":ActionName(action);
        badge.Children.Add(StrongLabel(name,12.5,color));
        grid.At(new Border{Child=badge,Background=A.HighContrast?A.Paper:Mix(A.Paper,color,.095),Padding=new(10,4,10,4),
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,CornerRadius=new(5)},2);
        var reason=grid.At(Label(SyncReason(item),12.5,_outcome?.FailedId==item.Row.Id?A.Error:A.Detail),4);
        reason.Margin=new(9,0,6,0);
        ToolTipService.SetToolTip(reason,reason.Text);
        return grid;
    }
    void ShowSyncEntry()
    {
        SyncDecisions.Children.Clear();SyncExtras.Children.Clear();
        if(!InSync||_review==null)return;
        var item=SyncRows.SelectedItem as SyncEntry;
        SyncDetails.Text=item==null?"请选择清单中的文件":item.Row.RelativePath+"　·　"+SyncReason(item);
        ToolTipService.SetToolTip(SyncDetails,SyncDetails.Text);
        if(_outcome is {} result)
        {
            if(result.BackupPath is {} dir)
            {
                var backup=Ui.Button("打开备份目录","\uE8B7",()=>OpenBackup(dir),dir);
                SyncDecisions.Children.Add(backup);
                var text=Label(dir,12,A.Detail);text.MaxWidth=Math.Max(100,ActualWidth-180);text.IsTextSelectionEnabled=true;
                SyncDecisions.Children.Add(text);
            }
            else SyncDecisions.Children.Add(Label("返回目录后将重新核验文件。",13,A.Detail));
            return;
        }
        void Add(SyncAction action)
        {
            var b=Ui.Button(ActionName(action),SyncGlyph(action),()=>Resolve(action));
            b.IsEnabled=item!=null&&!item.Blocked&&item.Allows(action);
            if(item?.Action==action)b.Background=A.Selection;
            if(action is SyncAction.DeleteLeft or SyncAction.DeleteRight&&b.Content is StackPanel p&&p.Children.Last() is TextBlock title)
                title.Foreground=A.Error;
            SyncDecisions.Children.Add(b);
        }
        Add(SyncAction.CopyToLeft);Add(SyncAction.CopyToRight);Add(SyncAction.Skip);
        SyncDecisions.Children.Add(new Border{Width=1,Height=16,Background=A.Border,Margin=new(6,0,6,0)});
        Add(SyncAction.DeleteLeft);Add(SyncAction.DeleteRight);
        var open=Ui.Button("查看差异","\uE8A5",OpenSyncDiff,"在新标签中查看两个文件");
        open.IsEnabled=item is {Blocked:false,Row.IsDirectory:false,Left:not null,Right:not null};
        SyncExtras.Children.Add(open);
    }
}
