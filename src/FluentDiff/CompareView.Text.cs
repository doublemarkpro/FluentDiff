using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Shapes;
using static FluentDiff.Ui;
using Path=System.IO.Path;
namespace FluentDiff;

public sealed partial class CompareView
{
    TextComparison? _comparison;
    TextOptions _textOptions=new();
    bool _only;
    int _hunk, _find=-1;
    int[] _shown=[];
    string? _binary;
    int _longest;
    int[] _blockEnds=[];
    Rectangle? _activeTick;
    double _mapHeight;
    static (int Longest,int[] Ends) MeasureRows(TextComparison c,CancellationToken token)
    {
        int longest=0,h=-1;
        int[] ends=new int[c.Hunks.Count];
        for(int i=0;i<c.Rows.Count;i++)
        {
            if((i&4095)==0)token.ThrowIfCancellationRequested();
            var r=c.Rows[i];
            longest=Math.Max(longest,Math.Max(r.Left.Length,r.Right.Length));
            if(h+1<c.Hunks.Count&&c.Hunks[h+1]==i)h++;
            if(h>=0&&r.Kind!=TextChange.Equal)ends[h]=i;
        }
        return (longest,ends);
    }
    static int NearestBlock(TextComparison c,double line)
    {
        int lo=0,hi=c.Hunks.Count;
        while(lo<hi){int m=(lo+hi)/2;if(c.Hunks[m]<line)lo=m+1;else hi=m;}
        if(lo==0)return 0;
        return lo==c.Hunks.Count||line-c.Hunks[lo-1]<=c.Hunks[lo]-line?lo-1:lo;
    }
    readonly TextBlock _counter=Label("",12.5,A.Detail);
    readonly TranslateTransform _horizontal=new();
    readonly FontFamily _mono=new("Consolas");
    SolidColorBrush _minus=null!,_plus=null!,_removed=null!,_added=null!;
    void RefreshPaint()
    {
        _minus=Mix(A.Paper,A.Removed,.13);_plus=Mix(A.Paper,A.Added,.13);
        _removed=Mix(A.Paper,A.Removed,.35);_added=Mix(A.Paper,A.Added,.35);
    }
    void SetupText()
    {
        Ruler.SizeChanged+=(_,_)=>DrawMap();
        Ruler.PointerPressed+=(_,e)=>{
            if(_comparison is not { Hunks.Count:>0 } c||Ruler.ActualHeight<1)return;
            var y=e.GetCurrentPoint(Ruler).Position.Y/Ruler.ActualHeight*c.Rows.Count;
            Jump(NearestBlock(c,y));
        };
        Pan.ValueChanged+=(_,e)=>_horizontal.X=-e.NewValue;
        Lines.SizeChanged+=(_,_)=>SetPan();
        CopyActions.Children.Add(Ui.Button("复制左侧","\uE8C8",()=>CopySide(true),"将当前差异块的左侧原文复制到剪贴板"));
        CopyActions.Children.Add(Ui.Button("复制右侧","\uE8C8",()=>CopySide(false),"将当前差异块的右侧原文复制到剪贴板"));
        CodecL.Flyout=Codecs(true);CodecR.Flyout=Codecs(false);
    }
    MenuFlyout Codecs(bool left)
    {
        var menu=new MenuFlyout();
        foreach(var name in Enum.GetValues<TextCodec>())
        {
            var option=new MenuFlyoutItem {Text=name switch{TextCodec.Auto=>"自动识别",TextCodec.Gbk=>"GBK / CP936",TextCodec.Utf8=>"UTF-8",TextCodec.Utf16LE=>"UTF-16 LE",_=>"UTF-16 BE"}};
            option.Click+=(_,_)=>{
                if(_work!=null||BlockReplacement())return;
                _autoMode=false;
                _textOptions=left?_textOptions with{LeftEncoding=name}:_textOptions with{RightEncoding=name};
                ShowComparison();
            };
            menu.Items.Add(option);
        }
        return menu;
    }
    void FileActions()
    {
        Actions.Children.Clear();Nav.Children.Clear();
        if(InImages){ImageActions();return;}
        if(InEngineering){EngineeringActions();return;}
        if(EditingText)
        {
            Actions.Children.Add(StrongLabel((_editingLeft==true?"编辑左侧":"编辑右侧")+"文本",14));
            Actions.Children.Add(Label("　另一侧仅供对照",13,A.Detail));
            return;
        }
        bool searching=Search.Visibility==Visibility.Visible;
        bool small=_widthMode==0||searching&&_widthMode<2;
        Actions.Children.Add(Ui.Button(_paste?"编辑文本":_fromFolder?"返回目录":"返回","\uE72B",Back));
        var only=Ui.Button("仅看差异",small?"":"\uE8FD",ToggleOnly,"仅看差异 (Ctrl+D)");
        if(_only)only.Background=A.Selection;
        Actions.Children.Add(only);
        if(_binary==null){
            void Rule(string caption,bool trailing,bool enabled){
                var b=Ui.Button(caption,"",()=>{
                    if(_work!=null||IsSaving)return;
                    var next=trailing?_textOptions with {IgnoreTrailingWhitespace=!enabled}:_textOptions with {IgnoreLineEndings=!enabled};
                    if(_merge!=null)Recompare(_=>{},next);
                    else {_textOptions=next;SyncRuleToggles();ShowComparison();}
                });
                if(enabled)b.Background=A.Selection;
                Actions.Children.Add(b);
            }
            if(_widthMode!=0||!searching)
            {
                Rule(small?"行尾空白":"忽略行尾空白",true,_textOptions.IgnoreTrailingWhitespace);
                Rule(small?"换行符":"忽略换行符",false,_textOptions.IgnoreLineEndings);
            }
        }
        if(_merge!=null)AddHistoryActions(small);
        Nav.Children.Add(searching
            ?Ui.Button("","\uE711",()=>{Search.Text="";Search.Visibility=Visibility.Collapsed;FileActions();FocusView();},"关闭查找 (Esc)")
            :Ui.Button("","\uE721",FocusSearch,"查找 (Ctrl+F)"));
        Nav.Children.Add(_counter);
        Nav.Children.Add(Ui.Button("","\uE74A",()=>StepText(-1),"上一处差异 (F7)"));
        Nav.Children.Add(Ui.Button("","\uE74B",()=>StepText(1),"下一处差异 (F8)"));
    }

