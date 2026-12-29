using Microsoft.UI.Xaml.Automation;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class MainWindow
{
    internal void OpenDocuments(CompareView first)
    {
        string FilePath(string version,string file)=>Path.Join(AppContext.BaseDirectory,"Samples","Documents",version,file);
        foreach(var file in new[]{"Sensors.xlsx","Channels.csv","Firmware.zip","Device.json","Board.xml"})
        {
            var view=file=="Sensors.xlsx"?first:NewTab();
            if(view==first)
                view.RestoreTab(new("Table",FilePath("v1.8",file),FilePath("v1.9",file),
                    CompareRules.Presets[0],OnlyChanges:true,ByKey:true));
            else view.LoadPaths(FilePath("v1.8",file),FilePath("v1.9",file));
        }
        ActivateView(first);
    }

    internal void OpenEntryText(string left,string right,string entry,CompareRules rules)
    {
        var view=NewTab();
        view.SetRules(rules);
        view.LoadEntryText(left,right,entry);
    }

    internal async Task ShowValueAsync(FrameworkElement content)
    {
        if(_dialog||_current?._toolsDialog==true)return;
        _dialog=true;
        try
        {
            await new ContentDialog{XamlRoot=Root.XamlRoot,RequestedTheme=A.Theme,Title="项目详情",
                Content=content,CloseButtonText="关闭"}.ShowAsync();
        }
        catch(Exception ex){App.Log(ex);}
        finally{_dialog=false;}
    }
}

public sealed partial class CompareView
{
    DocumentDiff? _document;
    DocumentRow[] _documentRows=[];
    string[] _documentGroups=[];
    string? _sheet,_entryTitle,_entryLeft,_entryRight;
    bool _missingSheet;
    bool _byKey;
    string _documentQuery="";
    int _documentTotal;
    int[] _documentStats=new int[4];

    void ResetDocumentOptions()
    {
        _sheet=null;_byKey=false;_documentQuery="";
    }
    internal void LoadEntryText(string left,string right,string name)
    {
        _entryTitle="包内 · "+NameOf(name);
        // WinUI normalizes newlines in TextBox.Text. Compare the decoded originals
        // until a user edits the corresponding paste field.
        _entryLeft=left;_entryRight=right;
        CompareInput();
    }
    void SwapPasteInputs()
    {
        (LeftInput.Text,RightInput.Text)=(RightInput.Text,LeftInput.Text);
        (_entryLeft,_entryRight)=(_entryRight,_entryLeft);
    }
    void ToggleTableKey()
    {
        if(Working)return;
        _byKey=!_byKey;
        ShowComparison();
    }
    async Task LoadDocument(string left,string right,CancellationToken token)
    {
        var mode=_mode;
        var key=_byKey;
        _changing=true;Search.Text=_documentQuery;_changing=false;
        var (document,groups)=await Task.Run(()=>{
            var result=mode switch
            {
                FileModeChoice.Archive=>ArchiveComparer.Compare(left,right,token),
                FileModeChoice.Table=>TableComparer.Compare(left,right,key,token),
                FileModeChoice.Json=>StructureComparer.Compare(left,right,DocumentKind.Json,token),
                _=>StructureComparer.Compare(left,right,DocumentKind.Xml,token)
            };
            var labels=result.Rows.Select(r=>r.Group).Distinct(StringComparer.Ordinal).ToArray();
            return (result,labels);
        },token);
        token.ThrowIfCancellationRequested();
        _document=document;_documentGroups=groups;
        if(mode is not (FileModeChoice.Table or FileModeChoice.Archive))_sheet=null;
        _missingSheet=_sheet!=null&&!groups.Contains(_sheet);
        FileActions();FilterDocument();
    }

    void FilterDocument()
    {
        if(_document==null)return;
        _documentQuery=Search.Text;
        var query=_documentQuery.Trim();
        bool Match(string? value)=>value?.Contains(query,StringComparison.OrdinalIgnoreCase)==true;
        var rows=new List<DocumentRow>();
        var changes=new List<int>();
        Array.Clear(_documentStats);
        _documentTotal=0;
        foreach(var item in _document.Rows)
        {
            if(_sheet!=null&&item.Group!=_sheet)continue;
            if(_document.Kind==DocumentKind.Archive&&_pathFilter!=null&&!_pathFilter.Matches(item.Path,item.Path.EndsWith('/')))continue;
            if(query.Length>0&&!Match(item.Group)&&!Match(item.Path)&&!Match(item.Left)&&!Match(item.Right)&&!Match(item.Detail))continue;
            _documentTotal++;_documentStats[(int)item.Change]++;
            if(item.Change!=DocumentChange.Same)changes.Add(rows.Count);
            else if(_only)continue;
            rows.Add(item);
        }
        _documentRows=rows.ToArray();_changeIndices=changes.ToArray();
        _resultIndex=changes.Count>0?changes[0]:rows.Count>0?0:-1;
        _engineeringStart=Math.Max(_resultIndex,0)/PageSize*PageSize;
        RenderDocument();
        if(_resultIndex>0)DispatcherQueue.TryEnqueue(()=>{
            if(_documentRows.Length>_resultIndex&&_resultIndex>=0&&_document!=null)
                EngineeringRows.ScrollIntoView(_resultIndex);
        });
    }

