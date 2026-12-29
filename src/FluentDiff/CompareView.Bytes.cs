using FluentDiff.Engineering;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    uint _leftBase,_rightBase;
    uint? _cursor;
    int _rangeIndex=-1,_bytesPerLine=16;
    bool _ascii;
    int DesiredWidth=>_widthMode is 0 or 1?8:16;
    IByteComparison? _bytes;
    ByteRows? _byteRows;
    TextBox _offsetL=OffsetBox("左侧偏移"),_offsetR=OffsetBox("右侧偏移");

    static TextBox OffsetBox(string name)
    {
        var box=new TextBox { Width=128,Height=29,MinHeight=0,MaxLength=10,FontFamily=new("Consolas"),
            FontSize=13,Padding=new(6,3,2,2),VerticalAlignment=VerticalAlignment.Center,IsSpellCheckEnabled=false };
        AutomationProperties.SetName(box,name);
        ToolTipService.SetToolTip(box,"十六进制值。BIN 为起始基址，HEX 为记录地址上的增量。");
        return box;
    }
    void ApplyOffsets()
    {
        if(_mode!=FileModeChoice.Firmware||_work!=null)return;
        try
        {
            (_leftBase,_rightBase)=(FirmwareInput.ParseAddress(_offsetL.Text),FirmwareInput.ParseAddress(_offsetR.Text));
            ShowComparison();
        }
        catch(InvalidDataException ex){AlertUser(ex.Message);}
    }
    async Task LoadBytes(string left,string right,CancellationToken token)
    {
        bool firmware=_mode==FileModeChoice.Firmware;
        _offsetL.Text=$"0x{_leftBase:X8}";_offsetR.Text=$"0x{_rightBase:X8}";
        if(firmware)RenderByteMetrics(null);
        RenderByteExtras();
        IByteComparison bytes=firmware
            ?await FirmwareComparison.ReadAsync(new(left,Offset:_leftBase),new(right,Offset:_rightBase),token)
            :await BinaryDifference.ReadAsync(left,right,token);
        token.ThrowIfCancellationRequested();
        var (rows,width)=await BuildRows(bytes,_only,token);
        _bytes=bytes;_byteRows=rows;_bytesPerLine=width;
        if(bytes.RangeCount>0){_rangeIndex=0;_cursor=bytes.RangeAt(0).Start;}
        RenderBytes();
    }
    async Task<(ByteRows Rows,int Width)> BuildRows(IByteComparison bytes,bool only,CancellationToken token)
    {
        while(true)
        {
            int width=DesiredWidth;
            var rows=await Task.Run(()=>new ByteRows(bytes,width,only,token),token);
            token.ThrowIfCancellationRequested();
            if(width==DesiredWidth)return (rows,width);
        }
    }
    void ReindexBytes(bool only)
    {
        if(_bytes is not {} bytes||_work!=null)return;
        Run(async token=>{
            var (rows,width)=await BuildRows(bytes,only,token);
            _bytesPerLine=width;_byteRows=rows;_only=only;
            if(only&&_rangeIndex<0&&bytes.RangeCount>0){_rangeIndex=0;_cursor=bytes.RangeAt(0).Start;}
            FileActions();RenderBytes();
        });
    }
    void RenderByteExtras()
    {
        EngineeringExtras.Children.Clear();
        if(_mode==FileModeChoice.Firmware)
        {
            EngineeringExtras.Children.Add(Ui.Button("应用偏移","",ApplyOffsets,"应用两侧的十六进制偏移 (Enter)"));
            EngineeringExtras.Children.Add(Ui.Button("归零","",()=>{
                if(_work!=null)return;
                _leftBase=_rightBase=0;ShowComparison();
            }));
        }
        else EngineeringExtras.Children.Add(Label("偏移与数据均为十六进制",12,A.Detail));
    }
    void RenderByteMetrics(IByteComparison? data)
    {
        bool firmware=_mode==FileModeChoice.Firmware;
        string a=_offsetL.Text,b=_offsetR.Text;
        Metrics.Children.Clear();
        for(int col=0;col<2;col++)
        {
            var image=col==0?data?.Left:data?.Right;
            bool hex=HexFile(col==0?_left!:_right!);
            var card=MetricCard(col);
            var text=card.At(new StackPanel{Spacing=3,VerticalAlignment=VerticalAlignment.Center},0);
            string side=col==0?"左侧":"右侧";
            string format=firmware?hex?"Intel HEX":"BIN":"二进制";
            text.Children.Add(StrongLabel($"{side}  ·  {format}"+(image==null?"":$"     {image.Length:N0} B")));
            string extent=image==null?"等待比较":image.FirstAddress!=null?$"0x{image.FirstAddress:X8} – 0x{image.LastAddress:X8}":"空文件";
            if(image?.EntryPoint!=null)extent+=$"    入口 0x{image.EntryPoint:X8}";
            var detail=Label(extent,12,A.Detail);
            ToolTipService.SetToolTip(detail,extent);text.Children.Add(detail);
            if(firmware)
            {
                var offsets=card.At(new StackPanel {Orientation=Orientation.Horizontal,Spacing=7},1);
                if(_widthMode!=0)offsets.Children.Add(Label(hex?"地址增量":"基址",12,A.Detail));
                // A detached WinUI card may retain its TextBox while focus or
                // automation peers are alive. Rebuild from the entered values.
                var box=OffsetBox(side+"偏移");
                if(col==0)_offsetL=box;else _offsetR=box;
                box.Text=col==0?a:b;
                box.Background=A.Input;offsets.Children.Add(box);
            }
        }
    }
    void RenderBytes()
    {
        if(_bytes is not {} data||_byteRows is not {} rows)return;
        bool firmware=_mode==FileModeChoice.Firmware;
        EngineeringHeader.Children.Clear();RenderByteExtras();RenderByteMetrics(data);
        EngineeringHeader.Children.Add(ByteLine(-1));
        EngineeringEmpty.Text=_only?"没有差异字节":"两侧都没有可显示的字节";
        string raw=data.RawEqual?"原始字节相同":"原始字节不同";
        string mapped=firmware?data.ChangedBytes==0?"　映像相同":"　映像不同":"";
        string entry=data.Left.EntryPoint==data.Right.EntryPoint?"":"　入口地址不同";
        Status.Text=$"{raw}{mapped}　{data.ChangedBytes:N0} 个差异字节 · {data.RangeCount:N0} 个区间{entry}";
        ToolTipService.SetToolTip(Status,Status.Text);
        UpdateByteDetail();
        int index=_cursor is uint address?rows.FindRow(address):0;
        FillEngineeringPage(index,index>=12);
    }
    Grid ByteLine(int index)
    {
        bool header=index<0;
        var page=_largePage;
        long offset=header?0:page!=null?page.Offset+index*_bytesPerLine:_byteRows!.AddressAt(index);
        var grid=Columns(0,0);
        if(!header)grid.Height=A.RowHeight-2;
        else grid.Padding=new(3,0,0,0);
        var data=_bytes!;
        byte? At(int i,bool second)
        {
            if(page==null)return data.ByteAt((uint)(offset+i),second);
            var values=second?page.Right:page.Left;
            int position=index*_bytesPerLine+i;
            return position<values.Length?values[position]:null;
        }
        int width=_bytesPerLine;
        var left=new string[width];var right=new string[width];
        static string Hex(byte? b)=>b?.ToString("X2")??"--";
        for(int i=0;i<width;i++)
        {
            if(header)left[i]=right[i]=i.ToString("X2");
            else
            {
                left[i]=Hex(At(i,false));right[i]=Hex(At(i,true));
            }
        }
        Span<char> chars=stackalloc char[16];
        for(int col=0;col<2;col++)
        {
            bool first=col==0;
            double gutter=page!=null&&LargeLength>uint.MaxValue?(_widthMode==0?120:132):_widthMode==0?83:90;
            var half=grid.At(_ascii?Columns(gutter,0,116):Columns(gutter,0),col);
            if(!first){half.BorderThickness=new(1,0,0,0);half.BorderBrush=A.Border;}
            var address=half.At(Label(header?(_mode==FileModeChoice.Firmware?"地址":"偏移"):offset.ToString("X8"),13,A.Detail),0);
            address.Margin=new(_widthMode==0?9:15,0,0,0);if(!header)address.FontFamily=_mono;
            var text=half.At(Label(string.Join(" ",first?left:right),_widthMode==0?13:14,header?A.Detail:A.Text),1);
            text.FontFamily=_mono;
            if(_ascii)
            {
                string preview="ASCII";
                if(!header)
                {
                    for(int i=0;i<width;i++)
                        chars[i]=At(i,!first) switch
                        {
                            null=>' ', >=32 and <=126 and byte value=>(char)value, _=>'·'
                        };
                    preview=new string(chars[..width]);
                }
                var ascii=half.At(Label(preview,12,A.Detail),2);
                ascii.FontFamily=_mono;ascii.IsTextSelectionEnabled=!header;
            }
            if(header)continue;
            text.IsTextSelectionEnabled=true;
            var mark=new TextHighlighter{Foreground=A.Text,Background=first?_removed:_added};
            for(int i=0;i<width;i++)
                if(left[i]!=right[i])mark.Ranges.Add(new TextRange{StartIndex=i*3,Length=2});
            if(mark.Ranges.Count>0)
            {
                text.TextHighlighters.Add(mark);
                address.Foreground=A.Accent;
            }
        }
        if(!header)grid.Tapped+=(_,_)=>{
            if(page!=null)
            {
                if(_largePage==page&&!Working)SelectLargeLine(index,offset);
                return;
            }
            if(_bytes!=data)return;
            var start=(uint)offset;
            int next=data.FindRange(start);
            var r=next<data.RangeCount?data.RangeAt(next):default;
            if(next<data.RangeCount&&(long)r.Start<(long)start+width)SelectByte(Math.Max(start,r.Start),false);
            else SelectByte(start,false);
        };
        return grid;
    }
    void GoToAddress()
    {
        if(_bytes is not {} data||_byteRows is not {} rows)return;
        Alert.Visibility=Visibility.Collapsed;
        try
        {
            uint address=FirmwareInput.ParseAddress(Search.Text);
            if(data.ByteAt(address)==null&&data.ByteAt(address,true)==null)
            {AlertUser($"0x{address:X8} 在两侧均没有映射数据。");return;}
            int row=rows.FindRow(address);
            if(row==rows.Count||rows.AddressAt(row)>address)
            {AlertUser("该地址所在行没有差异。请先关闭「仅看差异」。");return;}
            SelectByte(address,true);
        }
        catch(InvalidDataException ex){AlertUser(ex.Message);}
    }
    void SelectByte(uint address,bool reveal)
    {
        if(_bytes is not {} data||_byteRows is not {} rows)return;
        _cursor=address;
        int found=data.FindRange(address);
        _rangeIndex=found<data.RangeCount&&data.RangeAt(found).Start<=address?found:-1;
        UpdateByteDetail();
        MarkEngineering(rows.FindRow(address),reveal);
    }
    void UpdateByteDetail()
    {
        if(_bytes is not {} data)return;
        UpdateEngineeringCounter();
        string text="未映射的字节显示为 --";
        if(_cursor is uint address)
        {
            string v=data.ByteAt(address)?.ToString("X2")??"--",w=data.ByteAt(address,true)?.ToString("X2")??"--";
            text=$"0x{address:X8}    {v} → {w}";
            if(_rangeIndex>=0)
            {
                var r=data.RangeAt(_rangeIndex);
                text+=$"　　 区间  0x{r.Start:X8} – 0x{r.Last:X8}  ·  {r.Length:N0} B";
            }
        }
        EngineeringDetail.Text=text;
        ToolTipService.SetToolTip(EngineeringDetail,text+"　-- 表示未映射");
    }
    void StepBytes(int direction)
    {
        if(_bytes is not {RangeCount:>0} data)return;
        int next=_rangeIndex>=0?_rangeIndex+direction:data.FindRange(_cursor??0)+(direction<0?-1:0);
        next=direction switch{-2=>0,2=>data.RangeCount-1,_=>Math.Clamp(next,0,data.RangeCount-1)};
        SelectByte(data.RangeAt(next).Start,true);
    }
}
