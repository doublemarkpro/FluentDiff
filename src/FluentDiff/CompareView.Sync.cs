using Microsoft.UI.Xaml.Automation;
using Windows.System;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    static readonly string SyncHome=Environment.GetEnvironmentVariable("FLUENTDIFF_SYNC_HOME")??
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FluentDiff");
    string? _syncSampleLeft;
    bool _launchSyncSample;
    bool InSync=>_page==Page.Sync;
    internal bool SyncRunning=>InSync&&IsSaving;
    internal bool HasPendingFile(IReadOnlySet<string> paths)=>
        InThree&&_targetPath!=null&&paths.Contains(_targetPath)||
        (HasChanges||EditingText)&&(_left!=null&&paths.Contains(_left)||_right!=null&&paths.Contains(_right));
    SyncPlan? _review;
    SyncEntry[] _decisions=[];
    IReadOnlySet<int>? _scope;
    SyncResult? _outcome;
    bool _updatingRows,_manualChanges;
    Button? _executeSync,_skipConflicts;
    int _syncStart;
    SyncEntry[] _syncShown=[];
    enum SyncFilter { Changes, Conflicts, ToRight, ToLeft, Deletes, All }
    SyncFilter _syncFilter;

    public void OpenSyncSample()
    {
        try
        {
            string temp=Path.Join(Path.GetTempPath(),"FluentDiff","Sync-"+Path.GetRandomFileName()[..8]);
            string left=Path.Join(temp,"Sensor_Local"),right=Path.Join(temp,"Sensor_Studio");
            void Sample(string root,string version,params string[] paths)
            {
                foreach(string path in paths)
                {
                    string file=Path.Join(root,path);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.Copy(Path.Join(AppContext.BaseDirectory,"Samples","Sensor_v"+version,path),file);
                }
            }
            Sample(left,"1.8","Core/config.h","Core/main.c","Drivers/legacy.c","Drivers/uart.c",
                "Core/sensor.h","Release/Sensor.bin","Release/Sensor.hex","README.md");
            Sample(right,"1.9","Core/config.h","Core/main.c","Core/calibrate.c","Core/sensor.h",
                "Drivers/uart.h","Release/Sensor.map","MDK/Sensor.uvprojx","README.md");
            _syncSampleLeft=left;
            _launchSyncSample=true;
            LoadPaths(left,right);
        }
        catch(Exception ex){AlertUser("未能创建同步示例。"+ex.Message);}
    }
    void SetupSync()
    {
        PreviewSync.Click+=(_,_)=>PreviewFiles();
        SyncRows.SelectionChanged+=(_,e)=>{
            if(_updatingRows)return;
            foreach(var row in e.AddedItems.Concat(e.RemovedItems))
                if(row is SyncEntry item&&SyncRows.ContainerFromItem(item) is ListViewItem view&&
                    FindChild<Grid>(view,"SyncRow") is {} g)PaintSyncRow(g,item);
            ShowSyncEntry();
        };
    }
    void UpdateFolderOperations(FolderRow? row)
    {
        FolderOperations.Children.Clear();
        if(row==null||row.Status is FolderStatus.Skipped or FolderStatus.Pending or FolderStatus.Error)return;
        if(row.IsDirectory)
        {
            FolderOperations.Children.Add(Ui.Button("预览此目录","\uE895",()=>PreviewFiles(row),"仅预览当前列表中该目录的文件"));
            return;
        }
        void Copy(bool left)
        {
            var action=left?SyncAction.CopyToLeft:SyncAction.CopyToRight;
            var button=Ui.Button(ActionName(action),left?"\uE72B":"\uE72A",()=>PreviewFiles(row,action),"仅预览此文件的复制操作");
            button.IsEnabled=row.Status!=FolderStatus.Same&&(left?row.RightPath:row.LeftPath)!=null;
            FolderOperations.Children.Add(button);
        }
        Copy(true);Copy(false);
        var delete=Ui.Button("删除…","\uE74D",()=>{},"选择目标侧并预览删除操作");
        var menu=new MenuFlyout();
        foreach(var choice in new[]{SyncAction.DeleteLeft,SyncAction.DeleteRight})
        {
            var mi=new MenuFlyoutItem{Text=ActionName(choice),IsEnabled=(choice==SyncAction.DeleteLeft?row.LeftPath:row.RightPath)!=null};
            mi.Click+=(_,_)=>PreviewFiles(row,choice);
            menu.Items.Add(mi);
        }
        delete.Flyout=menu;FolderOperations.Children.Add(delete);
    }
    void SyncAvailability()
    {
        bool free=_work==null&&!IsSaving;
        bool ready=free&&IsFolder&&_folders is {Cancelled:false};
        PreviewSync.IsEnabled=ready;
        FolderOperations.IsHitTestVisible=ready;
        FolderOperations.Opacity=ready?1:.5;
        RefreshButton.Visibility=Visible(!InSync||_outcome==null);
        if(IsFolder&&ready){StateLabel.Text="可预览同步";StateIcon.Glyph="\uE895";}
        if(!InSync)return;
        RefreshButton.IsEnabled=free;
        StateLabel.Text=SyncRunning?"同步中":_outcome!=null?"执行结果":"预览中";
        StateIcon.Glyph="\uE895";
        StateLabel.Foreground=StateIcon.Foreground=A.Accent;
        foreach(var container in new[]{Actions,Nav,SyncDecisions,SyncExtras,SyncFilters})
        {
            container.IsHitTestVisible=free;
            container.Opacity=free?1:.65;
        }
        if(_executeSync!=null)
        {
            bool conflict=_decisions.Any(x=>x.Action==SyncAction.Conflict);
            _executeSync.IsEnabled=free&&!conflict&&_decisions.Any(x=>x.Planned||x.Equal);
            if(_skipConflicts!=null)_skipConflicts.Visibility=Visible(conflict);
        }
    }
    void PreviewFiles(FolderRow? selected=null,SyncAction? action=null)
    {
        if(!IsFolder||_work!=null||_folders is not {Cancelled:false}||IsSaving)return;
        if(LeftPath.Text!=_rootL||RightPath.Text!=_rootR){AlertUser("路径已更改，请先按 Enter 重新比较。");return;}
        _debounce.Stop();
        if(_filterText!=Search.Text){_filterText=Search.Text;RenderFolder();}
        var scope=_visible.Where(x=>selected==null||x.Id==selected.Id||
            selected.IsDirectory&&x.RelativePath.StartsWith(selected.RelativePath+"/",StringComparison.Ordinal)).Select(x=>x.Id).ToHashSet();
        if(scope.Count==0)
        {
            AlertUser("当前范围没有可预览的文件。请检查筛选条件或展开目录。");return;
        }
        Run(token=>BuildSyncPreview(action!=null?SyncMode.Manual:SyncMode.TwoWay,scope,action,token));
    }
    async Task BuildSyncPreview(SyncMode mode,IReadOnlySet<int> scope,SyncAction? requested,CancellationToken token)
    {
        var folders=_folders!;
        var visible=_visible.Select(r=>r.Id).ToHashSet();
        var left=_rootL;var right=_rootR;
        Status.Text="正在核对文件内容与上次同步记录…";
        await Task.Run(()=>SyncExecutor.CheckStorage(left,right,SyncHome),token);
        var plan=await SyncPlanner.CreateAsync(left,right,folders,mode,SyncExecutor.StateDirectory(SyncHome),scope,token);
        token.ThrowIfCancellationRequested();
        if(LeftPath.Text!=left||RightPath.Text!=right)throw new IOException("路径已更改，请重新比较。");
        if(IsFolder&&(Search.Text!=_filterText||!visible.SetEquals(_visible.Select(x=>x.Id))))
            throw new IOException("预览期间目录显示范围已更改，请重新生成同步预览。");
        if(requested is {} choice&&(plan.Entries.Count!=1||!plan.Entries[0].Allows(choice)))
            throw new IOException(plan.Entries.FirstOrDefault()?.Reason??"此文件无法安全同步。");
        _scope=scope;_review=plan;_outcome=null;_decisions=plan.Entries.ToArray();_manualChanges=false;
        if(requested is {} action)_decisions[0]=Choose(_decisions[0],action);
        _syncFilter=_decisions.Any(x=>!x.Equal||x.Planned)?SyncFilter.Changes:SyncFilter.All;
        _syncStart=0;
        Display(Page.Sync);
        RenderSync(initial:true);
    }
    internal bool HasSyncChoices=>InSync&&_outcome==null&&_manualChanges;
    async Task<bool> DiscardPlanAsync()=>!HasSyncChoices||
        await _window.AskAsync("放弃本次同步选择？","手动调整的操作将被清除。尚未执行的操作不会写入文件。","放弃选择")==ContentDialogResult.Primary;
    async void ChangeMode(SyncMode mode)
    {
        if(!InSync||_work!=null||_review==null||_review.Mode==mode||_scope==null||_outcome!=null||IsSaving||!await DiscardPlanAsync())return;
        Run(token=>BuildSyncPreview(mode,_scope,null,token));
    }
    void ClearSync()
    {
        _review=null;_scope=null;_outcome=null;_decisions=[];_syncShown=[];_manualChanges=false;
        _executeSync=_skipConflicts=null;
        SyncRows.ItemsSource=null;
        SyncDecisions.Children.Clear();SyncExtras.Children.Clear();SyncFilters.Children.Clear();
    }
    async void ReturnToFolders()
    {
        if(!InSync||IsSaving||_work!=null||!await DiscardPlanAsync())return;
        bool scan=_outcome!=null||_rescan;
        ClearSync();_rescan=false;
        if(scan)
        {
            _folds.Clear();_folders=null;Entries.ItemsSource=null;
            Run(Scan);
        }
        else {Display(Page.Folders);RenderFolder();FocusView();}
    }
    static SyncEntry Choose(SyncEntry item,SyncAction action)=>item with {
        Action=action, Reason=action switch {
            SyncAction.DeleteLeft or SyncAction.DeleteRight=>"手动删除，执行前备份",
            SyncAction.CopyToLeft=>item.Left==null?"手动新增到左侧":"手动选择右侧版本",
            SyncAction.CopyToRight=>item.Right==null?"手动新增到右侧":"手动选择左侧版本",
            _=>"已手动跳过"
        }
    };
    void Resolve(SyncAction action)
    {
        if(!InSync||_outcome!=null||_work!=null||IsSaving||SyncRows.SelectedItem is not SyncEntry item||!item.Allows(action)||item.Blocked)return;
        int index=Array.IndexOf(_decisions,item);
        if(index<0||item.Action==action)return;
        _manualChanges=true;
        _decisions[index]=Choose(item,action);
        RefreshPlan(item.Row.Id,_syncStart+SyncRows.SelectedIndex);
    }
    void SkipUnresolved()
    {
        if(IsSaving||_work!=null||!InSync||_outcome!=null)return;
        _manualChanges=true;
        for(int i=0;i<_decisions.Length;i++)
            if(_decisions[i].Action==SyncAction.Conflict)_decisions[i]=Choose(_decisions[i],SyncAction.Skip);
        _syncFilter=SyncFilter.Changes;
        RefreshPlan();
    }
    void OpenSyncDiff()
    {
        if(_work!=null||IsSaving||_outcome!=null)return;
        if(SyncRows.SelectedItem is SyncEntry {Blocked:false,Row.IsDirectory:false,Row.LeftPath:{} l,Row.RightPath:{} r})
        {
            _rescan=true;
            _window.OpenPair(l,r,_rules);
        }
    }
    bool HandleSyncKey(VirtualKey key,bool ctrl,bool alt)
    {
        if(key==VirtualKey.Escape)
        {
            if(_work!=null)_work.Cancel();else ReturnToFolders();
            return true;
        }
        if(_work!=null||IsSaving)return false;
        if(alt&&key is VirtualKey.Left or VirtualKey.Right)Resolve(key==VirtualKey.Left?SyncAction.CopyToLeft:SyncAction.CopyToRight);
        else if(ctrl&&key is VirtualKey.PageDown or VirtualKey.PageUp)TurnSyncPage(key==VirtualKey.PageDown?1:-1);
        else if(key is VirtualKey.F7 or VirtualKey.F8)StepSync(key==VirtualKey.F8?1:-1);
        else if(ctrl&&key==VirtualKey.Enter)ExecuteSync();
        else if(key==VirtualKey.F5)RebuildSync();
        else return false;
        return true;
    }
}
