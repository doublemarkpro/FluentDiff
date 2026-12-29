using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentDiff.Core;

// Adapted from FluentGit 2432653 MainWindow.Session and ClientSettings.
// Persist navigation state, never document bytes, pending writes or commands.
public sealed record CompareTab(string Kind, string Left, string Right, CompareRules Rules,
    string? Basis=null, bool OnlyChanges=false, bool HideBuild=false, int Categories=0, string Search="",
    int Sort=-1, bool Descending=false, TextCodec LeftEncoding=TextCodec.Auto, TextCodec RightEncoding=TextCodec.Auto,
    uint LeftAddress=0, uint RightAddress=0, string Group="Functions", string Image="Pair",
    int Blend=50, int Tolerance=0, int Difference=0, string? Selected=null, bool ByKey=false, string? Sheet=null,
    long Offset=0,bool Excerpt=false);

public sealed record CompareSession(string Name, int Active, CompareTab[] Tabs, DateTimeOffset Saved, int Format=1);
public sealed record WorkspaceState(CompareSession[] Sessions, CompareRules[] Rules,
    bool Remember=false, CompareSession? Last=null, int Format=1);

public sealed class WorkspaceStore(string directory)
{
    public const int MaxSessions=40, MaxTabs=20, MaxRules=40;
    const int Limit=4*1024*1024;
    static readonly JsonSerializerOptions Json=new() { MaxDepth=12, Converters={new JsonStringEnumConverter<TextCodec>()} };
    readonly string _file=Path.Combine(Path.GetFullPath(directory),"workspace.json");

