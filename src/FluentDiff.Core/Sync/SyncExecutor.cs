namespace FluentDiff.Core;

public sealed record SyncProgress(bool Checking, int Current, int Total, string RelativePath);

public sealed record SyncResult(IReadOnlySet<int> Completed, int? FailedId, string? Error,
    bool Cancelled, string? BackupPath, string? StateWarning)
{
    public bool Succeeded => !Cancelled && Error==null;
}

// Adapted from FluentGit 2432653 GitRepository.SimpleSync: the review is
// read-only, the execution serialized, and the reviewed inputs revalidated.
// Both trees can be changed by another application at any time. Check the
// whole batch before the first write, then revalidate each individual commit.
public static class SyncExecutor
{
    private static readonly SemaphoreSlim Gate=new(1,1);

    public static string StateDirectory(string home)
    {
        SyncIO.ValidatePathSpelling(home);
        return Path.Combine(Path.GetFullPath(home),"SyncState");
    }

    public static void CheckStorage(string left,string right,string home)
    {
        if(!Path.IsPathFullyQualified(home))throw new ArgumentException("同步数据目录需要完整路径。");
        SyncIO.ValidatePathSpelling(home);
        static string Prefix(string path)=>Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        string storage=Prefix(home);
        foreach(string root in new[]{Prefix(left),Prefix(right)})
            if(storage.StartsWith(root,StringComparison.OrdinalIgnoreCase)||root.StartsWith(storage,StringComparison.OrdinalIgnoreCase))
                throw new IOException("比较目录与同步数据目录重叠，请选择相互独立的目录。");
        for(var parent=new DirectoryInfo(home);parent!=null;parent=parent.Parent)
        {
            try
            {
                if((File.GetAttributes(parent.FullName)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("同步数据路径含链接或重解析点。");
            }
            catch(FileNotFoundException) {}
            catch(DirectoryNotFoundException) {}
        }
    }

    public static Task<SyncResult> ExecuteAsync(SyncPlan plan,string home,
        IProgress<SyncProgress>? progress=null,CancellationToken token=default)
    {
        var snapshot=plan with { Entries=plan.Entries.ToArray() };
        return Task.Run(async ()=>{
            await Gate.WaitAsync(token);
            try {return await ApplyAsync(snapshot,home,progress,token);}
            finally {Gate.Release();}
        });
    }

    private static async Task<SyncResult> ApplyAsync(SyncPlan plan,string home,
        IProgress<SyncProgress>? progress,CancellationToken token)
    {
        var committed=new HashSet<int>();
        var operations=plan.Entries.Where(x=>x.Planned).ToArray();
        // Even an equal row will update the common-version index. Refuse a
        // stale review from an older tab before it can replace that index.
        var inspected=plan.Entries.Where(x=>x.Planned||x.Equal).ToArray();
        string? error=null,warning=null;
        bool cancelled=false;
        int? current=null;
        string backup=Path.Combine(home,"SyncBackups",DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N"));
        long last=0;
        void Report(bool checking,int index,SyncEntry entry)
        {
            int total=checking?inspected.Length:operations.Length;
            if(index!=0&&index!=total-1&&Environment.TickCount64-last<100)return;
            last=Environment.TickCount64;
            progress?.Report(new(checking,index+1,total,entry.Row.RelativePath));
        }
        try
        {
            token.ThrowIfCancellationRequested();
            SyncIO.ValidateRoots(plan.LeftRoot,plan.RightRoot);
            CheckStorage(plan.LeftRoot,plan.RightRoot,home);
            var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids=new HashSet<int>();
            foreach(var entry in plan.Entries)
            {
                current=entry.Row.Id;
                if(entry.Action==SyncAction.Conflict)throw new InvalidOperationException("还有未处理的冲突。请逐项选择方向或跳过。");
                if(entry.LeftRoot!=plan.LeftRoot||entry.RightRoot!=plan.RightRoot||!ids.Add(entry.Row.Id)||
                    !entry.Allows(entry.Action)||entry.Planned&&!paths.Add(entry.Row.RelativePath.Replace('\\','/')))
                    throw new InvalidOperationException("同步操作无效或存在重复目标，请重新预览。");
            }
            for(int i=0;i<inspected.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var item=inspected[i];
                current=item.Row.Id;
                Report(true,i,item);
                var l=await SyncPlanner.InspectAsync(item.Row,plan.LeftRoot,token);
                var r=await SyncPlanner.InspectAsync(item.Row,plan.RightRoot,token);
                if(l!=item.Left||r!=item.Right)
                    throw new IOException("预览后文件已发生变化。请返回目录重新核验。");
            }
            for(int i=0;i<operations.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var item=operations[i];
                current=item.Row.Id;
                Report(false,i,item);
                await SyncIO.ApplyAsync(item,item.Action,backup,token);
                committed.Add(item.Row.Id);
            }
            current=null;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){cancelled=true;current=null;}
        catch(Exception ex){error=ex.Message;}

        // A stop is cooperative. Files already committed are retained, and their
        // common versions still need to be recorded for the next comparison.
        if(committed.Count>0||(!cancelled&&error==null))
        {
            try
            {
                CheckStorage(plan.LeftRoot,plan.RightRoot,home);
                await SyncPlanner.RecordAsync(plan,committed,StateDirectory(home),CancellationToken.None);
            }
            catch(Exception ex){warning="文件操作已完成，但共同版本记录未能保存。"+ex.Message;}
        }
        return new(committed,current,error,cancelled,Directory.Exists(backup)?backup:null,warning);
    }
}
