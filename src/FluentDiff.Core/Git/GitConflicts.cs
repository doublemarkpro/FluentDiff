using System.Diagnostics;
using System.Text;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653 GitRepository.ConflictText. Read the three
// index stages directly, without parsing localized markers from the worktree.
public sealed record GitConflict(string Root, string RelativePath, string Entries, string? BaseId,
    string? LocalId, string? RemoteId, bool Regular)
{
    public bool Supported => Regular && LocalId!=null && RemoteId!=null;
    public string FilePath=>System.IO.Path.GetFullPath(System.IO.Path.Combine(Root,RelativePath));
}

public sealed record GitTextInputs(string Base,string Local,string Remote,TextFileSnapshot Target);

public static class GitConflicts
{
    private const int MaxBytes=4*1024*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);

    public static async Task<GitConflict[]> ListAsync(string directory,CancellationToken token=default)
    {
        var root=Utf8.GetString(await GitAsync(directory,["rev-parse","--show-toplevel"],token)).TrimEnd('\r','\n');
        if(!Path.IsPathFullyQualified(root))throw new IOException("未找到工作树。");
        root=Path.GetFullPath(root);
        var index=await UnmergedAsync(root,null,token);
        var files=new List<GitConflict>();
        foreach(var group in index.Split('\0',StringSplitOptions.RemoveEmptyEntries)
            .Select(e=>e.Split('\t',2)).GroupBy(e=>e[1],StringComparer.Ordinal))
        {
            string?[] ids=new string?[4];
            bool regular=true;
            var entries=new StringBuilder();
            foreach(var entry in group)
            {
                var fields=entry[0].Split(' ');
                if(fields.Length!=3||fields[2] is not ("1" or "2" or "3")||!ValidId(fields[1]))
                    throw new InvalidDataException("无法识别 Git 冲突索引。");
                if(fields[0] is not ("100644" or "100755"))regular=false;
                ids[fields[2][0]-'0']=fields[1];
                entries.Append(entry[0]).Append('\t').Append(group.Key).Append('\0');
            }
            var item=new GitConflict(root,group.Key,entries.ToString(),ids[1],ids[2],ids[3],regular);
            Validate(item);
            files.Add(item);
        }
        return [..files];
    }

    private static bool ValidId(string id)=>id.Length is 40 or 64&&id.All(char.IsAsciiHexDigit);
    private static void Validate(GitConflict item)
    {
        var path=item.RelativePath;
        if(!Path.IsPathFullyQualified(item.Root)||Path.IsPathRooted(path)||path.Contains('\\')||path.Contains(':')||
            path.Split('/').Any(x=>x.Length==0||x.EndsWith('.')||x.EndsWith(' ')||x.Equals(".git",StringComparison.OrdinalIgnoreCase))||
            !Path.GetRelativePath(item.Root,item.FilePath).Replace('\\','/').Equals(path,StringComparison.Ordinal))
            throw new IOException("Git 文件路径无效。");
    }
    private static async Task<string> UnmergedAsync(string root,string? relative,CancellationToken token)=>
        Utf8.GetString(await GitAsync(root,relative==null?["ls-files","-u","-z"]:["ls-files","-u","-z","--",relative],token));

    public static async Task VerifyAsync(GitConflict item,CancellationToken token=default)
    {
        Validate(item);
        if(!item.Supported||item.Entries.Length==0||item.Entries!=await UnmergedAsync(item.Root,item.RelativePath,token))
            throw new IOException("Git 索引已变化，或此冲突需要在 Git 中处理。请重新加载。");
    }

    public static async Task<GitTextInputs> ReadAsync(GitConflict item,CancellationToken token=default)
    {
        await VerifyAsync(item,token);
        var target=await TextFileSnapshot.LoadAsync(item.FilePath,token:token);
        async Task<string> Read(string? id,string name)
        {
            if(id==null)return ""; // add/add has no ancestor
            if(!ValidId(id))throw new InvalidDataException("无效的 Git 对象。");
            var bytes=await GitAsync(item.Root,["cat-file","blob",id],token);
            return DecodedText.Decode(bytes,TextCodec.Auto,name,token).Content;
        }
        string basis=await Read(item.BaseId,"基准"),local=await Read(item.LocalId,"本地"),remote=await Read(item.RemoteId,"传入");
        await VerifyAsync(item,token);
        return new(basis,local,remote,target);
    }

    // Staging is a separate, explicit action. Neither reading nor saving runs
    // git add. Verify both the index and the just-written file before staging.
    public static async Task StageAsync(GitConflict item,TextFileSnapshot saved,CancellationToken token=default)
    {
        await VerifyAsync(item,token);
        if(!saved.Path.Equals(item.FilePath,StringComparison.OrdinalIgnoreCase))
            throw new IOException("只能暂存已保存的原冲突文件。");
        await saved.WithCurrentAsync(item.FilePath, async () =>
        {
            // Snapshot verification may be slow. Recheck the index afterwards
            // and keep the saved bytes read-locked until Git has consumed them.
            await VerifyAsync(item,token);
            await GitAsync(item.Root,["add","--",item.RelativePath],CancellationToken.None);
        },token);
        if((await UnmergedAsync(item.Root,item.RelativePath,CancellationToken.None)).Length!=0)
            throw new IOException("暂存后仍有未合并的索引条目，请检查仓库。");
    }

    private static string GitExe()
    {
        foreach(var dir in new[]{Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","cmd")}
            .Concat((Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)))
        {
            string folder=dir.Trim('"');
            if(Path.IsPathFullyQualified(folder)&&File.Exists(Path.Join(folder,"git.exe")))return Path.Join(folder,"git.exe");
        }
        throw new IOException("未找到 git.exe。请安装 Git for Windows 后重试。");
    }
    private static async Task<byte[]> GitAsync(string root,string[] args,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(30));
        var start=new ProcessStartInfo(GitExe()){
            WorkingDirectory=Path.GetFullPath(root),UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardErrorEncoding=Encoding.UTF8
        };
        foreach(var name in new[]{"GIT_DIR","GIT_WORK_TREE","GIT_INDEX_FILE","GIT_COMMON_DIR","GIT_OBJECT_DIRECTORY",
            "GIT_ALTERNATE_OBJECT_DIRECTORIES","GIT_PREFIX","GIT_CONFIG_PARAMETERS","GIT_CONFIG_COUNT"})
            start.Environment.Remove(name);
        start.Environment["GIT_TERMINAL_PROMPT"]="0";
        start.Environment["GIT_NO_LAZY_FETCH"]="1";
        foreach(string value in new[]{"--no-pager","--literal-pathspecs","-c","core.fsmonitor=false"}.Concat(args))
            start.ArgumentList.Add(value);
        using var git=Process.Start(start)??throw new IOException("无法启动 Git。");
        git.StandardInput.Close();
        using var cancellation=timer.Token.Register(()=>{try{if(!git.HasExited)git.Kill(true);}catch{}});
        try
        {
            var errors=git.StandardError.ReadToEndAsync(timer.Token);
            using var bytes=new MemoryStream();
            byte[] buffer=new byte[65536];
            while(true)
            {
                int n=await git.StandardOutput.BaseStream.ReadAsync(buffer,timer.Token);
                if(n==0)break;
                if(bytes.Length+n>MaxBytes)throw new InvalidDataException("Git 冲突文件或清单超过 4 MiB，无法载入。");
                bytes.Write(buffer,0,n);
            }
            await git.WaitForExitAsync(timer.Token);
            string error=(await errors).Trim();
            timer.Token.ThrowIfCancellationRequested();
            if(git.ExitCode!=0)throw new IOException("Git 操作失败。"+error[..Math.Min(error.Length,550)]);
            return bytes.ToArray();
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new IOException("Git 操作超时。");}
        finally {if(!git.HasExited)try{git.Kill(true);}catch{}}
    }
}
