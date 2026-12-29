using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    ThreeWayMerge? _three;
    string[] _threeNames=[];
    string _threeName="";
    string? _targetPath;
    TextFileSnapshot? _target;
    GitConflict? _gitFile;
    bool _written, _needsSave, _staged;
    bool InThree=>_page==Page.Three;
    bool ThreeDirty=>_three!=null&&(_manualThree||(_written?_needsSave:_three.CanUndo));

    void SetupThree()
    {
        Advanced.Children.Add(Ui.Button("三方比较","\uE8FD",()=>ChooseThree("","",""),"选择基准、本地和传入文件"));
        Advanced.Children.Add(Ui.Button("Git 冲突","\uE8AD",ChooseRepo,"从 Git 索引读取冲突版本"));
        Advanced.Children.Add(Ui.Button("三方示例","\uE8F1",OpenThreeDemo));
        ThreeLines.ItemClick+=(_,e)=>{if(e.ClickedItem is ThreeRow row)SelectThree(row.Block,false);};
        WholeResult.Click+=(_,_)=>{if(FreeThree||_staged){_wholeThree=!_wholeThree;ShowResult();}};
    }

    void ClearThree()
    {
        _three=null;_rowsThree=[];_startsThree=[];_changesThree=[];_threeNames=[];
        _targetPath=null;_target=null;_gitFile=null;_badgeHost=null;
        _written=_staged=_needsSave=_manualThree=_wholeThree=false;
        ThreeLines.ItemsSource=null;
        ResultText.Text="";
    }

    TextBox InputPath(StackPanel panel,string caption,string path,bool folder=false)
    {
        var row=Columns(0,-1);
        var box=row.At(new TextBox{Text=path,PlaceholderText=folder?"工作树目录":"文件路径",IsSpellCheckEnabled=false,
            IsTextPredictionEnabled=false,MinWidth=320},0);
        AutomationProperties.SetName(box,caption);
        var browse=row.At(Ui.Button("","\uE8B7",async ()=>{
            try
            {
                if(folder)
                {
                    if(await new FolderPicker(_window.AppWindow.Id).PickSingleFolderAsync() is {} selected)box.Text=selected.Path;
                }
                else
                {
                    var picker=new FileOpenPicker(_window.AppWindow.Id);
                    picker.FileTypeFilter.Add("*");
                    if(await picker.PickSingleFileAsync() is {} file)box.Text=file.Path;
                }
            }
            catch(Exception e){AlertUser(e.Message);}
        },"选择"+caption),1);
        browse.Margin=new(6,0,0,0);
        panel.Children.Add(StrongLabel(caption,13));panel.Children.Add(row);
        return box;
    }

    async void ChooseThree(string basis,string local,string remote)
    {
        if(_window.MergeTool||_page!=Page.Home||Working)return;
        var content=new StackPanel{Spacing=8};
        var b=InputPath(content,"基准 · 共同祖先",basis);
        var l=InputPath(content,"本地 · 当前版本",local);
        var r=InputPath(content,"传入 · 合并来源",remote);
        content.Children.Add(Label("三个源文件保持只读，合并结果可另存为新文件。",13,A.Detail));
        if(await _window.AskContentAsync("三方比较",content,"开始比较")==ContentDialogResult.Primary)
            OpenThree(b.Text,l.Text,r.Text);
    }

    async void ChooseRepo()
    {
        if(_window.MergeTool||Working)return;
        var content=new StackPanel{Spacing=9};
        var path=InputPath(content,"Git 仓库",Directory.Exists(LeftPath.Text)?LeftPath.Text:"",true);
        content.Children.Add(new TextBlock{TextWrapping=TextWrapping.Wrap,Text="从索引读取未合并的文本文件。保存后可单独确认暂存。请仅打开你信任的仓库。",Foreground=A.Detail});
        if(await _window.AskContentAsync("Git 冲突",content,"查找冲突")==ContentDialogResult.Primary)
            OpenGit(path.Text);
    }

    static string CleanPath(string path)
    {
        string value=path.Trim().Trim('"');
        return value.Length==0?throw new ArgumentException("请填写完整的路径。"):Path.GetFullPath(value);
    }
    internal void OpenGit(string root,string? relative=null)
    {
        if(_window.MergeTool)return;
        Run(async token=>{
            Status.Text="正在读取 Git 冲突索引…";
            var conflicts=await GitConflicts.ListAsync(CleanPath(root),token);
            token.ThrowIfCancellationRequested();
            if(conflicts.Length==0){Status.Text="此 Git 仓库没有未合并的条目";return;}
            GitConflict? item;
            if(relative==null)
            {
                var panel=new StackPanel{Spacing=8};
                panel.Children.Add(Label(conflicts[0].Root,12,A.Detail));
                var list=new ListView{MaxHeight=288,MinWidth=350,SelectionMode=ListViewSelectionMode.Single};
                foreach(var entry in conflicts)
                {
                    var line=Label((entry.Supported?"":"[需在 Git 处理]  ")+entry.RelativePath,14,entry.Supported?A.Text:A.Detail);
                    ToolTipService.SetToolTip(line,entry.RelativePath);
                    list.Items.Add(line);
                }
                list.SelectedIndex=Math.Max(0,Array.FindIndex(conflicts,x=>x.Supported));
                panel.Children.Add(list);
                panel.Children.Add(Label("支持文本修改和双方新增。删除冲突、链接及子模块请在 Git 处理。",12,A.Detail));
                Status.Text=$"发现 {conflicts.Length} 项 Git 冲突";
                if(await _window.AskContentAsync("选择 Git 冲突",panel,"打开三方比较")!=ContentDialogResult.Primary||list.SelectedIndex<0)return;
                item=conflicts[list.SelectedIndex];
            }
            else item=conflicts.FirstOrDefault(c=>c.RelativePath.Equals(relative.Replace('\\','/'),StringComparison.Ordinal));
            if(item==null)throw new ArgumentException("未找到指定的冲突文件，请使用相对于仓库根目录的路径。");
            if(!item.Supported)throw new InvalidDataException("当前冲突无法使用文本编辑器处理，请使用 Git 解决。");
            var input=await GitConflicts.ReadAsync(item,token);
            string LabelFor(string? id)=>id==null?"空基准":Path.GetFileName(item.RelativePath)+"  ·  "+id[..7];
            await BeginThree(input.Base,input.Local,input.Remote,[LabelFor(item.LocalId),LabelFor(item.BaseId),LabelFor(item.RemoteId)],
                Path.GetFileName(item.FilePath),item.FilePath,input.Target,item,token);
        });
    }

    internal void InvalidTool()
    {
        Display(Page.Three);
        ThreePanel.Visibility=Visibility.Collapsed;
        Status.Text="关闭窗口将向 Git 返回取消";
        AlertUser("调用格式为 FluentDiff.exe --mergetool BASE LOCAL REMOTE MERGED");
    }

    internal void OpenThree(string basis,string local,string remote,string? output=null)
    {
        if(_window.MergeTool)InvalidTool();
        Run(async token=>{
            Status.Text="正在读取三方文件…";
            var b=await TextFileSnapshot.LoadAsync(CleanPath(basis),token:token);
            var l=await TextFileSnapshot.LoadAsync(CleanPath(local),token:token);
            var r=await TextFileSnapshot.LoadAsync(CleanPath(remote),token:token);
            string? dest=output==null?null:CleanPath(output);
            var target=dest!=null&&File.Exists(dest)?await TextFileSnapshot.LoadAsync(dest,token:token):null;
            if(target!=null&&(b.SameFile(target)||l.SameFile(target)||r.SameFile(target)))
                throw new InvalidDataException("结果文件不能与任一输入文件相同。");
            await BeginThree(b.Content,l.Content,r.Content,[l.Path,b.Path,r.Path],Path.GetFileName(dest??l.Path),dest,target,null,token);
        });
    }

    internal void OpenThreeDemo()
    {
        if(_window.MergeTool||Working)return;
        const string basis="""
            // Sensor board · runtime settings
            #pragma once
            #define DEVICE_ID       0x42
            #define LOG_LEVEL       INFO

            // ADC
            #define SAMPLE_HZ       1000
            #define BUFFER_SIZE     256
            #define ADC_CHANNELS    4
            // Serial transport
            #define UART_BAUD       115200
            #define UART_TIMEOUT    50
            #define WATCHDOG_MS     1000
            """;
        var local=basis.Replace("INFO","DEBUG").Replace("SAMPLE_HZ       1000","SAMPLE_HZ       2000").Replace("256","512").Replace("115200","460800");
        var remote=basis.Replace("SAMPLE_HZ       1000","SAMPLE_HZ       4000").Replace("256","1024").Replace("115200","921600").Replace("WATCHDOG_MS     1000","WATCHDOG_MS     3000");
        Run(token=>BeginThree(basis,local,remote,["board.h  ·  feature/adc","board.h  ·  common","board.h  ·  release/2.0"],
            "board.h",null,null,null,token));
    }

    async Task BeginThree(string basis,string local,string remote,string[] paths,string title,string? dest,
        TextFileSnapshot? target,GitConflict? item,CancellationToken token)
    {
        Status.Text="正在对齐三方差异…";
        var (merge,rows,starts)=await Task.Run(()=>{
            var session=ThreeWayMerge.Compare(basis,local,remote,token);
            var lines=AlignThree(session,out var offsets,token);
            return (session,lines,offsets);
        },token);
        token.ThrowIfCancellationRequested();
        ClearData();
        _three=merge;_rowsThree=rows;_startsThree=starts;
        _changesThree=merge.Blocks.Where(x=>x.Kind!=ThreeKind.Equal).Select(x=>x.Index).ToArray();
        _threeNames=paths;_threeName=title;
        _targetPath=dest;_target=target;_gitFile=item;
        _currentThree=merge.Blocks.FirstOrDefault(x=>x.Kind==ThreeKind.Conflict)?.Index??_changesThree.FirstOrDefault();
        Display(Page.Three);
        RefreshThreeTheme();
        if(merge.IsCoarse)AlertUser("差异过大，部分内容按整段比较。请检查完整结果后再保存。");
        FocusView();
    }

    async void SaveThree()
    {
        if(!FreeThree||_three==null||_three.Unresolved>0||(_written&&!_needsSave))return;
        if(_window.SyncRunning){AlertUser("请等待目录同步结束。");return;}
        try
        {
            string result=_three.Result();
            string? path=_targetPath??await NewFilePath("合并结果","保存三方合并结果。");
            if(path==null)return;
            if(_target!=null)
            {
                string action=_window.MergeTool?"保存并退出，随后由 Git 处理。":_gitFile!=null?"仅更新工作树，暂存需要另行确认。":"";
                if(await _window.AskAsync("保存合并结果？",$"将覆盖 {path}，并在同一目录保留原文件备份。\n\n{action}","覆盖并保存")!=ContentDialogResult.Primary)return;
            }
            IsSaving=true;RefreshThreeState();
            if(_gitFile!=null)await GitConflicts.VerifyAsync(_gitFile);
            if((_gitFile!=null||_window.MergeTool)&&_target!=null)
            {
                // Git stores LF blobs even when checkout uses CRLF.
                var original=_target.Content;
                if(original.Contains("\r\n")&&!original.Replace("\r\n","").AsSpan().ContainsAny('\r','\n'))
                    result=EditorText(result).Replace("\n","\r\n");
            }
            _target=_target==null?await TextFileSnapshot.CreateAsync(path,result):await _target.SaveAsync(result);
            _targetPath=_target.Path;_written=true;_needsSave=false;
            Alert.Visibility=Visibility.Collapsed;
            if(_window.MergeTool){_window.FinishTool(true);return;}
        }
        catch(Exception ex){AlertUser(ex.Message);}
        finally{IsSaving=false;if(!_closed){RefreshThreeState();_window.RenderTabs();}}
    }

    async void StageThree()
    {
        if(!FreeThree||!_written||ThreeDirty||_gitFile==null||_target==null||_window.SyncRunning)return;
        if(await _window.AskAsync("暂存解决结果？",$"仅对以下文件执行 git add。暂存后此页将转为只读，不会创建提交。\n\n{_gitFile.FilePath}","确认暂存")!=ContentDialogResult.Primary)return;
        try
        {
            IsSaving=true;RefreshThreeState();
            await GitConflicts.StageAsync(_gitFile,_target);
            _staged=true;Alert.Visibility=Visibility.Collapsed;
        }
        catch(Exception ex){AlertUser(ex.Message);}
        finally{IsSaving=false;RefreshThreeState();ShowResult();}
    }
}
