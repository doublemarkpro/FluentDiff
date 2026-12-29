using System.Globalization;
using static FluentDiff.Ui;

namespace FluentDiff;

public sealed partial class CompareView
{
    LargeComparison? _large;
    LargePage? _largePage;
    LargeTextPage? _largeExcerpt;
    TextComparison? _excerptDiff;
    long _largeCursor=-1;
    bool _largeText;
    long LargeLength=>_large==null?0:Math.Max(_large.LeftSize,_large.RightSize);
    const int HexWindow=4096, TextWindow=480;
    int WindowBytes=>_largeText?TextWindow:HexWindow;
    int LargeCount=>_only?_large!.Ranges.Count:_largeText?_excerptDiff?.Rows.Count??0:
        _largePage==null?0:(Math.Max(_largePage.Left.Length,_largePage.Right.Length)+_bytesPerLine-1)/_bytesPerLine;

    static bool LikelyLargeText(string path)=>Path.GetExtension(path).ToLowerInvariant() is
        ".txt" or ".log" or ".md" or ".c" or ".h" or ".cpp" or ".cs" or ".ini" or ".py" or ".js" or ".sql" or ".yaml" or ".yml";
    void ResetLargeOptions(){_largeCursor=-1;_largeText=false;}

    async Task LoadLarge(string left,string right,CancellationToken token)
    {
        var bar=new ProgressBar{Minimum=0,Maximum=1,VerticalAlignment=VerticalAlignment.Center,Height=6};
        Grid.SetColumnSpan(bar,2);Metrics.Children.Add(bar);
        var progress=new Progress<double>(fraction=>{
            if(_work?.Token!=token||_large!=null||token.IsCancellationRequested)return;
            bar.Value=fraction;
            Status.Text=$"大文件分块核验　{fraction:P0}";
        });
        var data=await Task.Run(()=>LargeComparison.Compare(left,right,progress,token),token);
        token.ThrowIfCancellationRequested();
        Metrics.Children.Clear();
        _large=data;
        var address=_largeCursor<0&&data.Ranges.Count!=0?data.Ranges[0].Offset:Math.Max(_largeCursor,0);
        try{await ShowLarge(data,address,_only,_largeText,token);}
        catch{_large=null;throw;}
    }
    void LargeActions()
    {
        var ranges=Ui.Button("差异区间",_widthMode==2?"\uE8FD":"",ToggleOnly,"区间列表与内容预览 (Ctrl+D)");
        if(_only)ranges.Background=A.Selection;
        Actions.Children.Add(ranges);
        var text=Ui.Button("文本片段",_widthMode==2?"\uE8A5":"",()=>ChangeLargeView(_largeCursor,false,!_largeText||_only),
            "按偏移对照附近文本，切换后可返回十六进制");
        if(!_only&&_largeText)text.Background=A.Selection;
        Actions.Children.Add(text);
        Search.Visibility=Visibility.Visible;
        Search.PlaceholderText="十六进制偏移";
        Nav.Children.Add(Ui.Button("定位","",FindLargeOffset,"输入十六进制偏移 (Enter)"));
        _counter.MaxWidth=_widthMode==0?64:132;
        Nav.Children.Add(_counter);
        Nav.Children.Add(Ui.Button("","\uE74A",()=>StepLarge(-1),"上一处差异 (F7)"));
        Nav.Children.Add(Ui.Button("","\uE74B",()=>StepLarge(1),"下一处差异 (F8)"));
        LargeCounter();
    }