    static string ShortValue(string? value)
    {
        if(value==null)return "—";
        if(value.Length==0)return "（空）";
        if(value.Length>360)value=value[..(char.IsHighSurrogate(value[359])?359:360)]+"…";
        return value.Replace("\r\n"," ↵ ").Replace('\n','↵').Replace('\r','↵').Replace('\t','⇥').Replace('\0','␀');
    }

    void RenderDocument()
    {
        if(_document is not {} doc)return;
        Metrics.Children.Clear();EngineeringHeader.Children.Clear();EngineeringExtras.Children.Clear();
        var table=doc.Kind==DocumentKind.Table;
        var archive=doc.Kind==DocumentKind.Archive;
        string title=table?(_byKey?"按首列对齐":"按单元格对齐"):archive?"按路径与内容比较":doc.Kind==DocumentKind.Json?"JSON 节点":"XML 节点";
        var card=MetricCard(0);
        var info=card.At(new StackPanel{Spacing=3,VerticalAlignment=VerticalAlignment.Center},0);
        var heading=new StackPanel{Orientation=Orientation.Horizontal,Spacing=9};
        var icon=Icon(table?"\uE80A":archive?"\uE8B7":"\uE943",16);
        icon.Foreground=A.Accent;
        heading.Children.Add(icon);heading.Children.Add(StrongLabel(title));
        info.Children.Add(heading);
        string summary=archive?"按解压内容核验 SHA-256，路径区分大小写":
            table?doc.Note.Split('·')[0].Trim()+"  ·  "+_documentGroups.Length+" 张工作表  ·  "+(_byKey?"首行为标题":"比较原始值与公式"):doc.Note;
        info.Children.Add(Label(summary,12,A.Detail));
        ToolTipService.SetToolTip(info,doc.Note);
        if((_documentGroups.Length>1||_missingSheet)&&(table||archive))
        {
            string all=table?"全部工作表":"全部目录";
            var labels=new[]{all}.Concat(_documentGroups.Select(s=>s==all?"「"+s+"」":s)).ToList();
            if(_missingSheet)labels.Add("已缺失 · "+_sheet);
            var choose=new ComboBox{Width=_widthMode==0?120:158,FontSize=13,Margin=new(8,0,0,0),
                ItemsSource=labels,SelectedIndex=_missingSheet?labels.Count-1:_sheet==null?0:Array.IndexOf(_documentGroups,_sheet)+1,
                VerticalAlignment=VerticalAlignment.Center};
            AutomationProperties.SetName(choose,table?"工作表":"压缩包目录");
            choose.SelectionChanged+=(_,_)=>{
                if(choose.SelectedIndex<0||choose.SelectedIndex>_documentGroups.Length||_document!=doc||!choose.IsLoaded)return;
                var name=choose.SelectedIndex==0?null:_documentGroups[choose.SelectedIndex-1];
                if(_sheet==name)return;
                _sheet=name;_missingSheet=false;FilterDocument();
            };
            card.At(choose,1);
        }
        var totals=MetricCard(1);
        var strip=totals.At(Columns(0,0,0,0),0);
        int index=0;
        foreach(var state in new[]{DocumentChange.Changed,DocumentChange.LeftOnly,DocumentChange.RightOnly,DocumentChange.Same})
        {
            var box=strip.At(new StackPanel{Spacing=1,VerticalAlignment=VerticalAlignment.Center},index++);
            box.Margin=new(5,0,0,0);
            box.Children.Add(Label(state.Caption(),12,A.Detail));
            box.Children.Add(StrongLabel($"{_documentStats[(int)state]:N0}",16,DocumentColor(state)));
        }
        EngineeringHeader.Children.Add(DocumentLine(-1));
        EngineeringEmpty.Text=_missingSheet?"保存的分组已不存在，请重新选择范围":
            _documentTotal==0?(doc.Rows.Count==0?"两侧没有可比较的项目":"没有符合筛选条件的项目"):"当前范围内没有差异";
        string hint=_documentTotal==doc.Rows.Count?"":$"　已筛选，共 {doc.Rows.Count:N0} 项";
        Status.Text=$"{ModeName(_mode)}　显示 {_documentRows.Length:N0} 项　{_changeIndices.Length:N0} 项差异{hint}";
        ToolTipService.SetToolTip(Status,Status.Text);
        FillEngineeringPage(_engineeringStart,false);
        UpdateDocumentDetail();
    }