    void ShowComparison()=>Run(token=>LoadComparison(token,false));
    async Task LoadComparison(CancellationToken token,bool fresh)
    {
        var before=_comparison;
        ClearMerge();
        int anchor=!fresh&&before!=null&&_hunk<before.Hunks.Count?before.Hunks[_hunk]:0;
        _comparison=null;_binary=null;_find=-1;_hunk=0;_shown=[];_blockEnds=[];_activeTick=null;
        ClearEngineeringResult();
        ClearImages(reset:false);
        if(_autoMode)_mode=DetectMode(_left,_right);
        if(_mode==FileModeChoice.Image)
        {
            Lines.ItemsSource=null;
            await LoadImages(token);
            return;
        }
        if(_left!=null&&_right!=null&&_mode is FileModeChoice.Text or FileModeChoice.Binary)
        {
            var a=_left!;var b=_right!;
            bool within=await Task.Run(()=>WithinBinaryLimit(a,b),token);
            token.ThrowIfCancellationRequested();
            if(!within)
            {
                _largeText=_mode==FileModeChoice.Text&&(!_autoMode||LikelyLargeText(a)&&LikelyLargeText(b));
                _mode=FileModeChoice.Large;
            }
        }
        if(_mode!=FileModeChoice.Text)
        {
            Lines.ItemsSource=null;
            await LoadEngineering(token);
            return;
        }
        Display(Page.File);
        Lines.ItemsSource=null;
        Ruler.Children.Clear();_counter.Text="";
        ChangeInfo.Text="";CopyActions.Visibility=Visibility.Collapsed;
        FileEmpty.Text="正在比较…";FileEmpty.Visibility=Visibility.Visible;
        FileL.Text=_paste?"左侧文本":_left==null?"此侧不存在":NameOf(_left);
        FileR.Text=_paste?"右侧文本":_right==null?"此侧不存在":NameOf(_right);
        CodecL.Content=CodecR.Content="自动  ⌄";
        CodecL.Visibility=Visible(!_paste&&_left!=null);CodecR.Visibility=Visible(!_paste&&_right!=null);
        InfoL.Text=InfoR.Text="";
        Status.Text="正在比较…";
        var options=_textOptions;
        var left=_left;var right=_right;
        TextComparison result;
        string? binary=null;
        TextFileSnapshot? l=null,r=null;
        MergeSession? session=null;
        try
        {
            var pastedL=_paste?_entryLeft??LeftInput.Text:"";var pastedR=_paste?_entryRight??RightInput.Text:"";
            bool pasted=_paste;
            result=await Task.Run(async ()=>{
                if(left!=null)l=await TextFileSnapshot.LoadAsync(left,options.LeftEncoding,token);
                if(right!=null)r=await TextFileSnapshot.LoadAsync(right,options.RightEncoding,token);
                session=new(l?.Content??pastedL,r?.Content??pastedR);
                return CompareSession(session,l,r,pasted,options,token);
            },token);
        }
        catch(InvalidDataException ex) when(!_paste)
        {
            session=null;
            token.ThrowIfCancellationRequested();
            if(_autoMode&&left!=null&&right!=null&&await Task.Run(()=>WithinBinaryLimit(left,right),token))
            {
                token.ThrowIfCancellationRequested();
                _mode=TextComparer.ExceededLineLimit(ex)?FileModeChoice.Large:FileModeChoice.Binary;
                _largeText=_mode==FileModeChoice.Large;
                await LoadEngineering(token);
                return;
            }
            var preview=await BinaryPreview.ReadAsync(left,right,token);
            binary=preview.Status;
            result=new(preview.Rows,preview.Hunks,preview.BytesEqual,"HEX","HEX","","",false,false);
            token.ThrowIfCancellationRequested();
            AlertUser(ex.Message+"　已切换为十六进制预览。");
        }
        finally
        {
            if(_work?.Token==token&&!InEngineering){FileEmpty.Text="尚未得到结果，可按 F5 重试";Status.Text="尚未完成比较";}
        }
        token.ThrowIfCancellationRequested();
        var measure=await Task.Run(()=>MeasureRows(result,token),token);
        token.ThrowIfCancellationRequested();
        (_longest,_blockEnds)=measure;
        _comparison=result;_binary=binary;
        if(session!=null){_merge=session;_docL=l;_docR=r;SetTextPaths();}
        if(binary!=null)ModeButton.Content="字节预览";
        _hunk=NearestBlock(result,anchor);
        InfoL.Text=result.LeftLineEnding=="无"?"无换行":result.LeftLineEnding;
        InfoR.Text=result.RightLineEnding=="无"?"无换行":result.RightLineEnding;
        CodecL.Content=result.LeftEncoding+"  ⌄";CodecR.Content=result.RightEncoding+"  ⌄";
        FileActions();
        Pan.Value=0;SetPan();RenderText();
        FocusView();
        if(_hunk>0||result.Hunks.FirstOrDefault()>16)DispatcherQueue.TryEnqueue(()=>{if(_comparison==result)Jump(_hunk);});
    }
    async void Back()
    {
        if(!await CanLeaveAsync())return;
        Abort();
        if(_paste)
        {
            if(_entryLeft!=null)LeftInput.Text=_entryLeft;
            if(_entryRight!=null)RightInput.Text=_entryRight;
            if(_docL!=null){_entryLeft=null;LeftInput.Text=_docL.Content;}
            if(_docR!=null){_entryRight=null;RightInput.Text=_docR.Content;}
            ClearMerge();_comparison=null;Lines.ItemsSource=null;
            Edit();return;
        }
        if(!_fromFolder||_folders==null){Home();return;}
        ClearMerge();_comparison=null;Lines.ItemsSource=null;ResetEngineering();
        if(_rescan){_rescan=false;_folders=null;Entries.ItemsSource=null;Run(Scan);return;}
        Display(Page.Folders);RenderFolder();SetBusy(false);FocusView();
    }
    void ToggleOnly()
    {
        if(EditingText)return;
        if(InImages){SetImageMode(_imageMode==ImageMode.Difference?ImageMode.Pair:ImageMode.Difference);return;}
        if(InEngineering){ToggleEngineeringOnly();return;}
        if(_comparison==null)return;
        _only=!_only;FileActions();RenderText();
        Jump(_hunk);
    }
    void RenderText()
    {
        if(_comparison is not {} c)return;
        _activeTick=null;
        if(!_only)_shown=Enumerable.Range(0,c.Rows.Count).ToArray();
        else
        {
            int count=0;
            for(int i=0;i<c.Hunks.Count;i++)count+=_blockEnds[i]-c.Hunks[i]+1;
            _shown=new int[count];
            for(int i=0,j=0;i<c.Hunks.Count;i++)
                for(int r=c.Hunks[i];r<=_blockEnds[i];r++)_shown[j++]=r;
        }
        FillLinePage(0);
        FileEmpty.Visibility=Visible(_shown.Length==0);
        FileEmpty.Text=_binary??(c.Rows.Count==0?"两侧没有可显示的文本行":"当前规则下没有文本差异");
        RenderStatus();
        UpdateBlock();
    }
    void RenderStatus()
    {
        if(_comparison is not {} c)return;
        string raw=Dirty?DirtyLabel+"未保存":_paste&&(_docL==null||_docR==null)?"粘贴文本":_left==null?"仅右侧存在":_right==null?"仅左侧存在":c.BytesEqual==true?"字节相同":"字节不同";
        Status.Text=_binary??(raw+"　"+(c.TextEqual?"按当前规则文本一致":$"{c.Hunks.Count:N0} 个差异块")+
            (c.IsCoarse?"　部分段落已粗略对齐":"")+
            (_longest>8192?"　超长行仅预览前 8192 字符":""));
        ToolTipService.SetToolTip(Status,Status.Text);
    }
    void FillLinePage(int index)
    {
        _lineStart=index/PageSize*PageSize;
        Lines.ItemsSource=_shown[_lineStart..Math.Min(_shown.Length,_lineStart+PageSize)];
        PageLabel(_lineStart,_shown.Length);
    }
    void Reveal(int originalRow)
    {
        int index=Array.BinarySearch(_shown,originalRow);
        if(index<0)return;
        if(index<_lineStart||index>=_lineStart+PageSize)FillLinePage(index);
        Lines.ScrollIntoView(originalRow,ScrollIntoViewAlignment.Leading);
    }
    void SetPan()
    {
        double width=Math.Max(1,Lines.ActualWidth/2-78);
        Pan.ViewportSize=width;Pan.Maximum=Math.Max(0,Math.Min(8192,_longest)*8.05-width);
        Pan.SmallChange=32;Pan.LargeChange=width*.9;
        Pan.Visibility=Visible(Pan.Maximum>0);
        if(Pan.Maximum==0)Pan.Value=0;
    }
    // A search or page change can move the user away from the previous
    // selection. Never use a stale block for a targeted merge.
    int HunkAt(int row)
    {
        var hunks=_comparison!.Hunks;
        int lo=0,hi=hunks.Count;
        while(lo<hi){int m=(lo+hi)/2;if(hunks[m]<=row)lo=m+1;else hi=m;}
        return Math.Max(0,lo-1);
    }
    bool HasSelectedBlock
    {
        get
        {
            if(_comparison is not {Hunks.Count:>0} c||_shown.Length==0)return false;
            if(_find==NoSearchHit||_find>=0&&c.Rows[_find].Kind==TextChange.Equal)return false;
            int first=_shown[_lineStart],last=_shown[Math.Min(_lineStart+PageSize,_shown.Length)-1];
            int start=c.Hunks[_hunk];
            return start<=last&&(start>=first||c.Rows[first].Kind!=TextChange.Equal&&HunkAt(first)==_hunk);
        }
    }
    void SelectPageBlock()
    {
        if(_comparison is not {} c)return;
        _find=-1;
        for(int i=_lineStart;i<Math.Min(_shown.Length,_lineStart+PageSize);i++)
            if(c.Rows[_shown[i]].Kind!=TextChange.Equal){_hunk=HunkAt(_shown[i]);break;}
        UpdateBlock();
    }
    void CopySide(bool left)
    {
        if(_comparison is not {Hunks.Count:>0} c||!HasSelectedBlock)return;
        try{
            int start=c.Hunks[_hunk],last=_blockEnds[_hunk];
            var sb=new System.Text.StringBuilder();
            for(int i=start;i<=last;i++){
                var row=c.Rows[i];
                if((left?row.LeftNumber:row.RightNumber)==0)continue;
                sb.Append(left?row.Left:row.Right);
                sb.Append(_binary!=null?Environment.NewLine:left?row.LeftEnding:row.RightEnding);
            }
            if(sb.Length==0){ChangeInfo.Text="此侧没有可复制的内容";return;}
            var package=new DataPackage();package.SetText(sb.ToString());Clipboard.SetContent(package);
            ChangeInfo.Text=$"已复制第 {_hunk+1} 个差异块的{(left?"左":"右")}侧";
        }catch(Exception ex){AlertUser(ex.Message);}
    }
    void UpdateBlock()
    {
        if(_comparison is not {} c)return;
        int n=c.Hunks.Count;
        _counter.Text=n==0?"0 处":$"{_hunk+1} / {n}";
        bool selected=HasSelectedBlock;
        CopyActions.Visibility=Visible(selected&&!EditingText);
        if(EditingText){EditorHint();return;}
        EnableMergeActions();
        if(selected)
        {
            int start=c.Hunks[_hunk],end=_blockEnds[_hunk];
            string Range(bool left)
            {
                int min=0,max=0;
                for(int i=start;i<=end;i++){
                    var line=left?c.Rows[i].LeftNumber:c.Rows[i].RightNumber;
                    if(line>0){if(min==0)min=line;max=line;}
                }
                return min==0?"空位":min==max?$"{min}":$"{min}–{max}";
            }
            var row=c.Rows[start];
            string hint=row.Kind switch{TextChange.Added=>"新增",TextChange.Removed=>"删除",_=>"修改"};
            if(row.Kind==TextChange.Modified&&row.Left==row.Right&&row.LeftEnding!=row.RightEnding)hint="换行符不同";
            else if(row.Kind==TextChange.Modified&&row.Left.TrimEnd()==row.Right.TrimEnd())hint="行尾空白不同";
            var a=Range(true);var b=Range(false);
            static string Full(string span)=>span=="空位"?span:$"第 {span} 行";
            ChangeInfo.Text=_widthMode<2?$"{hint}　{a} ↔ {b}":$"{hint}　左侧 {Full(a)}　↔　右侧 {Full(b)}";
        }
        else if(_find==NoSearchHit)ChangeInfo.Text="未找到匹配内容";
        else ChangeInfo.Text=n>0?"请选择差异块，或按 F7 / F8 定位":_binary??"无差异块";
        ToolTipService.SetToolTip(ChangeInfo,ChangeInfo.Text);
        DrawMap();
        if(Lines.ItemsPanelRoot is Panel panel)
            foreach(var child in panel.Children)
                if(child is ListViewItem item&&item.Content is int index&&FindChild<Grid>(item,"DiffRow") is {} g)MarkCurrent(g,index);
    }
    void DrawMap()
    {
        if(_comparison is not {Hunks.Count:>0} c||Ruler.ActualHeight<=0)
        {
            Ruler.Children.Clear();_activeTick=null;return;
        }
        double scale=Ruler.ActualHeight/Math.Max(1,c.Rows.Count);
        void Position(Rectangle tick,int pos)
        {
            int start=c.Hunks[pos],top=(int)(start*scale);
            tick.Height=Math.Min(Math.Max(3,(_blockEnds[pos]-start+1)*scale),Ruler.ActualHeight);
            Canvas.SetTop(tick,Math.Min(top,Ruler.ActualHeight-tick.Height));
        }
        // Only the current mark moves on F7/F8. Reuse the rest until the
        // comparison or the viewport changes.
        if(_activeTick==null||_mapHeight!=Ruler.ActualHeight)
        {
            Ruler.Children.Clear();_mapHeight=Ruler.ActualHeight;
            int last=-2;
            for(int i=0;i<c.Hunks.Count;i++)
            {
                int start=c.Hunks[i],top=(int)(start*scale);
                if(top<=last+1)continue;
                last=top;
                var ink=c.Rows[start].Kind switch{TextChange.Added=>A.Added,TextChange.Removed=>A.Removed,_=>A.Modified};
                var tick=new Rectangle{Width=13,Fill=ink,Opacity=.7,IsHitTestVisible=false};
                Position(tick,i);Ruler.Children.Add(tick);
            }
            _activeTick=new Rectangle{Width=13,Fill=A.Accent,IsHitTestVisible=false};
            Ruler.Children.Add(_activeTick);
        }
        Position(_activeTick,_hunk);
    }
    void StepText(int direction)
    {
        if(_comparison is not {Hunks.Count:>0} c)return;
        Jump(direction switch{-2=>0,2=>c.Hunks.Count-1,_=>_hunk+direction});
    }
    void Jump(int n)
    {
        if(_comparison is not {Hunks.Count:>0} c)return;
        _hunk=Math.Clamp(n,0,c.Hunks.Count-1);_find=-1;
        Reveal(c.Hunks[_hunk]);
        UpdateBlock();
    }
    const int NoSearchHit=-2;
    void FindNext(bool reset)
    {
        if(_comparison is not {} c)return;
        var query=Search.Text;
        if(reset||_find==NoSearchHit)_find=-1;
        if(query.Length==0){UpdateBlock();return;}
        if(_only){_only=false;FileActions();RenderText();}
        for(int count=1;count<=c.Rows.Count;count++){
            var i=(_find+count)%c.Rows.Count;
            var r=c.Rows[i];
            if(!r.Left.Contains(query,StringComparison.OrdinalIgnoreCase)&&!r.Right.Contains(query,StringComparison.OrdinalIgnoreCase))continue;
            if(r.Kind!=TextChange.Equal)_hunk=HunkAt(i);
            _find=i;Reveal(i);UpdateBlock();
            ChangeInfo.Text=$"找到「{query}」　左 {r.LeftNumber} / 右 {r.RightNumber}　按 Enter 查找下一处";
            return;
        }
        _find=NoSearchHit;UpdateBlock();
    }
    void MarkCurrent(Grid g,int index)
    {
        bool current=false;
        if(_comparison is { Hunks.Count:>0 } c&&_hunk<c.Hunks.Count&&index<c.Rows.Count)
        {
            current=_find!=NoSearchHit&&index>=c.Hunks[_hunk]&&index<=_blockEnds[_hunk];
        }
        g.BorderBrush=A.Accent;g.BorderThickness=new(index==_find||current?3:0,0,0,0);
        g.Padding=new(index==_find||current?0:3,0,0,0);
        if(index==_find)g.Background=A.Selection;else g.Background=A.Paper;
    }

