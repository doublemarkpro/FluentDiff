using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    async void OpenBackup(string dir)
    {
        try
        {
            var folder=await Windows.Storage.StorageFolder.GetFolderFromPathAsync(dir);
            if(!await Windows.System.Launcher.LaunchFolderAsync(folder))AlertUser("无法打开备份目录。"+dir);
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
    async void RebuildSync()
    {
        if(!InSync||_work!=null||IsSaving||_review==null||!await DiscardPlanAsync())return;
        var mode=_review.Mode;
        // Never expand a single-file or filtered preview into a whole-tree sync.
        var selected=_review.Entries.Select(x=>(x.Row.RelativePath,x.Row.IsDirectory)).ToHashSet();
        ClearSync();_rescan=false;
        _folds.Clear();Entries.ItemsSource=null;_folders=null;
        Run(async token=>{
            await Scan(token);
            token.ThrowIfCancellationRequested();
            var ids=_visible.Where(r=>selected.Contains((r.RelativePath,r.IsDirectory))).Select(x=>x.Id).ToHashSet();
            if(ids.Count==0){AlertUser("原预览范围内没有匹配项，请从当前目录重新选择。");return;}
            await BuildSyncPreview(mode,ids,null,token);
        });
    }

    // Like FluentGit SimpleModeView.Sync, freeze a reviewed plan, summarize
    // its directions and require an explicit final action. Filters only
    // change the view. The confirmation lists every planned operation.
    async void ExecuteSync()
    {
        if(!InSync||_review==null||_work!=null||IsSaving||_outcome!=null||_executeSync?.IsEnabled!=true)return;
        var plan=_review with {Entries=_decisions.ToArray()};
        var operations=plan.Entries.Where(e=>e.Planned).ToArray();
        if(plan.Entries.Any(e=>e.Action==SyncAction.Conflict))return;
        var touched=plan.Entries.Where(e=>e.Planned||e.Equal).SelectMany(e=>new[]{
            Path.GetFullPath(Path.Combine(plan.LeftRoot,e.Row.RelativePath)),
            Path.GetFullPath(Path.Combine(plan.RightRoot,e.Row.RelativePath))
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(_window.SyncBlocked(touched))
        {
            AlertUser("其他比较中有正在保存或尚未应用的编辑。请先完成相关编辑，再重新预览。");
            return;
        }
        int deleted=operations.Count(e=>e.Deleting),replace=operations.Count(e=>e.Overwrites);
        var message=new StackPanel{Spacing=9};
        message.Children.Add(new TextBlock{Text=$"左侧　{plan.LeftRoot}\n右侧　{plan.RightRoot}",FontSize=13,
            TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true});
        message.Children.Add(StrongLabel($"新增 {operations.Length-deleted-replace}　覆盖 {replace}　删除 {deleted}",14,deleted>0?A.Error:A.Text));
        if(operations.Length!=0)
        {
            var list=new ListView{MaxHeight=185,SelectionMode=ListViewSelectionMode.None,FontSize=13,
                ItemsSource=operations.OrderByDescending(x=>x.Deleting).ThenByDescending(x=>x.Overwrites)
                    .Select(e=>$"{ActionName(e.Action)}　{e.Row.RelativePath}").ToArray()};
            message.Children.Add(list);
        }
        string warning=operations.Length==0?"仅记录内容一致的文件，方便下次识别单侧改动。":
            "将执行整个计划，包括其他筛选页中的操作。中途停止时，已完成的文件会保留。";
        if(deleted+replace>0)warning+="\n覆盖和删除前将备份原文件至\n"+Path.Join(SyncHome,"SyncBackups");
        message.Children.Add(new TextBlock{Text=warning,TextWrapping=TextWrapping.Wrap,FontSize=13,Foreground=A.Detail});
        if(await _window.AskContentAsync("确认同步计划？",message,"确认执行")!=ContentDialogResult.Primary)return;
        if(!InSync||_closed||_work!=null||_window.SyncBlocked(touched))return;
        Run(async token=>{
            IsSaving=true;
            RefreshMerge();
            try
            {
                var progress=new Progress<SyncProgress>(p=>{
                    if(_work?.Token==token&&IsSaving)
                        Status.Text=$"{(p.Checking?"写入前核验":"正在同步")}　{p.Current:N0} / {p.Total:N0}　{p.RelativePath}";
                });
                Status.Text="正在核验同步计划…";
                _outcome=await SyncExecutor.ExecuteAsync(plan,SyncHome,progress,token);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested)
            {
                _outcome=new(new HashSet<int>(),null,null,true,null,null);
            }
            finally {IsSaving=false;}
            _syncFilter=operations.Length!=0&&!plan.Entries.Any(x=>x.Row.Id==_outcome.FailedId&&x.Equal&&!x.Planned)
                ?SyncFilter.Changes:SyncFilter.All;
            _syncStart=0;
            RenderSync(initial:true);
            if(_outcome.Error!=null||_outcome.StateWarning!=null)
                AlertUser(string.Join("\n",new[]{_outcome.Error,_outcome.StateWarning}.Where(x=>x!=null)));
        });
    }
}