    static SolidColorBrush DocumentColor(DocumentChange state)=>state switch
    {
        DocumentChange.Changed=>A.Modified, DocumentChange.LeftOnly=>A.Removed,
        DocumentChange.RightOnly=>A.Added, _=>A.Detail
    };
    Grid DocumentLine(int index)
    {
        bool header=index<0;
        var item=header?null:_documentRows[index];
        bool table=_mode==FileModeChoice.Table,archive=_mode==FileModeChoice.Archive;
        bool detail=table&&_widthMode==2;
        var line=Columns(table?(_widthMode<2?92:135):0,table?(_byKey?0:96):0,82,0,0,detail?190:0);
        if(!table)line.ColumnDefinitions[0].Width=new GridLength(0);
        if(!detail)line.ColumnDefinitions[5].Width=new GridLength(0);
        if(!table)line.ColumnDefinitions[1].Width=new GridLength(1.35,GridUnitType.Star);
        if(header)line.Padding=new(3,0,0,0);else line.Height=A.RowHeight;
        void Field(int col,string title,string? value,SolidColorBrush? color=null)
        {
            var block=line.At(Label(header?title:ShortValue(value),13,header?A.Detail:color??A.Text),col);
            block.Margin=new(13,0,10,0);
            if(!header&&value!=null&&value.Length>12)ToolTipService.SetToolTip(block,ShortValue(value));
        }
        if(table)Field(0,"工作表",item?.Group,A.Detail);
        Field(1,table?_byKey?"首列值 · 列":"单元格":archive?"包内路径":"节点路径",item?.Path);
        Field(2,"结果",item?.Change.Caption(),item==null?null:DocumentColor(item.Change));
        bool changed=item!=null&&item.Change!=DocumentChange.Same;
        Field(3,archive?"左侧大小 · 摘要":"左侧值",item?.Left,item?.Left==null?A.Detail:changed?A.Removed:A.Text);
        Field(4,archive?"右侧大小 · 摘要":"右侧值",item?.Right,item?.Right==null?A.Detail:changed?A.Added:A.Text);
        if(detail)Field(5,"说明",item?.Detail==""?"—":item?.Detail,A.Detail);
        if(item!=null)
        {
            AutomationProperties.SetName(line,ShortValue(item.Path)+"　"+item.Change.Caption());
            bool SelectRow()
            {
                if(index>=_documentRows.Length||!ReferenceEquals(_documentRows[index],item))return false;
                _resultIndex=index;UpdateDocumentDetail();MarkEngineering(index,false);return true;
            }
            line.Tapped+=(_,_)=>SelectRow();
            line.DoubleTapped+=(_,e)=>{if(SelectRow()){e.Handled=true;InspectDocument();}};
        }
        return line;
    }
    DocumentRow? ActiveItem=>_resultIndex>=0&&_resultIndex<_documentRows.Length?_documentRows[_resultIndex]:null;

    void UpdateDocumentDetail()
    {
        UpdateEngineeringCounter();
        EngineeringExtras.Children.Clear();
        EngineeringDetail.Text="";
        if(ActiveItem is not {} item)return;
        string note=item.Detail.Length>0?"　·　"+ShortValue(item.Detail):"";
        EngineeringDetail.Text=ShortValue(item.Path)+"　"+item.Change.Caption()+note;
        ToolTipService.SetToolTip(EngineeringDetail,EngineeringDetail.Text);
        EngineeringExtras.Children.Add(Ui.Button("查看详情","\uE946",InspectDocument,"展开路径和两侧值 (Enter)"));
        if(_document?.Kind==DocumentKind.Archive&&item.Left!=null&&item.Right!=null&&!item.Path.EndsWith('/'))
        {
            var compare=Ui.Button("比较文本","\uE8AB",PreviewEntry,"读取包内文件，在新标签页对照文本");
            compare.Background=A.Selection;
            EngineeringExtras.Children.Add(compare);
        }
    }
    void PreviewEntry()
    {
        if(Working||ActiveItem is not {} item||_left is not {} left||_right is not {} right)return;
        Run(async token=>{
            var texts=await Task.Run(()=>ArchiveComparer.ReadText(left,right,item.Path,token),token);
            token.ThrowIfCancellationRequested();
            _window.OpenEntryText(texts.Left,texts.Right,item.Path,_rules);
        });
    }
    bool OpenFocusedItem()
    {
        var focus=Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot);
        if(focus is ListViewItem { Content:int i } container&&i>=0&&i<_documentRows.Length&&
            EngineeringRows.ContainerFromItem(i)==container)
        {
            _resultIndex=i;UpdateDocumentDetail();MarkEngineering(i,false);
        }
        else if(!ReferenceEquals(focus,EngineeringRows))return false;
        InspectDocument();
        return true;
    }
    async void InspectDocument()
    {
        if(Working||ActiveItem is not {} item)return;
        var panel=new StackPanel{Spacing=9,Width=405};
        void Section(string label,string? value,SolidColorBrush tint)
        {
            panel.Children.Add(StrongLabel(label,13,tint));
            panel.Children.Add(new TextBlock{Text=value switch{null=>"（不存在）",""=>"（空）",_=>value.Replace('\0','␀')},
                IsTextSelectionEnabled=true,TextWrapping=TextWrapping.Wrap,FontSize=14,Foreground=A.Text});
        }
        Section(item.Group+"　·　"+item.Change.Caption(),item.Path,A.Accent);
        if(item.Detail!="")Section("说明",item.Detail,A.Detail);
        Section("左侧",item.Left,A.Removed);Section("右侧",item.Right,A.Added);
        await _window.ShowValueAsync(new ScrollViewer{Content=panel,MaxHeight=395,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
    }
}