    public static void ValidateName(string name)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>64||name.Trim()!=name||name.Any(char.IsControl))
            throw new ArgumentException("请输入 1 到 64 个字符的名称，不能包含控制字符。");
    }
    static bool Same(string a,string b)=>StringComparer.OrdinalIgnoreCase.Equals(a,b);
    static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition)
    {
        if(!condition)throw new InvalidDataException("会话或规则库格式无效，或版本不受支持。");
    }
    static void ValidateRule(CompareRules rule)
    {
        Require(rule is { Name:not null, IgnorePattern:not null, Include:not null, Exclude:not null });
        ValidateName(rule.Name);
        rule.CompileFilter();
    }
    static void Validate(CompareSession session)
    {
        Require(session is { Format:1, Tabs.Length:>0 and <=MaxTabs } && session.Active>=0&&session.Active<session.Tabs.Length);
        ValidateName(session.Name);
        static bool Absolute(string? path)=>!string.IsNullOrWhiteSpace(path)&&path.Length<=32767&&Path.IsPathFullyQualified(path)&&
            !path.Any(char.IsControl)&&!path.StartsWith(@"\\.\")&&!path.StartsWith(@"\\?\");
        foreach(var t in session.Tabs)
        {
            Require(t!=null&&Absolute(t.Left)&&t.Kind is "Folders" or "Text" or "Binary" or "Firmware" or "Map" or "Image" or "Three" or "Git"
                or "Archive" or "Table" or "Json" or "Xml" or "Large");
            if(t.Kind=="Git")
                Require(!string.IsNullOrWhiteSpace(t.Right)&&t.Right.Length<=32767&&!Path.IsPathRooted(t.Right)&&
                    !t.Right.Contains(':')&&!t.Right.Any(char.IsControl)&&!t.Right.Split('/','\\').Any(x=>x is "" or "." or ".."));
            else Require(Absolute(t.Right));
            Require(t.Kind=="Three"?Absolute(t.Basis):t.Basis==null);
            Require(t.Offset>=0&&t.Categories is >=0 and <128&&t.Sort is >=-1 and <=6&&t.Difference is >=0 and <=1500000&&
                t.Search is { Length:<=4096 } &&t.Selected?.Length is not >32767&&t.Sheet?.Length is not >32767&&
                t.Blend is >=0 and <=100&&t.Tolerance is >=0 and <=255&&t.Image is "Pair" or "Overlay" or "Difference"&&
                t.Group is "Functions" or "Variables" or "Modules" or "Sections"&&
                Enum.IsDefined(t.LeftEncoding)&&Enum.IsDefined(t.RightEncoding));
            ValidateRule(t.Rules);
        }
    }
    static void Validate(WorkspaceState state)
    {
        Require(state is { Format:1, Sessions.Length:<=MaxSessions, Rules.Length:<=MaxRules });
        foreach(var x in state.Sessions)Validate(x);
        foreach(var x in state.Rules)ValidateRule(x);
        if(state.Last!=null)Validate(state.Last);
        Require(state.Sessions.Select(s=>s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==state.Sessions.Length);
        Require(state.Rules.Select(r=>r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==state.Rules.Length);
    }
    static T Read<T>(string path) where T:class
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length>Limit)throw new InvalidDataException("会话文件超过 4 MiB。");
        try{return JsonSerializer.Deserialize<T>(stream,Json)??throw new InvalidDataException("会话文件为空。");}
        catch(JsonException ex){throw new InvalidDataException("会话文件无法解析。",ex);}
    }
    static void Write<T>(string path,T value,bool overwrite)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if(bytes.Length>Limit)throw new InvalidDataException("会话数据超过 4 MiB，请减少保存的内容。");
        var temp=Path.Combine(Path.GetDirectoryName(path)!,$".fluentdiff-{Guid.NewGuid():N}.tmp");
        try
        {
            using(var s=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){s.Write(bytes);s.Flush(true);}
            File.Move(temp,path,overwrite);
        }
        finally { if(File.Exists(temp))File.Delete(temp); }
    }

    public static CompareSession Import(string path)
    {
        var session=Read<CompareSession>(path);
        Validate(session);
        return session;
    }
    public static void Export(string path,CompareSession session)
    {
        Validate(session);
        string full=Path.GetFullPath(path);
        if(!full.EndsWith(".fluentdiff",StringComparison.OrdinalIgnoreCase)||full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new ArgumentException("请选择扩展名为 .fluentdiff 的新文件。");
        Write(full,session,false);
    }
    public WorkspaceState Load()
    {
        if(!File.Exists(_file))return new([],[]);
        var state=Read<WorkspaceState>(_file);
        Validate(state);
        return state;
    }
    void Change(Func<WorkspaceState,WorkspaceState> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        using var gate=new FileStream(_file+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        var state=change(Load());
        Validate(state);
        Write(_file,state,true);
    }
    public void Save(CompareSession session,bool replace=false)
    {
        Validate(session);
        Change(s=>{
            if(!replace&&s.Sessions.Any(x=>Same(x.Name,session.Name)))throw new IOException("同名会话已存在，请更换名称。");
            var list=s.Sessions.Where(x=>!Same(x.Name,session.Name)).Prepend(session).ToArray();
            if(list.Length>MaxSessions)throw new IOException($"最多保存 {MaxSessions} 个会话，请先移除不需要的会话。");
            return s with { Sessions=list };
        });
    }
    public void SaveRule(CompareRules rule,bool replace=false)
    {
        ValidateRule(rule);
        if(CompareRules.Presets.Any(x=>Same(x.Name,rule.Name)))throw new ArgumentException("内置规则名称已保留，请为自定义规则另取名称。");
        Change(s=>{
            if(!replace&&s.Rules.Any(x=>Same(x.Name,rule.Name)))throw new IOException("规则名称已存在，请更换名称。");
            var list=s.Rules.Where(x=>!Same(x.Name,rule.Name)).Prepend(rule).ToArray();
            if(list.Length>MaxRules)throw new IOException($"最多保存 {MaxRules} 个规则组。");
            return s with { Rules=list };
        });
    }
    public void DeleteSession(string name)=>Change(s=>s with{Sessions=s.Sessions.Where(x=>!Same(x.Name,name)).ToArray()});
    public void DeleteRule(string name)=>Change(s=>s with{Rules=s.Rules.Where(x=>!Same(x.Name,name)).ToArray()});
    public void SetRemember(bool value)=>Change(s=>s with{Remember=value,Last=value?s.Last:null});
    public void Checkpoint(CompareSession session)
    {
        if(!Load().Remember)return;
        Change(s=>s.Remember?s with {Last=session}:s);
    }
}
