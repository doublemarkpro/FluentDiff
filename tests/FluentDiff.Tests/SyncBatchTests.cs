using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class SyncBatchTests
{
    private sealed class OnProgress(Action<SyncProgress> report):IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)=>report(value);
    }

    public static async Task RunAsync()
    {
        if(!OperatingSystem.IsWindows())return;
        var temp=Directory.CreateTempSubdirectory("FluentDiff-Batch-");
        try
        {
            string a=temp.CreateSubdirectory("Left").FullName,b=temp.CreateSubdirectory("Right").FullName;
            string home=Path.Join(temp.FullName,"state");
            string L(string name)=>Path.Join(a,name);
            string R(string name)=>Path.Join(b,name);
            async Task<SyncPlan> Preview()
            {
                var scan=await FolderComparer.CompareAsync(a,b);
                return await SyncPlanner.CreateAsync(a,b,scan,SyncMode.TwoWay,SyncExecutor.StateDirectory(home));
            }
            static void Require(bool condition,string text)
            {
                if(!condition)throw new InvalidOperationException("Batch sync: "+text);
            }
            File.WriteAllText(L("a.txt"),"A");
            File.WriteAllText(R("b.txt"),"B");
            File.WriteAllText(R("c.txt"),"R");
            File.WriteAllText(L("c.txt"),"L");
            var plan=await Preview();
            var unresolved=await SyncExecutor.ExecuteAsync(plan,home);
            Require(unresolved.Error!=null&&unresolved.Completed.Count==0&&!Directory.Exists(home)&&!File.Exists(R("a.txt")),"conflict must block all writes");
            var ready=plan with { Entries=plan.Entries.Select(e=>e.Action==SyncAction.Conflict?e with { Action=SyncAction.CopyToRight }:e).ToArray() };
            var overlap=await SyncExecutor.ExecuteAsync(ready,L("state"));
            Require(overlap.Error!=null&&!Directory.Exists(L("state")),"no overlapping storage");
            var old=File.GetLastWriteTimeUtc(R("c.txt"));
            File.WriteAllText(R("c.txt"),"X");
            File.SetLastWriteTimeUtc(R("c.txt"),old);
            var changed=await SyncExecutor.ExecuteAsync(ready,home);
            Require(!changed.Succeeded&&!File.Exists(R("a.txt"))&&!File.Exists(L("b.txt"))&&File.ReadAllText(R("c.txt"))=="X",
                "preflight must detect changes even if timestamps and sizes match");
            plan=await Preview();
            var resolved=plan with {Entries=plan.Entries.Select(e=>e.Action==SyncAction.Conflict?e with {Action=SyncAction.CopyToRight}:e).ToArray()};
            var done=await SyncExecutor.ExecuteAsync(resolved,home);
            Require(done.Succeeded&&done.StateWarning==null&&done.Completed.Count==3&&File.ReadAllText(L("b.txt"))=="B"&&
                File.ReadAllText(R("a.txt"))=="A"&&File.ReadAllText(R("c.txt"))=="L","successful bidirectional batch");
            Require(File.ReadAllText(Path.Join(done.BackupPath!,"Right","c.txt"))=="X","complete backup");
            var staleEqual=await Preview();
            File.WriteAllText(R("a.txt"),"changed");
            File.WriteAllText(L("b.txt"),"also changed");
            plan=await Preview();
            var edits=plan.Entries.Where(x=>x.Planned).ToArray();
            Require(edits.Length==2&&edits[0].Action==SyncAction.CopyToLeft&&edits[1].Action==SyncAction.CopyToRight,"common version");
            using var stop=new CancellationTokenSource();
            var progress=new OnProgress(step=>{if(!step.Checking&&step.Current==2)stop.Cancel();});
            var partial=await SyncExecutor.ExecuteAsync(plan,home,progress,stop.Token);
            Require(partial.Cancelled&&partial.Completed.Count==1&&File.ReadAllText(L("a.txt"))=="changed"&&File.ReadAllText(R("b.txt"))=="B","stop preserves committed actions");
            plan=await Preview();
            Require(plan.Entries.Count(e=>e.Planned)==1,"resume only pending files");
            var resume=await SyncExecutor.ExecuteAsync(plan,home);
            Require(resume.Succeeded&&File.ReadAllText(R("b.txt"))=="also changed","resumed");
            Require(!(await SyncExecutor.ExecuteAsync(staleEqual,home)).Succeeded,"old equal preview cannot replace baseline");
            plan=await Preview();
            var deletion=plan with{Entries=plan.Entries.Select(x=>x.Row.RelativePath=="a.txt"?x with{Action=SyncAction.DeleteLeft}:x).ToArray()};
            var deleted=await SyncExecutor.ExecuteAsync(deletion,home);
            Require(deleted.Succeeded&&!File.Exists(L("a.txt"))&&File.ReadAllText(Path.Join(deleted.BackupPath!,"Left","a.txt"))=="changed","deletion backup");
            Require((await Preview()).Entries.Single(e=>e.Row.RelativePath=="a.txt").Action==SyncAction.Conflict,"no automatic restore");
            Directory.CreateDirectory(R("empty/inner"));
            plan=await Preview();
            var empty=plan.Entries.Single(e=>e.Row.RelativePath=="empty/inner");
            Require(empty.Row.IsDirectory&&empty.Action==SyncAction.CopyToLeft&&!empty.Allows(SyncAction.DeleteRight),"empty directory policy");
            var create=await SyncExecutor.ExecuteAsync(plan with {Entries=[empty]},home);
            Require(create.Succeeded&&Directory.Exists(L("empty/inner")),"create missing empty subtree");
            Require((await Preview()).Entries.Single(e=>e.Row.RelativePath=="empty/inner").Equal,"same empty directories");
        }
        finally {temp.Delete(true);}
    }
}
