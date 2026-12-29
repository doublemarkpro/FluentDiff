using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    enum ImageMode { Pair, Overlay, Difference }
    bool InImages=>_page==Page.File&&_mode==FileModeChoice.Image;
    ImageMode _imageMode;
    ImageComparisonView.Pair? _pictures;
    PixelComparison? _pixels;
    PixelFrame? _composite;
    bool _rawImageEqual,_markRegions=true,_computingEffect;
    int _tolerance,_blend=50,_region=-1;
    TextBlock? _regionNumber,_zoomLabel;
    readonly SolidColorBrush _hot=new(Windows.UI.Color.FromArgb(255,255,96,56));
    readonly SolidColorBrush _missing=new(Windows.UI.Color.FromArgb(255,54,202,239));

    public void OpenImages()
    {
        var folder=Path.Join(AppContext.BaseDirectory,"Samples","Images");
        LoadPaths(Path.Join(folder,"Board-A.png"),Path.Join(folder,"Board-B.png"));
    }
    void ClearImages(bool reset)
    {
        CancelPaint();
        _pictures=null;_pixels=null;_composite=null;_region=-1;_computingEffect=false;
        _zoomLabel=_regionNumber=null;
        _paneL.Clear();_paneR.Clear();ImageControls.Children.Clear();ImageLegend.Children.Clear();
        PixelInfo.Text="";
        if(reset)
        {
            _tolerance=0;_blend=50;_markRegions=true;
            _imageMode=ImageMode.Pair;_fit=true;_zoom=1;
        }
    }
    async Task LoadImages(CancellationToken token)
    {
        Display(Page.File);
        Status.Text="正在读取原图并计算像素差异…";
        ImageNameL.Text="左   "+(_left==null?"此侧不存在":NameOf(_left));
        ImageNameR.Text="右   "+(_right==null?"此侧不存在":NameOf(_right));
        ImageMetaL.Text=ImageMetaR.Text="";
        var result=await ImageComparisonView.ReadAsync(_left,_right,_tolerance,token);
        token.ThrowIfCancellationRequested();
        var mode=result.Comparison==null?ImageMode.Pair:_imageMode;
        var composite=await CompositeAsync(mode,result.Comparison,_blend,token);
        token.ThrowIfCancellationRequested();
        _pictures=result;_pixels=result.Comparison;_rawImageEqual=result.RawEqual;
        _composite=composite;_imageMode=mode;
        string Meta(ImageComparisonView.Side side)=>side.Frame is {} p
            ?$"{p.Width} × {p.Height}    {Size(side.Length)}"+(side.FrameCount>1?$"    第 1/{side.FrameCount} 帧":""):"";
        ImageMetaL.Text=Meta(result.Left);ImageMetaR.Text=Meta(result.Right);
        if(result.Warning.Length>0&&result.Left.Frame!=null&&result.Right.Frame!=null)AlertUser(result.Warning);
        _centerX=result.Width/2d;_centerY=result.Height/2d;
        ImageActions();ShowImageMode();FocusView();
    }
    static Task<PixelFrame?> CompositeAsync(ImageMode mode,PixelComparison? comparison,int blend,CancellationToken token)
    {
        if(mode==ImageMode.Pair||comparison==null)return Task.FromResult<PixelFrame?>(null);
        return Task.Run<PixelFrame?>(()=>mode==ImageMode.Overlay
            ?comparison.Blend(blend,token):comparison.MakeDifference(token),token);
    }
    void RefreshImages()
    {
        PictureHeader.Background=PictureFooter.Background=A.Header;
        PictureHeader.BorderBrush=PictureFooter.BorderBrush=PictureSplit.Background=PictureArea.Background=A.Border;
        ImageMetaL.Foreground=ImageMetaR.Foreground=PixelInfo.Foreground=A.Detail;
        ImageNameL.Foreground=ImageNameR.Foreground=A.Text;
        StageL.Background=StageR.Background=A.Paper;
        if(InImages&&_pictures!=null){ImageActions();PaintImage();}
    }
    void ImageActions()
    {
        Actions.Children.Clear();Nav.Children.Clear();
        bool compact=_widthMode<2;
        Actions.Children.Add(Ui.Button(_fromFolder?"返回目录":"返回","\uE72B",Back));
        foreach(var (mode,caption,glyph) in new[]{
            (ImageMode.Pair,"并排","\uE8A1"),(ImageMode.Overlay,"叠加","\uE8C8"),(ImageMode.Difference,"像素差异","\uE9D9")})
        {
            var b=Ui.Button(caption,compact?"":glyph,()=>SetImageMode(mode));
            b.IsEnabled=mode==ImageMode.Pair||_pixels!=null;
            if(mode==_imageMode)b.Background=A.Selection;
            Actions.Children.Add(b);
        }
        void Command(string name,string glyph,Action command,string? tip=null,bool show=false)
        {
            var b=Ui.Button(show&&!compact?name:"",glyph,command,tip??name);
            AutomationProperties.SetName(b,name);
            if(_widthMode==0)b.Padding=new(5,0,5,0);
            Nav.Children.Add(b);
        }
        Command("缩小","\uE71F",()=>ZoomImage(.8),"缩小 (Ctrl+-)");
        _zoomLabel=Label("",12.5,A.Detail);
        _zoomLabel.MinWidth=48;_zoomLabel.TextAlignment=TextAlignment.Center;
        Nav.Children.Add(_zoomLabel);
        Command("放大","\uE8A3",()=>ZoomImage(1.25),"放大 (Ctrl++)");
        Command("适应窗口","\uE9A6",FitImage,"适应窗口 (Ctrl+0)",true);
        var actual=Ui.Button(compact?"1:1":"实际大小","",ActualImage,"实际大小 (Ctrl+1)");
        AutomationProperties.SetName(actual,"实际大小");
        Nav.Children.Add(actual);
        Nav.Children.Add(new Border{Width=1,Height=17,Background=A.Border,Margin=new(7,0,7,0)});
        _regionNumber=Label("",12.5,A.Detail);
        Nav.Children.Add(_regionNumber);
        Command("上一处差异 (F7)","\uE74A",()=>StepImage(-1));
        Command("下一处差异 (F8)","\uE74B",()=>StepImage(1));
        UpdateImageLabels();
    }
    void UpdateImageLabels()
    {
        if(_zoomLabel!=null)_zoomLabel.Text=_zoom<.001?"<0.1%":$"{_zoom*100:0.#}%";
        if(_regionNumber!=null)
        {
            int total=_pixels?.Regions.Count??0;
            _regionNumber.Text=_region<0?$"{total:N0} 处":$"{_region+1} / {total}";
        }
    }
    void ImageSummary()
    {
        if(_pixels is {} p)
        {
            string raw=_rawImageEqual?"原始字节相同":"原始字节不同";
            string shape=p.SizeDifferencePixels>0?"　尺寸不同":"";
            string changed=p.ChangedPixels==0?(p.Tolerance==0?"像素相同":"容差内像素一致"):
                $"差异像素 {p.ChangedPixels:N0} / {p.TotalPixels:N0}   ({100d*p.ChangedPixels/p.TotalPixels:0.####}%)";
            Status.Text=$"{raw}{shape}　{changed}　{p.Regions.Count:N0} 个区域　最大通道差 {p.MaxDifference}"
                +(_tolerance!=0?$"　容差 {_tolerance}":"");
        }
        else Status.Text=_pictures?.Warning??"正在读取图片…";
        ToolTipService.SetToolTip(Status,Status.Text);
        RegionInfo();UpdateImageLabels();
    }
    void RegionInfo()
    {
        if(_pixels is not {} p){PixelInfo.Text="";return;}
        if(_region>=0&&_region<p.Regions.Count)
        {
            var r=p.Regions[_region];
            PixelInfo.Text=$"区域 {_region+1}　({r.X}, {r.Y})　{r.Width} × {r.Height}　{r.ChangedPixels:N0} 个差异像素";
        }
        else PixelInfo.Text=_imageMode switch {
            ImageMode.Pair=>"移动指针查看两侧像素值",
            ImageMode.Overlay=>"左上角对齐，按透明度混合",
            _=>"任一通道差值超过容差即标记"};
    }
    void ShowImageMode()
    {
        bool pair=_imageMode==ImageMode.Pair;
        StageR.Visibility=Visible(pair);
        PictureArea.ColumnDefinitions[1].Width=pair?new GridLength(1,GridUnitType.Star):new GridLength(0);
        PictureArea.ColumnSpacing=pair?1:0;
        _paneL.Clear();_paneR.Clear();
        ImageControls.Children.Clear();ImageLegend.Children.Clear();
        if(pair&&_pixels!=null)
        {
            var check=new CheckBox{Content="标出差异",IsChecked=_markRegions,FontSize=13,MinWidth=0};
            check.Resources["CheckBoxCheckBackgroundFillChecked"]=A.Accent;
            check.Click+=(_,_)=>{
                _markRegions=check.IsChecked==true;
                if(!_markRegions){_region=-1;RegionInfo();}
                PaintImage();
            };
            ImageControls.Children.Add(check);
        }
        else if(!pair)
        {
            bool overlay=_imageMode==ImageMode.Overlay;
            string title=overlay?"右图占比":"通道容差";
            var slider=new Slider{Minimum=0,Maximum=overlay?100:255,StepFrequency=1,Width=162,
                Value=overlay?_blend:_tolerance,Foreground=A.Accent,VerticalAlignment=VerticalAlignment.Center};
            AutomationProperties.SetName(slider,title);
            ImageControls.Children.Add(Label(title));
            var number=Label("",13,A.Accent);number.MinWidth=41;
            void Number()=>number.Text=slider.Value.ToString("0")+(overlay?"%":"");
            Number();
            slider.ValueChanged+=(_,e)=>{
                Number();
                if(InImages&&slider.Parent==ImageControls)ChangeImageSetting(overlay,(int)e.NewValue,slider);
            };
            ImageControls.Children.Add(slider);ImageControls.Children.Add(number);
        }
        if(_imageMode==ImageMode.Difference)
        {
            void Key(SolidColorBrush color,string text)
            {
                ImageLegend.Children.Add(new Border{Background=color,CornerRadius=new(2),Height=10,Width=10});
                ImageLegend.Children.Add(Label(text,12,A.Detail));
            }
            Key(_hot,"像素变化");Key(_missing,"仅单侧");
        }
        else ImageLegend.Children.Add(Label("滚轮缩放 · 拖动查看",12,A.Detail));
        ImageSummary();PaintImage();
    }
    void SetImageMode(ImageMode next)
    {
        if(_pictures==null||_pixels is not {} p||_work!=null||next==_imageMode)return;
        int blend=_blend;
        Run(async token=>{
            var frame=await CompositeAsync(next,p,blend,token);
            token.ThrowIfCancellationRequested();
            _imageMode=next;_composite=frame;
            ImageActions();ShowImageMode();
        });
    }
    bool _handleSlider=true;
    void ChangeImageSetting(bool overlay,int value,Slider slider)
    {
        if(!_handleSlider||_pixels is not {} p)return;
        void Restore()
        {
            _handleSlider=false;slider.Value=overlay?_blend:_tolerance;_handleSlider=true;
        }
        if(_work!=null&&!_computingEffect){Restore();return;}
        Run(async token=>{
            _computingEffect=true;
            try
            {
                await Task.Delay(75,token);
                var result=overlay?p:await Task.Run(()=>PixelComparison.Compare(p.Left,p.Right,value,token),token);
                token.ThrowIfCancellationRequested();
                var frame=await CompositeAsync(_imageMode,result,value,token);
                token.ThrowIfCancellationRequested();
                if(overlay)_blend=value;
                else {_tolerance=value;_region=-1;}
                _pixels=result;_composite=frame;
                ImageSummary();PaintImage();
            }
            finally
            {
                if(_work?.Token==token){_computingEffect=false;Restore();}
            }
        });
    }
    void StepImage(int direction)
    {
        if(_pixels is not {Regions.Count:>0} p)return;
        int count=p.Regions.Count;
        SelectRegion(direction switch{-2=>0,2=>count-1,_=>Math.Clamp(_region+direction,0,count-1)});
    }
    void SelectRegion(int index)
    {
        if(_pixels is not {} p||index<0||index>=p.Regions.Count)return;
        _region=index;
        var r=p.Regions[_region];
        _centerX=r.X+r.Width/2d;_centerY=r.Y+r.Height/2d;
        // Bring even a one-pixel change into view without forcing a fit on every step.
        if(Math.Max(r.Width,r.Height)*_zoom<20){_fit=false;_zoom=Math.Min(32,Math.Max(_zoom,20d/Math.Max(r.Width,r.Height)));}
        RegionInfo();PaintImage();
    }
}
