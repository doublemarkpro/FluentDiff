using FluentDiff.Engineering;
using Microsoft.UI.Text;
using static FluentDiff.Ui;

namespace FluentDiff;

public sealed partial class CompareView
{
    enum FileModeChoice { Text, Binary, Large, Firmware, Map, Image, Archive, Table, Json, Xml }
    FileModeChoice _mode;
    bool _autoMode=true;
    bool InEngineering=>_page==Page.File&&_mode is not (FileModeChoice.Text or FileModeChoice.Image);
    bool DocumentMode=>_mode is FileModeChoice.Archive or FileModeChoice.Table or FileModeChoice.Json or FileModeChoice.Xml;
    int _engineeringStart;
    static string ModeName(FileModeChoice mode)=>mode switch
    {
        FileModeChoice.Text=>"文本", FileModeChoice.Binary=>"二进制", FileModeChoice.Large=>"大文件",
        FileModeChoice.Firmware=>"固件地址", FileModeChoice.Image=>"图片", FileModeChoice.Archive=>"压缩包",
        FileModeChoice.Table=>"表格", FileModeChoice.Json=>"JSON 结构", FileModeChoice.Xml=>"XML 结构", _=>"MAP 分析"
    };

    static bool HexFile(string path)=>Path.GetExtension(path).ToLowerInvariant() is ".hex" or ".ihex" or ".ihx" or ".h86";
    static bool BinFile(string path)=>Path.GetExtension(path).Equals(".bin",StringComparison.OrdinalIgnoreCase);
    static bool WithinBinaryLimit(string left,string right)=>
        new FileInfo(left).Length<=BinaryDifference.MaxBytes&&new FileInfo(right).Length<=BinaryDifference.MaxBytes;

