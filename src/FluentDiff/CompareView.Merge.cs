using Microsoft.UI.Xaml.Automation;
using static FluentDiff.Ui;

namespace FluentDiff;

public sealed partial class CompareView
{
    MergeSession? _merge;
    TextFileSnapshot? _docL, _docR;
    bool? _editingLeft;
    bool _rescan, _changingText;
    string? _sampleCopies;
    string _editorBaseline="";
    Button _editL=null!, _editR=null!, _saveL=null!, _saveR=null!;
    Button? _undo, _redo;
    bool EditingText => _editingLeft.HasValue;
    TextBox ActiveEditor => _editingLeft==true ? LeftEditor : RightEditor;
    bool Dirty => _merge is {LeftDirty:true} or {RightDirty:true};
    string DirtyLabel => _merge?.LeftDirty==true ? _merge.RightDirty?"两侧":"左侧" : "右侧";
    internal bool IsSaving { get; private set; }
    internal bool HasChanges => InBatch?_planDirty||Working:ThreeDirty || Dirty || _changingText || (EditingText && ActiveEditor.Text!=_editorBaseline);

    internal async Task<bool> CanLeaveAsync()
    {
        if(IsSaving)return false;
        if(InSync)return await DiscardPlanAsync();
        if(!HasChanges)return true;
        if(InBatch)return await _window.AskAsync("关闭批量比较？","尚未保存的清单或正在运行的任务将被放弃。","放弃并关闭")==ContentDialogResult.Primary;
        return await _window.AskAsync("放弃未保存的更改？",
            $"{Caption.TrimStart('●',' ')} 中的更改尚未保存。放弃后将无法撤销。","放弃更改")==ContentDialogResult.Primary;
    }
    bool BlockReplacement()
    {
        if(_closed||IsSaving)return true;
        if(InThree||_window.MergeTool)return true;
        if(InBatch)return Working;
        if(InSync){AlertUser("请先返回目录，或按 Ctrl+N 新建比较。");return true;}
        if(!Dirty&&!EditingText&&!_changingText)return false;
        AlertUser("请先完成编辑并保存，或返回后放弃更改。也可以按 Ctrl+N 新建比较。");
        return true;
    }
    public void OpenMergeSample()
    {
        try
        {
            // A real, writable pair for trying Save without altering the packaged examples.
            _sampleCopies=Path.Join(Path.GetTempPath(),"FluentDiff","Merge-"+Path.GetRandomFileName()[..8]);
            Directory.CreateDirectory(_sampleCopies);
            string Copy(string version)
            {
                string dest=Path.Join(_sampleCopies,"config-v"+version+".h");
                File.Copy(Path.Join(AppContext.BaseDirectory,"Samples","Sensor_v"+version,"Core","config.h"),dest);
                return dest;
            }
            LoadPaths(Copy("1.8"),Copy("1.9"));
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
    void SetupMerge()
    {
        Button Command(StackPanel panel,string label,string glyph,bool left,Action click)
        {
            var target=label+(left?"左侧":"右侧");
            var button=Ui.Button(label,glyph,click,target+(label=="编辑"?"文本":" (Ctrl+S)"));
            AutomationProperties.SetName(button,target);
            panel.Children.Add(button);
            return button;
        }
        _editL=Command(EditActionsL,"编辑","\uE70F",true,()=>BeginEdit(true));
        _saveL=Command(EditActionsL,"保存","\uE74E",true,()=>SaveSide(true));
        _editR=Command(EditActionsR,"编辑","\uE70F",false,()=>BeginEdit(false));
        _saveR=Command(EditActionsR,"保存","\uE74E",false,()=>SaveSide(false));
        SetMergeActions();
    }
    void SetMergeActions()
    {
        MergeActions.Children.Clear();
        if(EditingText)
        {
            var apply=Ui.Button("应用编辑","\uE73E",()=>ApplyEditor(false),"应用编辑并重新比较 (Ctrl+Enter)");
            apply.Background=A.Selection;
            MergeActions.Children.Add(apply);
            MergeActions.Children.Add(Ui.Button("取消编辑","\uE711",EscapeEditor));
            return;
        }
        void Add(string name,string icon,bool left,bool all,string help)
        {
            var b=Ui.Button(name,icon,()=>MergeBlocks(left,all),help);
            if(all&&_widthMode==0&&b.Content is StackPanel panel&&panel.Children.Last() is TextBlock title)
                title.Text=name[..^1];
            b.Tag=all;
            if(!all)b.Background=A.Selection;
            MergeActions.Children.Add(b);
        }
        Add("全部到左侧","",true,true,"用右侧替换左侧的全部差异块，保留忽略项");
        Add("复制到左侧","\uE72B",true,false,"将当前差异块从右侧复制到左侧 (Alt+←)");
        MergeActions.Children.Add(new Border{Height=18,Width=1,Background=A.Border,Margin=new(3,0,3,0)});
        Add("复制到右侧","\uE72A",false,false,"将当前差异块从左侧复制到右侧 (Alt+→)");
        Add("全部到右侧","",false,true,"用左侧替换右侧的全部差异块，保留忽略项");
    }
    void AddHistoryActions(bool small)
    {
        Button History(string title,string icon,string shortcut,bool undo)
        {
            var button=Ui.Button(small?"":title,icon,()=>HistoryStep(undo),title+" ("+shortcut+")");
            AutomationProperties.SetName(button,title);
            button.IsEnabled=_work==null&&!IsSaving&&(undo?_merge!.CanUndo:_merge!.CanRedo);
            Nav.Children.Add(button);
            return button;
        }
        _undo=History("撤销","\uE7A7","Ctrl+Z",true);
        _redo=History("重做","\uE7A6","Ctrl+Y",false);
        Nav.Children.Add(new Border{Width=1,Height=17,Margin=new(6,0,6,0),Background=A.Border});
    }
    void ClearMerge()
    {
        if(EditingText)EndEditor();
        _merge=null;_docL=_docR=null;_undo=_redo=null;
        _changingText=false;
        RefreshMerge();
    }
    void EnableMergeActions()
    {
        bool ready=_work==null&&!IsSaving;
        foreach(var button in MergeActions.Children.OfType<Button>())
            button.IsEnabled=ready&&(EditingText||_comparison is {Hunks.Count:>0}&&(button.Tag is true||HasSelectedBlock));
    }
    void RefreshMerge()
    {
        RefreshRulesButton();
        if(InThree){RefreshThreeState();return;}
        bool active=_merge!=null,editing=EditingText;
        bool free=_work==null&&!IsSaving;
        bool open=free&&!editing&&!Dirty;
        SwapButton.IsEnabled=free&&!editing&&!InSync;
        ModeButton.IsEnabled=ToolsButton.IsEnabled=CodecL.IsEnabled=CodecR.IsEnabled=open;
        ExportButton.IsEnabled=free&&!editing&&HasReport;
        LeftPath.IsReadOnly=RightPath.IsReadOnly=_paste||editing||Dirty||IsSaving||_changingText||InSync;
        PickLeft.IsEnabled=PickRight.IsEnabled=!editing&&!Dirty&&!IsSaving&&!_changingText;
        RefreshButton.IsEnabled=_page!=Page.Input&&!editing&&!IsSaving&&!_changingText;
        EditActionsL.Visibility=EditActionsR.Visibility=Visible(active&&!editing);
        MergeActions.Visibility=Visible(active);
        if(active)EnableMergeActions();
        StateLabel.Text=IsSaving?"保存中":editing?"编辑中":Dirty?"未保存":active?"可编辑":"只读";
        StateIcon.Glyph=active?"\uE70F":"\uE72E";
        StateLabel.Foreground=StateIcon.Foreground=Dirty||editing?A.Accent:A.Detail;
        SyncAvailability();
        FileHeader.Padding=editing?new(0):new(3,0,15,0);
        AlignedLines.Visibility=Visible(!editing);
        TextEditors.Visibility=Visible(editing);
        if(_merge is not {} session)return;
        if(_undo!=null)_undo.IsEnabled=free&&session.CanUndo;
        if(_redo!=null)_redo.IsEnabled=free&&session.CanRedo;
        _editL.IsEnabled=_editR.IsEnabled=free;
        _saveL.IsEnabled=free&&(session.LeftDirty||_docL==null);
        _saveR.IsEnabled=free&&(session.RightDirty||_docR==null);
        _saveL.Background=session.LeftDirty?A.Selection:null;
        _saveR.Background=session.RightDirty?A.Selection:null;
        void Header(bool left,TextFileSnapshot? doc,bool dirty,TextBlock label,TextBox box)
        {
            string side=left?"左侧":"右侧";
            string name=doc!=null?NameOf(doc.Path):_paste?side+"文本":"此侧不存在";
            label.Text=(dirty?"●  ":"")+name+(_editingLeft==left?"  ·  编辑中":"");
            label.Foreground=dirty||_editingLeft==left?A.Accent:A.Text;
            if(editing)
            {
                box.IsReadOnly=_editingLeft!=left||!free;
                box.Background=_editingLeft==left?A.Paper:A.Header;
                box.Foreground=_editingLeft==left?A.Text:A.Detail;
            }
        }
        Header(true,_docL,session.LeftDirty,FileL,LeftEditor);
        Header(false,_docR,session.RightDirty,FileR,RightEditor);
        if(editing){Pan.Visibility=PageControls.Visibility=Visibility.Collapsed;EditorHint();}
    }
    void MergeBlocks(bool left,bool all)
    {
        if(EditingText||_comparison is not {Hunks.Count:>0} c||!all&&!HasSelectedBlock)return;
        int hunk=_hunk;
        Recompare(m=>{if(all)m.CopyAll(c,left);else m.CopyHunk(c,hunk,left);},advance:!all);
    }
    void HistoryStep(bool undo)
    {
        if(EditingText||_merge==null||!(undo?_merge.CanUndo:_merge.CanRedo))return;
        Recompare(m=>{if(undo)m.Undo();else m.Redo();});
    }
    static TextComparison CompareSession(MergeSession m,TextFileSnapshot? l,TextFileSnapshot? r,
        bool paste,TextOptions options,CancellationToken token)
    {
        var diff=TextComparer.Compare(m.Left,m.Right,options,token);
        return Describe(diff,m,l,r,paste);
    }
    static TextComparison Describe(TextComparison diff,MergeSession m,TextFileSnapshot? l,TextFileSnapshot? r,bool paste)
    {
        string missing=paste?"文本":"缺失";
        return diff with {
            BytesEqual=m.LeftDirty||m.RightDirty ? null : l!=null&&r!=null ? l.BytesEqual(r) : paste ? null : false,
            LeftEncoding=l?.EncodingName??missing,RightEncoding=r?.EncodingName??missing
        };
    }

    // Stage both the mutation and its alignment. Cancellation or validation
    // failure leaves the last rendered pair and its undo cursor intact.
    void Recompare(Action<MergeSession> mutate,TextOptions? rules=null,bool swap=false,bool advance=false,bool? save=null,CompareRules? profile=null)
    {
        if(_merge is not {} original||_comparison is not {} before||_work!=null||IsSaving)return;
        int old=_hunk,anchor=before.Hunks.Count==0?0:before.Hunks[old];
        var options=rules??_textOptions;
        bool paste=_paste;
        var (l,r)=swap?(_docR,_docL):(_docL,_docR);
        if(swap)options=options with {LeftEncoding=options.RightEncoding,RightEncoding=options.LeftEncoding};
        Run(async token=>{
            _changingText=true;
            RefreshMerge();
            Status.Text="正在重新比较…";
            var m=original.Fork();
            var (diff,measure)=await Task.Run(()=>{
                mutate(m);
                token.ThrowIfCancellationRequested();
                var result=CompareSession(m,l,r,paste,options,token);
                return (result,MeasureRows(result,token));
            },token);
            token.ThrowIfCancellationRequested();
            if(EditingText)EndEditor();
            _merge=m;_comparison=diff;_docL=l;_docR=r;_textOptions=options;
            if(profile!=null)SetRules(profile);
            else if(rules!=null)SyncRuleToggles();
            if(swap)
            {
                (_left,_right)=(_right,_left);
                (_leftBase,_rightBase)=(_rightBase,_leftBase);
                if(paste)SwapPasteInputs();
            }
            SetTextPaths();
            (_longest,_blockEnds)=measure;
            _find=-1;
            _hunk=diff.Hunks.Count==0?0:advance?Math.Min(old,diff.Hunks.Count-1):NearestBlock(diff,anchor);
            InfoL.Text=diff.LeftLineEnding=="无"?"无换行":diff.LeftLineEnding;
            InfoR.Text=diff.RightLineEnding=="无"?"无换行":diff.RightLineEnding;
            FileActions();RenderText();SetPan();Jump(_hunk);
            _window.RenderTabs();FocusView();
            DispatcherQueue.TryEnqueue(()=>{
                if(_closed||_merge!=m||EditingText||!HasSelectedBlock)return;
                Lines.ScrollIntoView(diff.Hunks[_hunk]);
            });
            if(save.HasValue)DispatcherQueue.TryEnqueue(()=>{if(_merge==m&&!_closed)SaveSide(save.Value);});
        });
    }
    void SetTextPaths()
    {
        LeftPath.Text=_left??(_paste?"左侧文本":"此侧不存在");
        RightPath.Text=_right??(_paste?"右侧文本":"此侧不存在");
        CodecL.Content=_comparison!.LeftEncoding+"  ⌄";
        CodecR.Content=_comparison.RightEncoding+"  ⌄";
        CodecL.Visibility=Visible(!_paste&&_left!=null);
        CodecR.Visibility=Visible(!_paste&&_right!=null);
    }
}
