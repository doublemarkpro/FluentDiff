using Windows.Graphics.Imaging;
namespace FluentDiff;

// From FluentGit 2432653, ImageComparisonView.Supports / PanelAsync and
// ApplicationIcon's BitmapDecoder path. Retain a valid side if the other
// cannot be decoded. Never use the 1280 px history thumbnail for statistics.
internal static class ImageComparisonView
{
    static readonly HashSet<string> Extensions=new(StringComparer.OrdinalIgnoreCase)
        { ".png",".jpg",".jpeg",".bmp",".gif",".ico",".webp",".tif",".tiff",".jpe",".jfif",".avif",".heic",".heif" };

    public static bool Supports(string? path)=>path!=null&&Extensions.Contains(Path.GetExtension(path));

    internal sealed record Side(PixelFrame? Frame,long Length,uint FrameCount,string Message);
    internal sealed record Pair(Side Left,Side Right,PixelComparison? Comparison,bool RawEqual,string Warning)
    {
        public int Width=>Math.Max(Left.Frame?.Width??0,Right.Frame?.Width??0);
        public int Height=>Math.Max(Left.Frame?.Height??0,Right.Frame?.Height??0);
    }
    const long MaxLength=64L*1024*1024;
    static FileStream? TryOpen(string? path,out string reason)
    {
        reason="";
        if(path==null){reason="此侧不存在";return null;}
        try
        {
            var info=new FileInfo(path);
            if(!info.Exists||(info.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                reason="请选择普通图片文件";
            else if(info.Length>MaxLength)reason="图片文件超过 64 MiB";
            else return new(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){reason=ex.Message;}
        return null;
    }

    public static Task<Pair> ReadAsync(string? left,string? right,int tolerance,CancellationToken token)=>
        Task.Run(async ()=>{
            using var a=TryOpen(left,out var l);
            using var b=TryOpen(right,out var r);
            token.ThrowIfCancellationRequested();
            // Both handles exclude Windows writers for the byte check and both decodes.
            bool same=false;
            if(a!=null&&b!=null)
            {
                var row=await FolderComparer.CompareFilesAsync(left!,right!,token);
                if(row.Status is not (FolderStatus.Same or FolderStatus.Different))
                    throw new IOException(row.Detail);
                same=row.Status==FolderStatus.Same;
            }
            var x=await Decode(a,l,token);
            var y=same?x:await Decode(b,r,token);
            token.ThrowIfCancellationRequested();
            if(x.Frame==null||y.Frame==null)
                return new Pair(x,y,null,same,string.Join("　",new[]{
                    x.Frame==null?"左侧 "+x.Message:"",y.Frame==null?"右侧 "+y.Message:""}.Where(m=>m.Length>0)));
            try { return new Pair(x,y,PixelComparison.Compare(x.Frame,y.Frame,tolerance,token),same,""); }
            catch(InvalidDataException ex){return new Pair(x,y,null,same,ex.Message);}
        },token);

    static async Task<Side> Decode(FileStream? file,string error,CancellationToken token)
    {
        if(file==null)return new(null,0,0,error);
        var length=file.Length;
        if(length>MaxLength)return new(null,length,0,"图片文件超过 64 MiB");
        try
        {
            using var source=file.AsRandomAccessStream();
            var decoder=await BitmapDecoder.CreateAsync(source).AsTask(token);
            var width=decoder.OrientedPixelWidth;
            var height=decoder.OrientedPixelHeight;
            if(width==0||height==0||(ulong)width*height>PixelComparison.MaxPixels)
                return new(null,length,0,$"{width} × {height} 超出 16,777,216 像素上限");
            var data=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Straight,new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,ColorManagementMode.ColorManageToSRgb).AsTask(token);
            token.ThrowIfCancellationRequested();
            var pixels=data.DetachPixelData();
            if(pixels.Length!=width*height*4)throw new InvalidDataException();
            return new(new PixelFrame((int)width,(int)height,pixels),length,decoder.FrameCount,"");
        }
        catch(Exception ex) when(ex is not (OperationCanceledException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            return new(null,length,0,"无法解码，请检查文件内容或系统图像编解码器");
        }
    }
}
