using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    sealed class ImagePane
    {
        readonly Canvas _stage;
        readonly Image _surface=new(){Stretch=Stretch.Fill,IsHitTestVisible=false};
        readonly Canvas _marks=new(){IsHitTestVisible=false};
        readonly TextBlock _message=Label("",13,A.Detail);
        WriteableBitmap? _buffer;

        internal ImagePane(Canvas stage)
        {
            _stage=stage;
            _message.TextWrapping=TextWrapping.Wrap;_message.TextAlignment=TextAlignment.Center;
            _stage.Children.Add(_surface);_stage.Children.Add(_marks);_stage.Children.Add(_message);
        }
        internal void Clear()
        {
            _surface.Source=null;_buffer=null;_marks.Children.Clear();_message.Text="";
        }
        internal void Show(PixelViewport.Tile? tile,string error,double dpi)
        {
            _stage.Clip=new RectangleGeometry{Rect=new Rect(0,0,_stage.ActualWidth,_stage.ActualHeight)};
            _marks.Children.Clear();
            if(tile is not {} view)
            {
                Clear();_message.Text=error;_message.Width=Math.Max(1,_stage.ActualWidth-32);
                Canvas.SetLeft(_message,16);Canvas.SetTop(_message,Math.Max(0,_stage.ActualHeight/2-14));return;
            }
            _message.Text="";
            if(_buffer==null||_buffer.PixelWidth!=view.Width||_buffer.PixelHeight!=view.Height)
            {
                _buffer=new WriteableBitmap(view.Width,view.Height);
                _surface.Source=_buffer;
            }
            // Same buffer upload as FluentSnap's editor preview. Canvas placement
            // stays pixel-aligned at the current monitor's rasterization scale.
            using(var s=_buffer.PixelBuffer.AsStream())s.Write(view.Pixels);
            _buffer.Invalidate();
            _surface.Width=view.Width/dpi;_surface.Height=view.Height/dpi;
            Canvas.SetLeft(_surface,view.X/dpi);Canvas.SetTop(_surface,view.Y/dpi);
        }
        internal void Outline(PixelRegion region,PixelViewport view,double dpi,bool selected,SolidColorBrush stroke)
        {
            double x=(region.X*view.Zoom+view.OriginX)/dpi-4,y=(region.Y*view.Zoom+view.OriginY)/dpi-4;
            double width=region.Width*view.Zoom/dpi+8,height=region.Height*view.Zoom/dpi+8;
            if(x>_stage.ActualWidth||y>_stage.ActualHeight||x+width<0||y+height<0)return;
            // Limit outline geometry at extreme zoom levels, while preserving
            // every edge that intersects the viewport.
            double startX=Math.Max(-15,x),startY=Math.Max(-15,y);
            var box=new Border{Width=Math.Min(_stage.ActualWidth+15,x+width)-startX,
                Height=Math.Min(_stage.ActualHeight+15,y+height)-startY,
                BorderThickness=new(selected?2.5:1.8),BorderBrush=stroke,CornerRadius=new(4),
                Child=new Border{BorderThickness=new(1),BorderBrush=new SolidColorBrush(Microsoft.UI.Colors.White),CornerRadius=new(2)}};
            Canvas.SetLeft(box,startX);Canvas.SetTop(box,startY);
            _marks.Children.Add(box);
        }
    }

    ImagePane _paneL=null!,_paneR=null!;
    bool _fit=true,_needsPaint;
    double _zoom=1,_centerX,_centerY;
    CancellationTokenSource? _paint;
    PixelViewport _view;
    double Dpi=>XamlRoot?.RasterizationScale??1;
    internal void DpiChanged()=>PaintImage();
    void SetupImages()
    {
        _paneL=new(StageL);_paneR=new(StageR);
        foreach(var stage in new[]{StageL,StageR})
        {
            Point? anchor=null;
            stage.SizeChanged+=(_,_)=>PaintImage();
            stage.PointerWheelChanged+=(_,e)=>{
                var pos=e.GetCurrentPoint(stage);
                if(pos.Properties.MouseWheelDelta==0)return;
                ZoomImage(pos.Properties.MouseWheelDelta>0?1.25:.8,pos.Position);
                e.Handled=true;
            };
            stage.Tapped+=(_,e)=>{
                if(_pixels is not {} p||_view.Zoom<=0)return;
                var pos=e.GetPosition(stage);
                var x=(pos.X*Dpi-_view.OriginX)/_view.Zoom;
                var y=(pos.Y*Dpi-_view.OriginY)/_view.Zoom;
                double margin=4*Dpi/_view.Zoom;
                for(int i=0;i<p.Regions.Count;i++)
                {
                    var r=p.Regions[i];
                    if(x<r.X-margin||x>r.X+r.Width+margin||y<r.Y-margin||y>r.Y+r.Height+margin)continue;
                    SelectRegion(i);break;
                }
            };
            stage.DoubleTapped+=(_,e)=>{if(_fit)ActualImage();else FitImage();e.Handled=true;};
            stage.PointerPressed+=(_,e)=>{
                var p=e.GetCurrentPoint(stage);
                if(!p.Properties.IsLeftButtonPressed||!stage.CapturePointer(e.Pointer))return;
                anchor=p.Position;e.Handled=true;
            };
            stage.PointerCaptureLost+=(_,_)=>anchor=null;
            stage.PointerReleased+=(_,e)=>{anchor=null;stage.ReleasePointerCapture(e.Pointer);};
            stage.PointerMoved+=(_,e)=>{
                var p=e.GetCurrentPoint(stage);
                if(anchor is {} previous&&p.Properties.IsLeftButtonPressed)
                {
                    anchor=p.Position;
                    if(!_fit)
                    {
                        _centerX-=(p.Position.X-previous.X)*Dpi/_zoom;
                        _centerY-=(p.Position.Y-previous.Y)*Dpi/_zoom;
                        PaintImage();
                    }
                }
                InspectPixel(p.Position);
            };
            stage.PointerExited+=(_,_)=>RegionInfo();
        }
    }
    void InspectPixel(Point point)
    {
        if(_pictures is not {} pair||_view.Zoom<=0)return;
        int x=(int)Math.Floor((point.X*Dpi-_view.OriginX)/_view.Zoom);
        int y=(int)Math.Floor((point.Y*Dpi-_view.OriginY)/_view.Zoom);
        if(x<0||y<0||x>=pair.Width||y>=pair.Height){RegionInfo();return;}
        string Color(PixelFrame? frame)
        {
            if(frame==null||x>=frame.Width||y>=frame.Height)return "—";
            int i=(y*frame.Width+x)*4;
            var b=frame.Bgra;
            return $"#{b[i+2]:X2}{b[i+1]:X2}{b[i]:X2}{b[i+3]:X2}";
        }
        PixelInfo.Text=$"({x}, {y})　左 {Color(pair.Left.Frame)}　右 {Color(pair.Right.Frame)}";
    }
    void FitImage(){_fit=true;PaintImage();}
    void ActualImage(){_fit=false;_zoom=1;PaintImage();}
    void ZoomImage(double factor,Point? anchor=null)
    {
        if(_pictures==null)return;
        double next=Math.Clamp(_zoom*factor,Math.Min(.01,_zoom),32);
        if(anchor is {} p)
        {
            _centerX+=(p.X-StageL.ActualWidth/2)*Dpi*(1/_zoom-1/next);
            _centerY+=(p.Y-StageL.ActualHeight/2)*Dpi*(1/_zoom-1/next);
        }
        _fit=false;_zoom=next;PaintImage();
    }
    PixelViewport ImageView(ImageComparisonView.Pair pair,double dpi)
    {
        int width=Math.Max(1,(int)Math.Round(StageL.ActualWidth*dpi));
        int height=Math.Max(1,(int)Math.Round(StageL.ActualHeight*dpi));
        int w=Math.Max(1,pair.Width),h=Math.Max(1,pair.Height);
        if(_fit)
        {
            _zoom=Math.Min(32,Math.Min(Math.Max(1,width-36*dpi)/w,Math.Max(1,height-36*dpi)/h));
            _centerX=w/2d;_centerY=h/2d;
        }
        double Clamp(double center,double length,int size)
        {
            double half=length/(2*_zoom);
            return half*2>=size?size/2d:Math.Clamp(center,half,size-half);
        }
        _centerX=Clamp(_centerX,width,w);_centerY=Clamp(_centerY,height,h);
        UpdateImageLabels();
        return new(width,height,(int)Math.Round(width/2d-_centerX*_zoom),
            (int)Math.Round(height/2d-_centerY*_zoom),_zoom);
    }
    void CancelPaint()
    {
        _needsPaint=false;_paint?.Cancel();_paint=null;_view=default;
    }
    // One active raster job per tab. Rapid drag and resize events collapse
    // into the latest projection without queuing intermediate image buffers.
    async void PaintImage()
    {
        if(!InImages||_pictures==null||_closed)return;
        _needsPaint=true;
        if(_paint!=null)return;
        using var job=new CancellationTokenSource();
        _paint=job;
        var ct=job.Token;
        try
        {
            while(_needsPaint&&!ct.IsCancellationRequested&&_pictures is {} pair&&InImages)
            {
                _needsPaint=false;
                if(StageL.ActualWidth<2||StageL.ActualHeight<2)break;
                double dpi=Dpi;
                var view=ImageView(pair,dpi);
                var mode=_imageMode;
                bool two=mode==ImageMode.Pair;
                var first=two?pair.Left.Frame:_composite;
                var second=two?pair.Right.Frame:null;
                bool dark=A.Dark;
                var (a,b)=await Task.Run(()=>{
                    PixelViewport.Tile? Project(PixelFrame? frame)=>frame==null?null:
                        view.Draw(frame,dark,mode==ImageMode.Difference,ct);
                    return (Project(first),Project(second));
                },ct);
                if(ct.IsCancellationRequested||_closed)return;
                if(mode!=_imageMode)continue;
                _view=view;
                _paneL.Show(a,pair.Left.Message,dpi);
                if(two)_paneR.Show(b,pair.Right.Message,dpi);
                if(_pixels is not {} p)continue;
                for(int i=0;i<p.Regions.Count;i++)
                {
                    bool current=i==_region;
                    if(!current&&(!two||!_markRegions))continue;
                    var brush=current?A.Accent:_hot;
                    _paneL.Outline(p.Regions[i],view,dpi,current,brush);
                    if(two)_paneR.Outline(p.Regions[i],view,dpi,current,brush);
                }
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested){AlertUser("预览失败。"+ex.Message);App.Log(ex);}
        }
        finally { if(_paint==job)_paint=null; }
    }
}
