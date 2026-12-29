using FluentDiff.Core;

internal static class WorkspaceTests
{
    static void Check(bool test){if(!test)throw new Exception("Workspace validation failed");}
    static void Reject(Action operation)
    {
        try{operation();}
        catch(Exception e) when(e is InvalidDataException or IOException or ArgumentException){return;}
        throw new Exception("Invalid workspace was accepted.");
    }
    public static Task RunAsync()
    {
        var dir=Directory.CreateTempSubdirectory("FluentDiff-library-");
        try
        {
            var store=new WorkspaceStore(dir.FullName);
            var other=new WorkspaceStore(dir.FullName);
            string L=Path.Combine(dir.FullName,"左 侧"),R=Path.Combine(dir.FullName,"右侧");
            var rule=new CompareRules("源码规则",true,true,true,false,@"[0-9]{3}","*.cs;*.h","obj/");
            var first=new CompareTab("Folders",L,R,rule,HideBuild:true,Categories:10,Search:"板",Selected:"板/文件.h");
            var session=new CompareSession("工程开发",1,[first,new("Three",L,R,rule,L+".base"),
                new("Text",L,R,rule,LeftEncoding:TextCodec.Gbk,OnlyChanges:true),
                new("Image",L,R,rule,Image:"Overlay",Blend:65),new("Git",L,"source/中文.txt",rule),
                new("Firmware",L,R,rule,LeftAddress:uint.MaxValue),
                new("Large",L,R,rule,Offset:(long)uint.MaxValue+80,Excerpt:true),
                new("Table",L,R,rule,OnlyChanges:true,ByKey:true,Sheet:"参数",Difference:5),
                new("Archive",L,R,rule,Sheet:"Core"),new("Json",L,R,rule,Search:"cfg"),
                new("Xml",L,R,rule,Search:"@id")],DateTimeOffset.UtcNow);
            store.Checkpoint(session);
            Check(store.Load().Last==null&&!File.Exists(Path.Join(dir.FullName,"workspace.json")));
            store.SaveRule(rule);
            other.Save(session);
            var state=store.Load();
            Check(state.Sessions.Single().Tabs.SequenceEqual(session.Tabs)&&state.Sessions[0].Active==1&&state.Rules.Single()==rule);
            Reject(()=>other.Save(session));
            Reject(()=>other.SaveRule(rule));
            Reject(()=>store.SaveRule(CompareRules.Presets[0]));
            other.SaveRule(rule with{IgnoreCase=false},true);
            Check(!store.Load().Rules.Single().IgnoreCase);
            store.SetRemember(true);other.Checkpoint(session);
            Check(store.Load().Last!.Name==session.Name);
            store.SetRemember(false);
            Check(other.Load().Last==null);
            string path=Path.Combine(dir.FullName,"demo.fluentdiff");
            WorkspaceStore.Export(path,session);
            Reject(()=>WorkspaceStore.Export(path,session));
            Check(WorkspaceStore.Import(path).Tabs.SequenceEqual(session.Tabs));
            Reject(()=>store.Save(session with {Active=session.Tabs.Length},true));
            Reject(()=>store.Save(session with {Active=-1},true));
            Reject(()=>store.Save(session with{Tabs=[first with{Kind="Large",Offset=-1}],Active=0},true));
            Reject(()=>other.Save(session with{Format=2},true));
            Reject(()=>store.Save(session with{Tabs=[first with{Kind="Execute"}],Active=0},true));
            Reject(()=>store.Save(session with{Tabs=[first with{Kind="Git",Right="../escape"}],Active=0},true));
            Reject(()=>store.Save(session with{Tabs=[first with{Right="relative"}],Active=0},true));
            Reject(()=>store.Save(session with{Tabs=[first with{Rules=rule with{IgnorePattern="["}}],Active=0},true));
            Check(store.Load().Sessions.Single().Tabs.SequenceEqual(session.Tabs));
            store.DeleteRule(rule.Name);
            Check(other.Load().Sessions[0].Tabs[0].Rules==rule);
            other.DeleteSession(session.Name);
            Check(store.Load().Sessions.Length==0);
            File.WriteAllText(path,"{ \"Format\":1, \"Tabs\":[null] }");
            Reject(()=>WorkspaceStore.Import(path));
            string statePath=Path.Join(dir.FullName,"workspace.json");
            File.WriteAllText(statePath,"{");
            Reject(()=>store.Save(session));
            Check(File.ReadAllText(statePath)=="{");
        }
        finally {dir.Delete(true);}
        return Task.CompletedTask;
    }
}
