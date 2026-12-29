namespace FluentDiff.Core;

// A viewport is in device pixels. Even at 3200% zoom the output buffer
// covers at most the visible part of the image. It never feeds the diff.
public readonly record struct PixelViewport(int Width, int Height, int OriginX, int OriginY, double Zoom)
{
    public readonly record struct Tile(int X, int Y, int Width, int Height, byte[] Pixels);
    public Tile? Draw(PixelFrame frame, bool dark, bool difference, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(Zoom) || Zoom <= 0) throw new ArgumentOutOfRangeException(nameof(Zoom));
        if (Width <= 0 || Height <= 0) return null;
        if (frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height > PixelComparison.MaxPixels ||
            frame.Bgra?.Length != frame.Width * frame.Height * 4)
            throw new InvalidDataException("图片尺寸或像素数据无效。");
        int x = Math.Max(0, OriginX), y = Math.Max(0, OriginY);
        int scaledWidth = (int)Math.Clamp(Math.Round(frame.Width * Zoom), 1, int.MaxValue);
        int scaledHeight = (int)Math.Clamp(Math.Round(frame.Height * Zoom), 1, int.MaxValue);
        int w = (int)(Math.Min(Width, (long)OriginX + scaledWidth) - x);
        int h = (int)(Math.Min(Height, (long)OriginY + scaledHeight) - y);
        if (w <= 0 || h <= 0) return null;
        if ((long)w*h > PixelComparison.MaxPixels) throw new InvalidDataException("预览区域过大，请缩小窗口。");
        var bytes = GC.AllocateUninitializedArray<byte>(w*h*4);
        var input = frame.Bgra;
        int xOffset = x-OriginX, yOffset = y-OriginY;
        bool reduce = Zoom < 1;
        double inv = 1/Zoom;
        // Partition the input into disjoint boxes when reducing. Keep thin marks
        // visible on a difference map, even at a fraction of native resolution.
        (int From,int End) Range(int position,int count,int extent)
        {
            if (reduce && extent == 1) return (0, count);
            int first = Math.Min(count-1,(int)((position+(reduce?0:.5))*inv));
            // Use exactly the rounded extent used for the output. Recomputing
            // it via count / inv can lose the last row at 65% of 10 px.
            int end = !reduce ? first + 1 : position + 1 == extent ? count :
                Math.Clamp((int)((position+1)*inv),first+1,count);
            return (first,end);
        }
        var xs = new (int From,int End)[w];
        for(int i=0;i<w;i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            xs[i]=Range(xOffset+i,frame.Width,scaledWidth);
        }
        int dest=0;
        for(int j=0;j<h;j++)
        {
            token.ThrowIfCancellationRequested();
            var (top,bottom)=Range(yOffset+j,frame.Height,scaledHeight);
            for(int i=0;i<w;i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var (start,end)=xs[i];
                int checker = (((i+xOffset)/10+(j+yOffset)/10)&1)==0 ? (dark?54:237) : (dark?64:248);
                int origin=(top*frame.Width+start)*4;
                if (bottom-top==1 && end-start==1 && input[origin+3]==255)
                {
                    bytes[dest++]=input[origin];bytes[dest++]=input[origin+1];
                    bytes[dest++]=input[origin+2];bytes[dest++]=255;
                    continue;
                }
                long blue=0,green=0,red=0,alpha=0;
                int highlight=-1;
                for(int sy=top;sy<bottom;sy++)
                {
                    if (sy != top && (sy & 63) == 0) token.ThrowIfCancellationRequested();
                    int p=(sy*frame.Width+start)*4;
                    for(int sx=start;sx<end;sx++,p+=4)
                    {
                        if (sx != start && (sx & 16383) == 0) token.ThrowIfCancellationRequested();
                        int a=input[p+3];
                        if(difference && a==255 && (input[p+2]==255 || input[p]==239))highlight=p;
                        blue+=input[p]*a; green+=input[p+1]*a; red+=input[p+2]*a; alpha+=a;
                    }
                }
                if (highlight>=0)
                {
                    bytes[dest++]=input[highlight];bytes[dest++]=input[highlight+1];
                    bytes[dest++]=input[highlight+2];bytes[dest++]=255;
                    continue;
                }
                long scale=(long)(end-start)*(bottom-top)*255, bg=(scale-alpha)*checker+scale/2;
                bytes[dest++]=(byte)((blue+bg)/scale);
                bytes[dest++]=(byte)((green+bg)/scale);
                bytes[dest++]=(byte)((red+bg)/scale);
                bytes[dest++]=255;
            }
        }
        return new(x,y,w,h,bytes);
    }
}