    // Binary search for the first indexed range ending at or after this offset.
    int LargeIndex(long offset)
    {
        var ranges=_large!.Ranges;
        int lo=0,hi=ranges.Count;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(ranges[mid].Offset+ranges[mid].Length<=offset)lo=mid+1;
            else hi=mid;
        }
        return lo;
    }
    void StepLarge(int direction)
    {
        if(_large is not {Ranges.Count:>0} data||Working)return;
        int i=LargeIndex(_largeCursor);
        if(direction<0)i--;
        else if(i<data.Ranges.Count&&data.Ranges[i].Offset<=_largeCursor)i++;
        i=direction switch{-2=>0,2=>data.Ranges.Count-1,_=>Math.Clamp(i,0,data.Ranges.Count-1)};
        ChangeLargeView(data.Ranges[i].Offset,_only,_largeText);
    }
    void FindLargeOffset()
    {
        if(_large==null||Working)return;
        string input=Search.Text.Trim();
        if(input.StartsWith("0x",StringComparison.OrdinalIgnoreCase))input=input[2..];
        if(!long.TryParse(input,NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out long offset)||offset<0||offset>=LargeLength)
        {AlertUser("请输入两侧文件范围内的十六进制偏移。");return;}
        ChangeLargeView(offset,false,_largeText);
    }
    void TurnLargePage(int direction)
    {
        long page=_largeCursor/WindowBytes+direction;
        if(page>=0&&page<=Math.Max(0,LargeLength-1)/WindowBytes)
            ChangeLargeView(page*WindowBytes,false,_largeText);
    }
    void ChangeLargeView(long address,bool only,bool text)
    {
        if(Working||_large is not {} data)return;
        Run(token=>ShowLarge(data,address,only,text,token));
    }

    async Task ShowLarge(LargeComparison data,long address,bool only,bool text,CancellationToken token)
    {
        address=Math.Clamp(address,0,Math.Max(0,LargeLength-1));
        LargePage? page=null;
        LargeTextPage? excerpt=null;
        TextComparison? diff=null;
        if(only&&data.Ranges.Count>0)address=data.Ranges[Math.Min(LargeIndex(address),data.Ranges.Count-1)].Offset;
        if(!only)
        {
            if(text)
            {
                try
                {
                    var offset=address/TextWindow*TextWindow;
                    excerpt=await Task.Run(()=>data.ReadText(offset,TextWindow,token:token),token);
                    diff=await Task.Run(()=>TextComparer.Compare(excerpt.Left,excerpt.Right,token:token),token);
                }
                catch(InvalidDataException)
                {
                    text=false;excerpt=null;
                    if(!token.IsCancellationRequested)AlertUser("当前片段无法按文本解码，已使用十六进制显示。");
                }
            }
            if(!text)page=await Task.Run(()=>data.ReadPage(address/HexWindow*HexWindow,HexWindow,token),token);
        }
        token.ThrowIfCancellationRequested();
        _largeCursor=address;_largePage=page;_largeExcerpt=excerpt;_excerptDiff=diff;_only=only;_largeText=text;
        FileActions();RenderLarge();
    }
    void LargeCounter()
    {
        if(_large is not {} data){_counter.Text="";return;}
        int i=LargeIndex(_largeCursor);
        bool selected=i<data.Ranges.Count&&data.Ranges[i].Offset<=_largeCursor;
        _counter.Text=selected?$"{i+1:N0} / {data.Ranges.Count:N0}":$"{data.Ranges.Count:N0} 处";
        ToolTipService.SetToolTip(_counter,_counter.Text);
        string hint=selected?$"　区间 0x{data.Ranges[i].Offset:X} – 0x{data.Ranges[i].Offset+data.Ranges[i].Length-1:X}　{data.Ranges[i].Length:N0} B":"";
        EngineeringDetail.Text=$"偏移 0x{_largeCursor:X8}"+hint;
        ToolTipService.SetToolTip(EngineeringDetail,EngineeringDetail.Text);
    }
    void SelectLargeLine(int index,long offset)
    {
        if(_large==null||Working)return;
        _resultIndex=index;_largeCursor=offset;LargeCounter();MarkEngineering(index,false);
    }
    void RenderLarge()
    {
        if(_large is not {} data)return;
        _bytesPerLine=DesiredWidth;
        EngineeringHeader.Children.Clear();EngineeringExtras.Children.Clear();Metrics.Children.Clear();
        for(int side=0;side<2;side++)
        {
            var card=MetricCard(side);
            var stack=card.At(new StackPanel{Spacing=4,VerticalAlignment=VerticalAlignment.Center},0);
            string title=side==0?"左侧":"右侧";
            long length=side==0?data.LeftSize:data.RightSize;
            stack.Children.Add(StrongLabel($"{title}   ·   {length:N0} B"));
            stack.Children.Add(Label(NameOf((side==0?_left:_right)!),12,A.Detail));
            var kind=_only?"区间索引":_largeExcerpt is {} e?side==0?e.LeftEncoding:e.RightEncoding:"HEX";
            card.At(StrongLabel(kind,13,A.Accent),1);
        }
        int index=0;
        if(_only)
        {
            index=Math.Min(LargeIndex(_largeCursor),Math.Max(0,LargeCount-1));
            if(LargeCount>0)EngineeringExtras.Children.Add(Ui.Button("查看内容","\uE8A5",()=>ChangeLargeView(_largeCursor,false,_largeText)));
        }
        else if(_largeExcerpt!=null)
        {
            index=_largeExcerpt.FindRow(_excerptDiff!,_largeCursor);
            EngineeringExtras.Children.Add(Label("按字节分段 · 片段内行号",12,A.Detail));
        }
        else if(_largePage!=null)
        {
            index=(int)(_largeCursor-_largePage.Offset)/_bytesPerLine;
            EngineeringExtras.Children.Add(Label("十六进制偏移",12,A.Detail));
        }
        _resultIndex=LargeCount==0?-1:index;
        EngineeringHeader.Children.Add(LargeLine(-1));
        EngineeringEmpty.Text=_only?"未检测到差异区间":"两侧内容为空";
        FillEngineeringPage(index,index>=12);
        if(!_only)
        {
            long pages=LargeLength==0?1:(LargeLength-1)/WindowBytes+1;
            long current=_largeCursor/WindowBytes;
            PageControls.Visibility=Visible(pages>1);
            PageNumber.Text=$"{current+1:N0} / {pages:N0} 页";
            PageLeft.IsEnabled=current>0;PageRight.IsEnabled=current+1<pages;
        }
        string cap=data.RangeCount>data.Ranges.Count?"　导航仅含前 10 万个区间":"";
        Status.Text=$"大文件　{data.DifferentBytes:N0} 个差异字节 · {data.RangeCount:N0} 个区间{cap}";
        ToolTipService.SetToolTip(Status,Status.Text);
        LargeCounter();
    }
    Grid LargeLine(int index)
    {
        if(!_only&&_largeExcerpt==null)return ByteLine(index);
        bool header=index<0;
        var grid=_only?Columns(84,0,0,0):Columns(0,0);
        if(!header)grid.Height=A.RowHeight;
        else grid.Padding=new(3,0,0,0);
        if(_only)
        {
            var r=header?null:_large!.Ranges[index];
            string[] cells=r==null?["序号","起始偏移","结束偏移","长度"]:
                [$"{index+1:N0}",$"0x{r.Offset:X8}",$"0x{r.Offset+r.Length-1:X8}",$"{r.Length:N0} B"];
            for(int i=0;i<cells.Length;i++)
            {
                var value=grid.At(Label(cells[i],13,header||i==0?A.Detail:i==3?A.Modified:A.Text),i);
                value.Margin=new(14,0,6,0);
                if(!header&&i is 1 or 2)value.FontFamily=_mono;
            }
            if(r!=null)
            {
                grid.Tapped+=(_,_)=>SelectLargeLine(index,r.Offset);
                grid.DoubleTapped+=(_,_)=>ChangeLargeView(r.Offset,false,_largeText);
            }
            return grid;
        }
        var row=header?null:_excerptDiff!.Rows[index];
        for(int side=0;side<2;side++)
        {
            bool left=side==0;
            var half=grid.At(Columns(48,0),side);
            if(!left){half.BorderThickness=new(1,0,0,0);half.BorderBrush=A.Border;}
            if(row==null)
            {
                half.At(Label((left?"左侧":"右侧")+$"片段　0x{_largeExcerpt!.Offset:X8}",13,A.Detail),1);continue;
            }
            var number=left?row.LeftNumber:row.RightNumber;
            if(number==0)continue;
            if(row.Kind!=TextChange.Equal)half.Background=left?_minus:_plus;
            var ln=half.At(Label(number.ToString(),12,A.Detail),0);
            ln.HorizontalAlignment=HorizontalAlignment.Center;
            var text=half.At(Label(left?row.Left:row.Right,13),1);
            text.FontFamily=_mono;text.IsTextSelectionEnabled=true;
            ToolTipService.SetToolTip(text,text.Text);
        }
        return grid;
    }
    static DiffReport LargeReport(string left,string right,LargeComparison data)=>new("大文件比较",left,right,DateTimeOffset.Now,
        "按偏移逐字节核验，统计覆盖完整文件。明细仅列前 100,000 个连续差异区间。",
        new KeyValuePair<string,string>[] {new("左侧字节",data.LeftSize.ToString()),new("右侧字节",data.RightSize.ToString()),
         new("差异字节",data.DifferentBytes.ToString()),new("区间总数",data.RangeCount.ToString())},
        new ReportTable[] {new("差异区间",new[]{"起始偏移","结束偏移","长度 (B)"},data.Ranges.Select(r=>
            (IReadOnlyList<string>)new[]{$"0x{r.Offset:X}",$"0x{r.Offset+r.Length-1:X}",r.Length.ToString()}))});
}