    // Single row per alignment pair. Adapted from FluentGit HistoryVisuals:
    // materialize inline spans only for visible cells, with original UTF-16 indices.
    void OnLineBind(FrameworkElement sender,DataContextChangedEventArgs e)
    {
        if(sender is not Grid host || e.NewValue is not int i || _comparison is not {} c || i<0||i>=c.Rows.Count)return;
        host.Children.Clear();
        var r=c.Rows[i];
        var g=Columns(0,0);g.Name="DiffRow";g.Height=24;
        MarkCurrent(g,i);
        var spans=r.Kind==TextChange.Modified&&_binary==null&&!A.HighContrast&&(r.Left.Length<2048||r.Right.Length<2048)
            ?DiffTokens.Compare(r.Left,r.Right):null;
        for(int col=0;col<2;col++){
            bool left=col==0;
            int num=left?r.LeftNumber:r.RightNumber;
            bool changed=r.Kind!=TextChange.Equal;
            var cell=g.At(Columns(c.Rows.Count>=100000?54:45,21,0),col);
            if(!left){cell.BorderThickness=new(1,0,0,0);cell.BorderBrush=A.Border;}
            if(num==0){cell.Background=A.Header;continue;}
            if(changed&&!A.HighContrast)cell.Background=left?_minus:_plus;
            var ln=cell.At(Label(num.ToString(),12,A.Detail),0);
            ln.TextAlignment=TextAlignment.Right;ln.Margin=new(0,0,6,0);ln.FontFamily=_mono;
            if(changed)cell.At(Label(left?"−":"+",14,left?A.Removed:A.Added),1).HorizontalAlignment=HorizontalAlignment.Center;
            string s=left?r.Left:r.Right;
            if(s.Length>8192)s=s[..(char.IsHighSurrogate(s[8191])?8191:8192)]+"…";
            var viewport=cell.At(new Canvas(),2);
            viewport.SizeChanged+=(_,ev)=>viewport.Clip=new RectangleGeometry{ Rect=new Windows.Foundation.Rect(0,0,ev.NewSize.Width,ev.NewSize.Height) };
            var code=new TextBlock{Text=s,FontFamily=_mono,FontSize=14,Foreground=A.Text,IsTextSelectionEnabled=true,RenderTransform=_horizontal};
            Canvas.SetTop(code,3);viewport.Children.Add(code);
            if(_binary==null&&!A.HighContrast&&s.Length<2048)
            {
                var stripped=s.AsSpan().TrimStart();
                if(stripped.StartsWith("//"))code.Foreground=A.Added;
                else if(stripped.StartsWith("#")&&(stripped.StartsWith("#define ")||stripped.StartsWith("#include ")||
                    stripped.StartsWith("#if")||stripped.StartsWith("#endif")||stripped.StartsWith("#pragma ")))
                {
                    // TextHighlighter otherwise paints its default yellow marker.
                    var keyword=new TextHighlighter{Foreground=A.Accent,Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent)};
                    var end=stripped.IndexOfAny(' ','\t');
                    keyword.Ranges.Add(new TextRange { StartIndex=s.Length-stripped.Length,Length=end<0?stripped.Length:end });
                    code.TextHighlighters.Add(keyword);
                }
            }
            if(spans!=null&&s.Length<2048){
                var mark=new TextHighlighter{Background=left?_removed:_added,Foreground=A.Text};
                foreach(var part in left?spans.Removed:spans.Added)
                    if(part.Start<s.Length&&part.Length>0)mark.Ranges.Add(new TextRange{StartIndex=part.Start,Length=Math.Min(part.Length,s.Length-part.Start)});
                if(mark.Ranges.Count>0)code.TextHighlighters.Add(mark);
            }
        }
        g.Tapped+=(_,_)=>{
            if(!ReferenceEquals(c.Rows,_comparison?.Rows)||r.Kind==TextChange.Equal||_work!=null)return;
            _hunk=HunkAt(i);_find=-1;UpdateBlock();
        };
        g.DoubleTapped+=(_,e)=>{
            if(!ReferenceEquals(c.Rows,_comparison?.Rows)||_merge==null)return;
            BeginEdit(e.GetPosition(g).X<g.ActualWidth/2,i);
            e.Handled=true;
        };
        host.Children.Add(g);
    }
}
