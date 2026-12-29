using Microsoft.Windows.Storage.Pickers;
using Microsoft.UI.Xaml.Automation;
using Windows.System;
using static FluentDiff.Ui;

namespace FluentDiff;

public sealed partial class CompareView
{
    // ChangesConflictDialog in FluentGit 2432653 uses two CodeBoxes and a
    // read-only reference. Here either box can be the editable result. Keep
    // native editor undo separate from the history of committed edits.
    const int EditorLimit=4*1024*1024;
    static string EditorText(string text)=>text.Replace("\r\n","\n").Replace('\r','\n');
    void BeginEdit(bool left,int? row=null)
    {
        if(_merge is not {} m||_comparison==null||EditingText||_work!=null||IsSaving)return;
        if(Math.Max(m.Left.Length,m.Right.Length)>EditorLimit)
        {
            AlertUser("任一侧超过 419 万字符时不打开全文编辑器。仍可按差异块合并、撤销和保存。");
            return;
        }
        try
        {
            LeftEditor.Text=m.Left;
            RightEditor.Text=m.Right;
            if(EditorText(LeftEditor.Text)!=EditorText(m.Left)||EditorText(RightEditor.Text)!=EditorText(m.Right))
                throw new InvalidDataException("编辑器无法完整显示这组文本。请改用按差异块合并。");
            _editingLeft=left;
            _editorBaseline=ActiveEditor.Text;
            _debounce.Stop();
            Search.Visibility=CopyActions.Visibility=Alert.Visibility=Visibility.Collapsed;
            SetTextPaths();
            SetMergeActions();FileActions();RefreshMerge();_window.RenderTabs();
            int index=row??(_comparison.Hunks.Count>0?_comparison.Hunks[_hunk]:0);
            var diff=_comparison;
            DispatcherQueue.TryEnqueue(()=>{
                if(_closed||!EditingText||diff!=_comparison||Visibility!=Visibility.Visible)return;
                int Offset(bool side,TextBox box)
                {
                    int pos=0;
                    int newline=box.Text.Contains("\r\n",StringComparison.Ordinal)?2:1;
                    for(int i=0;i<index;i++)
                    {
                        var r=diff.Rows[i];
                        if((side?r.LeftNumber:r.RightNumber)!=0)
                            pos+=(side?r.Left:r.Right).Length+newline;
                    }
                    return Math.Min(pos,box.Text.Length);
                }
                ActiveEditor.Focus(FocusState.Programmatic);
                LeftEditor.Select(Offset(true,LeftEditor),0);
                RightEditor.Select(Offset(false,RightEditor),0);
            });
        }
        catch(Exception ex)
        {
            EndEditor();FileActions();RefreshMerge();AlertUser(ex.Message);
        }
    }
    void EditorHint()
    {
        ChangeInfo.Text="Ctrl+Enter 应用　·　Ctrl+S 保存";
        ToolTipService.SetToolTip(ChangeInfo,ChangeInfo.Text);
        Status.Text="编辑"+(_editingLeft==true?"左侧":"右侧")+"　应用后重新比较，保存前不会写入磁盘";
        ToolTipService.SetToolTip(Status,Status.Text);
    }
    void EndEditor()
    {
        _editingLeft=null;
        _editorBaseline=LeftEditor.Text=RightEditor.Text="";
        SetMergeActions();
    }
    void CancelEditor()
    {
        if(!EditingText||_work!=null||IsSaving)return;
        EndEditor();
        FileActions();RefreshMerge();UpdateBlock();RenderStatus();SetPan();
        PageLabel(_lineStart,_shown.Length);
        _window.RenderTabs();FocusView();
    }
    async void EscapeEditor()
    {
        if(_work!=null){_work.Cancel();return;}
        if(ActiveEditor.Text==_editorBaseline||await _window.AskAsync("取消本次编辑？","将放弃尚未应用的输入，保留之前已应用的修改。","放弃更改")==ContentDialogResult.Primary)
            CancelEditor();
    }
    void ApplyEditor(bool save)
    {
        if(_editingLeft is not bool left||_work!=null||IsSaving)return;
        var text=ActiveEditor.Text;
        if(text==_editorBaseline)
        {
            CancelEditor();
            if(save)SaveSide(left);
            return;
        }
        Recompare(m=>m.EditNormalized(left,text),save:save?left:null);
    }
    bool HandleMergeKey(VirtualKey key,bool ctrl,bool shift,bool alt,TextBox? focus)
    {
        if(EditingText)
        {
            if(key==VirtualKey.Escape)EscapeEditor();
            else if(ctrl&&key==VirtualKey.Enter)ApplyEditor(false);
            else if(ctrl&&!shift&&key==VirtualKey.S)ApplyEditor(true);
            else return false; // TextBox handles editing and its local Ctrl+Z / Ctrl+Y.
            return true;
        }
        if(ctrl&&!shift&&key==VirtualKey.S){SaveCurrent();return true;}
        if(focus is {IsReadOnly:false})
        {
            if(!alt)return false;
            if(focus!=Search&&(LeftPath.Text!=(_left??"此侧不存在")||RightPath.Text!=(_right??"此侧不存在")))return false;
        }
        if(alt&&!ctrl&&key is VirtualKey.Left or VirtualKey.Right)MergeBlocks(key==VirtualKey.Left,false);
        else if(ctrl&&key is VirtualKey.Z or VirtualKey.Y)HistoryStep(key==VirtualKey.Z&&!shift);
        else return false;
        return true;
    }
    async void SaveCurrent()
    {
        if(_merge is not {} m||_work!=null||IsSaving)return;
        bool a=m.LeftDirty,b=m.RightDirty;
        if(!a&&!b){a=_docL==null;b=_docR==null;}
        if(!a&&!b)return;
        if(a&&b)
        {
            var answer=await _window.AskAsync("选择保存目标","每次只保存一侧。另一侧的内容会保留在当前比较中。","保存左侧","保存右侧");
            if(answer==ContentDialogResult.None)return;
            a=answer==ContentDialogResult.Primary;
        }
        SaveSide(a);
    }
    async Task<string?> NewFilePath(string side,string info)
    {
        var panel=new StackPanel{Spacing=10};
        panel.Children.Add(new TextBlock{Text=info+"\n新文件使用 UTF-8（无 BOM），保存后切换到新路径。已有文件不会被覆盖。",TextWrapping=TextWrapping.Wrap});
        var row=Columns(0,-1);
        var input=row.At(new TextBox{PlaceholderText="完整文件路径",IsTextPredictionEnabled=false,IsSpellCheckEnabled=false},0);
        AutomationProperties.SetName(input,"新文件路径");
        var error=Label("",13,A.Error);
        error.TextWrapping=TextWrapping.Wrap;
        var browse=row.At(Ui.Button("浏览…","\uE8B7",async ()=>{
            try
            {
                var picker=new FileSavePicker(_window.AppWindow.Id){DefaultFileExtension=".txt",SuggestedFileName="FluentDiff-"+side+".txt"};
                picker.FileTypeChoices.Add("文本文件",[".txt"]);
                picker.FileTypeChoices.Add("源码文件",[".c",".h",".cpp",".cs",".json",".md",".xml",".ini"]);
                if(await picker.PickSaveFileAsync() is {} chosen)input.Text=chosen.Path;
            }
            catch(Exception ex){error.Text=ex.Message;}
        }),1);
        browse.Margin=new(6,0,0,0);
        panel.Children.Add(row);panel.Children.Add(error);
        var answer=await _window.AskContentAsync("另存"+side+"文件",panel,"确认保存");
        if(answer!=ContentDialogResult.Primary)return null;
        string path=input.Text.Trim().Trim('"');
        if(!Path.IsPathFullyQualified(path))throw new ArgumentException("请输入完整的新文件路径。");
        return path;
    }
    async void SaveSide(bool left)
    {
        if(_window.SyncRunning){AlertUser("请等待正在执行的目录同步完成。");return;}
        if(_merge is not {} m||_comparison is not {} c||_closed||_work!=null||EditingText||IsSaving)return;
        string side=left?"左侧":"右侧";
        var target=left?_docL:_docR;
        if(target!=null&&!(left?m.LeftDirty:m.RightDirty))return;
        IsSaving=true;RefreshMerge();
        Alert.Visibility=Visibility.Collapsed;
        try
        {
            string content=left?m.Left:m.Right;
            string eol=left?c.LeftLineEnding:c.RightLineEnding;
            string info=$"{content.Length:N0} 个字符　换行符 {eol}"+(content.Length==0?"\n注意，保存后文件将为空。":"");
            bool same=_docL!=null&&_docR!=null&&_docL.SameFile(_docR);
            if(same||target is {IsReadOnly:true} or {HasMultipleLinks:true})
            {
                info+=(same?"\n两侧指向同一文件。":"\n目标只读或含硬链接。")+"请选择新路径。";
                target=null;
            }
            if(target!=null)
            {
                var answer=await _window.AskAsync("保存"+side+"文件？",
                    $"{target.Path}\n\n{info}\n按原编码 {target.EncodingName} 写入，保留原 BOM 设置。原文件将在同一目录备份为 .bak 文件。","确认保存","另存为…");
                if(answer==ContentDialogResult.None)return;
                if(answer==ContentDialogResult.Secondary)target=null;
            }
            string? path=target?.Path??await NewFilePath(side,info);
            if(path==null)return;
            Busy.IsActive=true;Busy.Visibility=Visibility.Visible;
            Status.Text="正在保存"+side+"文件…";
            var saved=target==null?await TextFileSnapshot.CreateAsync(path,content):await target.SaveAsync(content);
            if(target==null)
                _textOptions=left?_textOptions with{LeftEncoding=TextCodec.Auto}:_textOptions with{RightEncoding=TextCodec.Auto};
            if(left){_docL=saved;_left=saved.Path;}else{_docR=saved;_right=saved.Path;}
            _rescan|=_fromFolder;
            m.MarkSaved(left);
            _comparison=Describe(c,m,_docL,_docR,_paste);
            SetTextPaths();
            ModeButton.Visibility=Visible(!_paste&&_left!=null&&_right!=null);
            RenderStatus();
            Status.Text+="　已保存"+side+(saved.BackupPath==null?"":"，备份 "+NameOf(saved.BackupPath));
            ToolTipService.SetToolTip(Status,saved.BackupPath??saved.Path);
            _window.RenderTabs();
        }
        catch(Exception ex)
        {
            RenderStatus();
            AlertUser(side+"保存未完成。"+ex.Message+(target==null?"":" 可再次点保存，选择「另存为…」。"));
            if(ex is not (IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException))App.Log(ex);
        }
        finally
        {
            IsSaving=false;
            Busy.IsActive=false;Busy.Visibility=Visibility.Collapsed;
            RefreshMerge();
        }
    }
}
