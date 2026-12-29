using FluentDiff.Engineering;
using Microsoft.UI.Xaml.Automation;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    sealed record MapPair(LinkerMap Before,LinkerMap After)
    {
        public bool Available(MapGroup group)=>Before.Items(group).Count>0&&After.Items(group).Count>0;
    }
    MapPair? _maps;
    MapGroup _group;
    MapDelta[] _allDeltas=[],_deltas=[];
    int[] _changeIndices=[];
    int _resultIndex=-1;
    long _scale;
    static string GroupTitle(MapGroup group)=>group switch
    {
        MapGroup.Functions=>"函数",MapGroup.Modules=>"模块",MapGroup.Variables=>"变量",_=>"段"
    };
    static string Signed(long n)=>n.ToString("+#,0;-#,0;0");
    static string Amount(long? value)=>value!=null?$"{value:N0} B":"不可用";
    static SolidColorBrush UsageColor(long? n)=>n switch{>0=>A.Modified,<0=>A.Added,_=>A.Detail};

    async Task LoadMaps(string left,string right,CancellationToken token)
    {
        var group=_group;
        var (pair,selected,items)=await Task.Run(async ()=>{
            foreach(string file in new[]{left,right})
                if((File.GetAttributes(file)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                    throw new IOException("请选择两个普通 MAP 文件。");
            var pair=new MapPair(await LinkerMap.LoadAsync(left,token:token),await LinkerMap.LoadAsync(right,token:token));
            token.ThrowIfCancellationRequested();
            var selected=pair.Available(group)?group:Enum.GetValues<MapGroup>().FirstOrDefault(pair.Available);
            var deltas=pair.After.Compare(pair.Before,selected).ToArray();
            return (pair,selected,deltas);
        },token);
        token.ThrowIfCancellationRequested();
        _maps=pair;_group=selected;_allDeltas=items;
        FileActions();FilterMap();
    }
    void ChooseMapGroup(MapGroup group)
    {
        if(_maps is not {} pair||_work!=null)return;
        Run(async token=>{
            var items=await Task.Run(()=>pair.After.Compare(pair.Before,group).ToArray(),token);
            token.ThrowIfCancellationRequested();
            _group=group;_allDeltas=items;
            _changing=true;Search.Text="";_changing=false;
            FileActions();FilterMap();
        });
    }
    void FilterMap()
    {
        if(_maps==null)return;
        string query=Search.Text.Trim();
        _deltas=_allDeltas.Where(x=>(!_only||x.Before!=x.After)&&
            (query.Length==0||x.Name.Contains(query,StringComparison.OrdinalIgnoreCase))).ToArray();
        _changeIndices=Enumerable.Range(0,_deltas.Length).Where(i=>_deltas[i].Before!=_deltas[i].After).ToArray();
        _scale=Math.Max(1,_deltas.Length>0?Math.Abs(_deltas[0].Change):0);
        _resultIndex=_deltas.Length>0?0:-1;_engineeringStart=0;
        RenderMaps();
    }
    void MemoryMetric(int side,string title,long? before,long? after,long? capacity)
    {
        long? change=after-before;
        var card=MetricCard(side);
        var stack=card.At(new StackPanel{Spacing=5},0);
        var line=new StackPanel{Orientation=Orientation.Horizontal,Spacing=13};
        line.Children.Add(StrongLabel(title,14,A.Accent));
        line.Children.Add(StrongLabel($"{Amount(before)}   →   {Amount(after)}",_widthMode==0?13:16));
        stack.Children.Add(line);
        var badge=card.At(StrongLabel(change!=null?Signed(change.Value)+" B":"不可用",14,UsageColor(change)),1);
        badge.Margin=new(5,0,0,0);
        var meter=Columns(0,-1);
        Grid.SetColumnSpan(meter,2);
        string capacityText=capacity is >0&&after!=null?$"右侧占用 {after*100.0/capacity:0.#}%  /  容量 {Amount(capacity)}":"容量不可用";
        if(capacity is >0&&after!=null)
        {
            var bar=new ProgressBar { Minimum=0,Maximum=capacity.Value,Value=Math.Min(after.Value,capacity.Value),Height=5,
                Foreground=after>capacity?A.Error:A.Accent,VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,12,0) };
            meter.At(bar,0);
        }
        meter.At(Label(capacityText,12,A.Detail),1);
        stack.Children.Add(meter);
    }
    void RenderMaps()
    {
        if(_maps is not {} pair)return;
        Metrics.Children.Clear();EngineeringHeader.Children.Clear();EngineeringExtras.Children.Clear();
        var a=pair.Before;var b=pair.After;
        MemoryMetric(0,"Flash",a.Totals?.Flash,b.Totals?.Flash,b.FlashCapacity);
        MemoryMetric(1,"RAM",a.Totals?.Ram,b.Totals?.Ram,b.RamCapacity);
        EngineeringHeader.Children.Add(MapLine(-1));
        var group=GroupTitle(_group);
        if(!pair.Available(_group))
        {
            bool l=a.Items(_group).Count==0,r=b.Items(_group).Count==0;
            EngineeringEmpty.Text=$"{(l&&r?"两侧":l?"左侧":"右侧")}{group}表不可用，无法计算该组差异";
        }
        else EngineeringEmpty.Text=Search.Text.Length>0?"未找到匹配的名称":"该组没有变化";
        string toolchain=a.Format==b.Format?a.Format:a.Format+" → "+b.Format;
        string hint=b.Device.Length!=0?"  ·  "+b.Device:"";
        Status.Text=$"{toolchain}{hint}　{group}  {_deltas.Length:N0} 项 · {_changeIndices.Length:N0} 项变化　按变化绝对值排序";
        ToolTipService.SetToolTip(Status,Status.Text);
        var summary=Label($"右侧栈 {Amount(b.StackBytes)}　最大 RAM 空闲区 {Amount(b.LargestRamGap)}",12,A.Detail);
        if(_widthMode!=0)EngineeringExtras.Children.Add(summary);
        FillEngineeringPage(_engineeringStart,false);
        UpdateMapDetail();
    }
    void UpdateMapDetail()
    {
        UpdateEngineeringCounter();
        string text="— 表示该项未出现在对应的尺寸表中";
        if(_resultIndex>=0&&_resultIndex<_deltas.Length)
        {
            var item=_deltas[_resultIndex];
            string label=item.Before==null?"新增":item.After==null?"移除":item.Change==0?"相同":item.Change>0?"增加":"减少";
            text=$"{item.Name}　　 {label}"+(item.Change==0?"":$" {Math.Abs(item.Change):N0} B");
        }
        EngineeringDetail.Text=text;ToolTipService.SetToolTip(EngineeringDetail,text);
    }
    void StepResult(int direction)
    {
        if(_changeIndices.Length==0)return;
        int current=Array.BinarySearch(_changeIndices,_resultIndex);
        int next=current>=0?current+direction:~current+(direction<0?-1:0);
        next=direction switch{-2=>0,2=>_changeIndices.Length-1,_=>Math.Clamp(next,0,_changeIndices.Length-1)};
        _resultIndex=_changeIndices[next];
        if(_document!=null)UpdateDocumentDetail();else UpdateMapDetail();MarkEngineering(_resultIndex,true);
    }
    Grid MapLine(int index)
    {
        bool header=index<0;
        var d=header?null:_deltas[index];
        double w=_widthMode==0?90:136;
        var grid=Columns(0,w,w,w,_widthMode==2?224:116);
        if(header)grid.Padding=new(3,0,0,0);
        else grid.Height=A.RowHeight;
        var name=grid.At(Label(header?GroupTitle(_group)+"名称":d!.Name,13,header?A.Detail:A.Text),0);
        name.Margin=new(14,0,10,0);
        if(!header)
        {
            name.FontFamily=_mono;name.FontSize=14;
            ToolTipService.SetToolTip(name,d!.Name);AutomationProperties.SetName(grid,d.Name);
        }
        string Number(long? n)=>n?.ToString("N0")??"—";
        void Value(int col,string text,SolidColorBrush brush)
        {
            var t=grid.At(Label(text,header?12.5:14,brush),col);
            t.TextAlignment=TextAlignment.Right;t.Margin=new(0,0,22,0);
            if(!header)t.FontFamily=_mono;
        }
        Value(1,header?"左侧 (B)":Number(d!.Before),header?A.Detail:A.Text);
        Value(2,header?"右侧 (B)":Number(d!.After),header?A.Detail:A.Text);
        Value(3,header?"变化 (B)":Signed(d!.Change),UsageColor(d?.Change));
        if(header)
        {
            var caption=grid.At(Label("减少  /  增加",12.5,A.Detail),4);
            caption.HorizontalAlignment=HorizontalAlignment.Center;
        }
        else
        {
            var bar=grid.At(Columns(0,1,0),4);
            bar.Margin=new(12,0,12,0);
            bar.At(new Border{Background=A.Border,Height=18},1);
            if(d!.Change!=0)
            {
                double max=_widthMode==2?96:42;
                bar.At(new Border{Background=UsageColor(d.Change),Height=8,CornerRadius=new(2),
                    HorizontalAlignment=d.Change<0?HorizontalAlignment.Right:HorizontalAlignment.Left,
                    Width=Math.Max(3,max*Math.Abs(d.Change)/_scale)},d.Change<0?0:2);
            }
            grid.Tapped+=(_,_)=>{
                if(index>=_deltas.Length||_deltas[index]!=d)return;
                _resultIndex=index;UpdateMapDetail();MarkEngineering(index,false);
            };
        }
        return grid;
    }
}
