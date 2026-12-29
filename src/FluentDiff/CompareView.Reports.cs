using FluentDiff.Engineering;
using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    bool HasReport=>IsFolder?_folders!=null:_page==Page.File&&(_comparison!=null||_maps!=null||_bytes!=null||_pixels!=null||_document!=null||_large!=null);
    void SetupReports()
    {
        var flyout=new Flyout();
        ExportButton.Flyout=flyout;
        flyout.Opening+=(_,_)=>{
            var panel=new StackPanel{Spacing=9,Width=278};
            panel.Children.Add(StrongLabel("导出差异报告",16));
            var scope=new CheckBox{FontSize=13,MinHeight=28};
            string description;
            if(IsFolder)
            {
                scope.Content="仅导出当前列表中的项目";
                scope.IsChecked=_pathFilter!=null;
                description=(_pathFilter==null?"默认导出完整目录结果。":"已启用路径过滤，取消勾选将导出完整目录。")+"仅列相对路径、大小和状态，排除已识别的敏感项。";
            }
            else if(_large!=null)
            {
                scope.Visibility=Visibility.Collapsed;
                description="导出完整字节统计与前 100,000 个差异区间的偏移和长度。报告不含文件内容。";
            }
            else if(_document!=null)
            {
                scope.Content="附上两侧值与说明";
                scope.IsChecked=_document.Kind==DocumentKind.Archive;
                description="仅导出当前筛选范围内的差异。工作表名、路径或首列键会写入报告，请检查敏感内容。";
            }
            else if(_pixels is {} image)
            {
                scope.Visibility=Visibility.Collapsed;
                description=$"导出尺寸、像素统计和差异区域坐标。通道容差为 {image.Tolerance}，报告不包含原图。";
            }
            else if(_maps!=null)
            {
                scope.Content="仅导出当前分组（"+GroupTitle(_group)+"）";
                description="默认导出用量汇总和全部四组明细。包含符号名称，忽略搜索筛选。";
            }
            else if(_bytes!=null)
            {
                scope.Visibility=Visibility.Collapsed;
                description="包含完整统计和前 1,000 个差异区间的起止位置，不附原始字节。";
            }
            else
            {
                scope.Content="附上差异行原文（可能含敏感内容）";
                scope.Visibility=Visible(_binary==null);
                description=_binary==null?"默认仅导出比较规则、差异行号和统计。":"仅导出字节核验结论和有限预览区的统计。";
            }
            var hint=Label(description,13,A.Detail);hint.TextWrapping=TextWrapping.Wrap;
            panel.Children.Add(hint);panel.Children.Add(scope);
            var destination=new TextBox { PlaceholderText="可选 · 输入新文件完整路径",FontSize=13,
                IsSpellCheckEnabled=false,IsTextPredictionEnabled=false };
            AutomationProperties.SetName(destination,"报告路径");
            ToolTipService.SetToolTip(destination,"留空则通过保存窗口选择位置。直接输入路径只会新建文件。");
            panel.Children.Add(destination);
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
            foreach(var format in Enum.GetValues<ReportFormat>())
            {
                var button=Ui.Button(format==ReportFormat.Html?"保存 HTML…":"保存 CSV…","\uE74E",()=>{
                    flyout.Hide();
                    if(_work!=null||!HasReport)return;
                    var snapshot=ReportSnapshot(scope.IsChecked==true);
                    string path=destination.Text.TrimStart().Trim('"');
                    Run(token=>SaveReport(snapshot,format,path,token));
                });
                if(format==ReportFormat.Html)button.Background=A.Selection;
                row.Children.Add(button);
            }
            panel.Children.Add(row);
            flyout.Content=panel;
        };
    }
    // Capture one comparison before showing the picker. Never read a mutable
    // view model or WinUI properties from the report writer thread.
    sealed record Snapshot(Func<DiffReport> Create,string?[] Files,string?[] Folders);
    Snapshot ReportSnapshot(bool option)
    {
        bool folder=IsFolder;
        string? l=folder?_rootL:_left,r=folder?_rootR:_right;
        string left=l==null?_paste?"左侧文本":"左侧不存在":ReportExporter.DisplayName(l);
        string right=r==null?_paste?"右侧文本":"右侧不存在":ReportExporter.DisplayName(r);
        // Distinguish same-name builds under a shared project without exporting
        // a drive, home directory, or a full repository location.
        if(l!=null&&r!=null&&left==right&&left!="敏感项")
        {
            string? a=Path.GetDirectoryName(l),b=Path.GetDirectoryName(r);
            for(int depth=0;depth<2&&a!=null&&b!=null;depth++)
            {
                if(Path.GetDirectoryName(a) is {} parent&&parent.Equals(Path.GetDirectoryName(b),StringComparison.OrdinalIgnoreCase)
                    &&!Path.EndsInDirectorySeparator(parent)&&!a.Equals(b,StringComparison.OrdinalIgnoreCase))
                {
                    left=Path.GetRelativePath(parent,l);right=Path.GetRelativePath(parent,r);
                    break;
                }
                a=Path.GetDirectoryName(a);b=Path.GetDirectoryName(b);
            }
        }
        string?[] files=folder?[]:[l,r];
        string?[] folders=folder||_fromFolder?[_rootL,_rootR]:[];
        if(folder&&_folders is {} scan)
        {
            if(option)FlushFolderSearch();
            var rows=option?_visible.ToArray():scan.Rows;
            return new(()=>ComparisonReports.Folder(left,right,rows,scan.Cancelled,option),files,folders);
        }
        if(_large is {} stream)return new(()=>LargeReport(left,right,stream),files,folders);
        if(_document is {} document)
        {
            if(Search.Text!=_documentQuery){_debounce.Stop();FilterDocument();}
            var rows=_documentRows;
            return new(()=>ComparisonReports.Document(left,right,document,rows,option),files,folders);
        }
        if(_pixels is {} image)
        {
            bool same=_rawImageEqual;
            bool multiple=_pictures is { Left.FrameCount:>1 } or { Right.FrameCount:>1 };
            return new(()=>{
                var report=image.CreateReport(left,right,same);
                var note=multiple?"多帧图片只比较首帧。":"";
                return report with {Description=note+"按 EXIF 方向解码为 sRGB 8 位通道。"+report.Description};
            },files,folders);
        }
        if(_maps is {} pair)
        {
            MapGroup? group=option?_group:null;
            return new(()=>ComparisonReports.Maps(left,right,pair.Before,pair.After,group),files,folders);
        }
        if(_bytes is {} data)
        {
            bool firmware=_mode==FileModeChoice.Firmware;
            uint a=_leftBase,b=_rightBase;
            return new(()=>ComparisonReports.Bytes(left,right,data,firmware,data.RawEqual,a,b),files,folders);
        }
        var text=_comparison!;
        var rules=_textOptions;var preview=_binary;
        bool unsaved=Dirty;
        return new(()=>{
            var report=ComparisonReports.Text(left,right,text,rules,preview,option&&preview==null);
            return unsaved?report with {Description="基于未保存的编辑内容。"+report.Description}:report;
        },files,folders);
    }
    async Task SaveReport(Snapshot snapshot,ReportFormat format,string path,CancellationToken token)
    {
        string ext=format==ReportFormat.Html?".html":".csv";
        try
        {
            bool pickerUsed=path.Length==0;
            if(pickerUsed)
            {
                var picker=new FileSavePicker(_window.AppWindow.Id){
                    DefaultFileExtension=ext,SuggestedFileName="FluentDiff-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+ext};
                picker.FileTypeChoices.Add(format==ReportFormat.Html?"HTML 报告":"CSV 表格",[ext]);
                var target=await picker.PickSaveFileAsync();
                token.ThrowIfCancellationRequested();
                if(target==null)return;
                path=target.Path;
            }
            else
            {
                if(!Path.IsPathFullyQualified(path))throw new ArgumentException("请填写完整的报告路径，或留空通过保存窗口选择位置。");
                SyncIO.ValidatePathSpelling(path);
                if(!Path.HasExtension(path))path+=ext;
            }
            Status.Text="正在导出报告…";
            var report=await Task.Run(()=>{
                ReportDestination.Validate(path,snapshot.Files,snapshot.Folders);
                if(!pickerUsed&&File.Exists(path))throw new IOException("文件已存在。请更换报告名称，或留空通过保存窗口确认替换。");
                return snapshot.Create();
            },token);
            await ReportExporter.ExportAsync(report,path,format,token,overwrite:pickerUsed);
            token.ThrowIfCancellationRequested();
            Status.Text="已导出报告　"+path;ToolTipService.SetToolTip(Status,Status.Text);
        }
        catch(Exception ex) when(!token.IsCancellationRequested)
        {
            Status.Text="报告未导出";AlertUser(ex.Message);
        }
    }
}