    static FileModeChoice DetectMode(string? left,string? right)
    {
        if((left==null||ImageComparisonView.Supports(left))&&(right==null||ImageComparisonView.Supports(right))
            &&(left!=null||right!=null))return FileModeChoice.Image;
        if(left==null||right==null)return FileModeChoice.Text;
        var a=Path.GetExtension(left).ToLowerInvariant();
        var b=Path.GetExtension(right).ToLowerInvariant();
        static bool Table(string ext)=>ext is ".csv" or ".tsv" or ".xlsx" or ".xlsm" or ".xls" or ".xlsb";
        if(Table(a)&&Table(b))return FileModeChoice.Table;
        if(a==".json"&&b==".json")return FileModeChoice.Json;
        if(a==".xml"&&b==".xml")return FileModeChoice.Xml;
        if(ArchiveComparer.Supports(left)&&ArchiveComparer.Supports(right))return FileModeChoice.Archive;
        if(a==".map"&&b==".map")return FileModeChoice.Map;
        if(HexFile(left)&&(HexFile(right)||BinFile(right))||HexFile(right)&&BinFile(left))
            return FileModeChoice.Firmware;
        if(a==b&&a is ".bin" or ".elf" or ".axf" or ".exe" or ".dll" or ".o" or ".obj" or ".uf2")
            return FileModeChoice.Binary;
        return FileModeChoice.Text;
    }
    void SetupEngineering()
    {
        var menu=new MenuFlyout();
        foreach(var mode in Enum.GetValues<FileModeChoice>())
        {
            var item=new MenuFlyoutItem{Text=ModeName(mode)};
            item.Click+=(_,_)=>{
                if(_work!=null||BlockReplacement())return;
                _autoMode=false;_mode=mode;_only=false;ResetDocumentOptions();ResetLargeOptions();
                ShowComparison();
            };
            menu.Items.Add(item);
        }
        ModeButton.Flyout=menu;
        SetupReports();
    }
    void ResetEngineering()
    {
        _autoMode=true;_mode=FileModeChoice.Text;_leftBase=_rightBase=0;_group=MapGroup.Functions;
        ResetDocumentOptions();
        ResetLargeOptions();
        ClearImages(reset:true);
        ClearEngineeringResult();
    }
    void ClearEngineeringResult()
    {
        EngineeringRows.ItemsSource=null;
        _large=null;_largePage=null;_largeExcerpt=null;_excerptDiff=null;
        _document=null;_documentRows=[];_documentGroups=[];
        _bytes=null;_byteRows=null;_rangeIndex=-1;_cursor=null;
        _maps=null;_allDeltas=[];_deltas=[];_changeIndices=[];_resultIndex=-1;_engineeringStart=0;
        EngineeringHeader.Children.Clear();Metrics.Children.Clear();EngineeringExtras.Children.Clear();
        EngineeringDetail.Text="";
    }
    async Task LoadEngineering(CancellationToken token)
    {
        Display(Page.File);
        EngineeringEmpty.Text=Status.Text="正在读取并比较…";
        EngineeringEmpty.Visibility=Visibility.Visible;
        string left=_left!,right=_right!;
        try
        {
            if(_mode==FileModeChoice.Large)
                await LoadLarge(left,right,token);
            else if(DocumentMode)
                await LoadDocument(left,right,token);
            else if(_mode==FileModeChoice.Map)
                await LoadMaps(left,right,token);
            else
                await LoadBytes(left,right,token);
            token.ThrowIfCancellationRequested();
            FocusView();
        }
        finally
        {
            if(_work?.Token==token&&_bytes==null&&_maps==null&&_document==null&&_large==null)
                EngineeringEmpty.Text="未获得比较结果，可切换比较方式或按 F5 重试";
        }
    }
    void EngineeringActions()
    {
        Actions.Children.Add(Ui.Button(_fromFolder?"返回目录":"返回","\uE72B",Back));
        if(_mode==FileModeChoice.Large){LargeActions();return;}
        bool map=_mode==FileModeChoice.Map;
        if(map)
        {
            foreach(var group in Enum.GetValues<MapGroup>())
            {
                var button=Ui.Button(GroupTitle(group),"",()=>ChooseMapGroup(group));
                if(group==_group)button.Background=A.Selection;
                Actions.Children.Add(button);
            }
        }
        if(_mode==FileModeChoice.Table)
        {
            var key=Ui.Button("首列对齐",_widthMode<2?"":"\uE8AB",ToggleTableKey,"第 1 行为表头，按首列唯一值对齐其余行");
            if(_byKey)key.Background=A.Selection;
            Actions.Children.Add(key);
        }
        var only=Ui.Button("仅看差异",_widthMode<2?"":"\uE8FD",ToggleOnly,"仅看差异 (Ctrl+D)");
        if(_only)only.Background=A.Selection;
        Actions.Children.Add(only);
        Search.Visibility=Visibility.Visible;
        Search.PlaceholderText=map?"筛选名称":DocumentMode?"查找路径或值":"十六进制地址";
        if(!map&&!DocumentMode)Nav.Children.Add(Ui.Button("定位","",SearchEngineering,"跳到十六进制地址 (Enter)"));
        _counter.MaxWidth=_widthMode<2?84:155;
        Nav.Children.Add(_counter);
        Nav.Children.Add(Ui.Button("","\uE74A",()=>StepEngineering(-1),"上一处差异 (F7)"));
        Nav.Children.Add(Ui.Button("","\uE74B",()=>StepEngineering(1),"下一处差异 (F8)"));
        UpdateEngineeringCounter();
    }
    void UpdateEngineeringCounter()
    {
        int total=_bytes?.RangeCount??_changeIndices.Length;
        int selected=_bytes!=null?_rangeIndex:Array.BinarySearch(_changeIndices,_resultIndex);
        _counter.Text=total==0?"0 处":selected<0?$"共 {total:N0} 处":$"{selected+1:N0} / {total:N0}";
        ToolTipService.SetToolTip(_counter,_counter.Text);
    }
    void RefreshEngineering()
    {
        EngineeringRows.Background=A.Paper;
        EngineeringEmpty.Foreground=EngineeringDetail.Foreground=A.Detail;
        EngineeringFooter.Background=EngineeringHeader.Background=A.Header;
        Metrics.Background=A.Frame;
        EngineeringFooter.BorderBrush=EngineeringHeader.BorderBrush=A.Border;
        if(!InEngineering)return;
        FileActions();
        if(_large!=null)RenderLarge();
        else if(_document!=null)RenderDocument();
        else if(_maps!=null)RenderMaps();
        else if(_bytes!=null)RenderBytes();
    }
    void ResizeEngineering()
    {
        if(!InEngineering)return;
        if(_large!=null)RenderLarge();
        else if(_document!=null)RenderDocument();
        else if(_bytes!=null&&_bytesPerLine!=DesiredWidth)ReindexBytes(_only);
        else if(_bytes!=null)RenderBytes();
        else if(_maps!=null)RenderMaps();
    }
    void ToggleEngineeringOnly()
    {
        if(_work!=null)return;
        if(_large!=null){ChangeLargeView(_largeCursor,!_only,_largeText);return;}
        if(_document!=null){_only=!_only;FileActions();FilterDocument();return;}
        if(_bytes!=null)ReindexBytes(!_only);
        else if(_maps!=null){_only=!_only;FileActions();FilterMap();}
    }
    void StepEngineering(int dir)
    {
        if(_large!=null)StepLarge(dir);
        else if(_bytes!=null)StepBytes(dir);
        else if(_maps!=null||_document!=null)StepResult(dir);
    }
    void SearchEngineering()
    {
        if(_large!=null)FindLargeOffset();
        else if(_bytes!=null)GoToAddress();
        else if(_document!=null){_debounce.Stop();FilterDocument();}
        else if(_maps!=null){_debounce.Stop();FilterMap();}
    }
    int EngineeringCount=>_large!=null?LargeCount:_document!=null?_documentRows.Length:_byteRows?.Count??_deltas.Length;
    void TurnEngineeringPage(int direction)
    {
        if(_large!=null&&!_only){TurnLargePage(direction);return;}
        int next=_engineeringStart+PageSize*direction;
        if(next<0||next>=EngineeringCount)return;
        if(_large!=null){ChangeLargeView(_large.Ranges[next].Offset,true,_largeText);return;}
        if(_document!=null){_resultIndex=next;UpdateDocumentDetail();}
        FillEngineeringPage(next,true);
    }
    void FillEngineeringPage(int index,bool reveal)
    {
        int count=EngineeringCount;
        index=Math.Clamp(index,0,Math.Max(0,count-1));
        _engineeringStart=index/PageSize*PageSize;
        var rows=Enumerable.Range(_engineeringStart,Math.Min(PageSize,count-_engineeringStart)).ToArray();
        EngineeringRows.ItemsSource=null;
        EngineeringRows.ItemsSource=rows;
        PageLabel(_engineeringStart,count);
        EngineeringEmpty.Visibility=Visible(count==0);
        if(reveal&&count>0)
            DispatcherQueue.TryEnqueue(()=>{
                if(InEngineering&&_engineeringStart==rows[0]&&index<EngineeringCount)
                    EngineeringRows.ScrollIntoView(index,ScrollIntoViewAlignment.Leading);
            });
    }
    // Keep the scroll position while moving between nearby differences.
    void MarkEngineering(int index,bool reveal)
    {
        if(index<_engineeringStart||index>=_engineeringStart+PageSize){FillEngineeringPage(index,true);return;}
        if(EngineeringRows.ItemsPanelRoot is Panel panel)
            foreach(var item in panel.Children.OfType<ListViewItem>())
                if(item.Content is int i&&FindChild<Grid>(item,"EngineeringRow") is Grid row)
                    HighlightRow(row,i);
        if(reveal)EngineeringRows.ScrollIntoView(index);
    }
    void HighlightRow(Grid row,int i)
    {
        bool current=_byteRows is {} rows?i<rows.Count&&_cursor is uint address&&
            rows.AddressAt(i)==address/(uint)_bytesPerLine*(uint)_bytesPerLine:i==_resultIndex;
        row.Background=current?A.Selection:i%2==0?A.Paper:A.Stripe;
        row.BorderBrush=A.Accent;
        row.BorderThickness=new(current?3:0,0,0,0);
        row.Padding=new(current?0:3,0,0,0);
    }
    void OnEngineeringBind(FrameworkElement sender,DataContextChangedEventArgs args)
    {
        if(sender is not Grid host)return;
        host.Children.Clear();
        if(args.NewValue is not int index||index<0||index>=EngineeringCount)return;
        Grid row=_large!=null?LargeLine(index):_document!=null?DocumentLine(index):_bytes!=null?ByteLine(index):MapLine(index);
        row.Name="EngineeringRow";
        HighlightRow(row,index);
        row.PointerEntered+=(_,_)=>row.Background=A.Hover;
        row.PointerExited+=(_,_)=>HighlightRow(row,index);
        host.Children.Add(row);
    }
    Grid MetricCard(int side)
    {
        var card=Metrics.At(Columns(0,-1),side);
        card.Background=A.Paper;card.CornerRadius=new(7);
        card.Padding=new(13,8,13,8);card.BorderBrush=A.Border;card.BorderThickness=new(1);
        return card;
    }
    static TextBlock StrongLabel(string s,double size=14,SolidColorBrush? brush=null)
    {
        var label=Label(s,size,brush);
        label.FontWeight=FontWeights.SemiBold;
        return label;
    }
}
