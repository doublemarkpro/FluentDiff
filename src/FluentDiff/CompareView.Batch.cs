using FluentDiff.Engineering;
using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class MainWindow
{
    internal void OpenJob(BatchJob job,BatchMode mode)
    {
        var view=NewTab();
        if(mode==BatchMode.Auto&&job.ByKey)mode=BatchMode.Table;
        if(mode==BatchMode.Auto){if(job.Rules!=null)view.SetRules(job.Rules);view.LoadPaths(job.Left,job.Right);return;}
        view.RestoreTab(new(mode==BatchMode.Bytes?"Large":mode.ToString(),job.Left,job.Right,
            job.Rules??CompareRules.Presets[0],ByKey:job.ByKey));
    }
}

public sealed partial class CompareView
{
    internal bool InBatch=>_page==Page.Batch;
    readonly List<BatchJob> _jobs=[];
    BatchResult[] _results=[];
    int _finished;
    bool _planDirty,_batchRunning;
    int BatchIndex=>BatchRows.SelectedIndex;
    readonly List<Button> _batchButtons=[];
    Button? _runJobs,_saveJobs,_saveResults,_removeJob,_openJob;
    void SetupBatch()
    {
        BatchModePicker.ItemsSource=Enum.GetValues<BatchMode>().Select(BatchRunner.ModeName).Append("表格 · 首列").ToArray();
        BatchModePicker.SelectedIndex=0;
        BatchAdd.Click+=(_,_)=>AddJob();
        BatchExample.Click+=(_,_)=>ExampleJobs();
        BatchRows.SelectionChanged+=(_,_)=>UpdateBatchButtons();
        BatchRows.DoubleTapped+=(_,e)=>{if(Ancestor<ListViewItem>(e.OriginalSource as DependencyObject)!=null)OpenJob();};
    }
    internal void OpenBatch(bool demo=false,string? path=null)
    {
        if(_page!=Page.Home||Working)return;
        ClearData();_rootL=LeftPath.Text;_rootR=RightPath.Text;
        Display(Page.Batch);
        if(demo){ExampleJobs();RunBatch();}
        else if(path!=null)ImportJobs(path);
        else FocusView();
    }
    bool HandleBatchKey(VirtualKey key,bool ctrl,bool shift,TextBox? focus)
    {
        if(key==VirtualKey.Escape&&Working){_work?.Cancel();return true;}
        if(Working)return false;
        if(key==VirtualKey.F5||ctrl&&key==VirtualKey.Enter)RunBatch();
        else if(ctrl&&shift&&key==VirtualKey.S)Swap();
        else if(ctrl&&key==VirtualKey.S)SaveBatch(false);
        else if(ctrl&&key==VirtualKey.E)SaveBatch(true);
        else if(key==VirtualKey.Enter&&(focus==LeftPath||focus==RightPath))AddJob();
        else if(key==VirtualKey.Enter&&Ancestor<ListView>(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as DependencyObject)==BatchRows)OpenJob();
        else if(key==VirtualKey.Delete&&focus==null)RemoveJob();
        else return false;
        return true;
    }
    void ExampleJobs()
    {
        if(Working||_jobs.Count!=0)return;
        string Pair(string version,string file)=>Path.Join(AppContext.BaseDirectory,"Samples","Documents","v"+version,file);
        foreach(var name in new[]{"Sensors.xlsx","Channels.csv","Firmware.zip","Device.json","Board.xml"})
            _jobs.Add(new(Pair("1.8",name),Pair("1.9",name),ByKey:name is "Sensors.xlsx" or "Channels.csv"));
        string Source(string version,string relative)=>Path.Join(AppContext.BaseDirectory,"Samples","Sensor_v"+version,relative);
        foreach(var path in new[]{"Core/main.c","Core/sensor.h","Drivers/uart.c","README.md"})
            _jobs.Add(new(Source("1.8",path),Source("1.9",path),BatchMode.Text));
        _jobs.Add(new(Source("1.8","Release/Sensor.bin"),Source("1.9","Release/Sensor.bin"),BatchMode.Bytes));
        _jobs.Add(new(Source("1.8","Core"),Source("1.9","Core"),BatchMode.Folders));
        ResetResults(0);
    }
    void AddJob()
    {
        if(Working)return;
        try
        {
            if(_jobs.Count>=BatchRunner.MaxJobs)throw new ArgumentException("每批最多 1,000 对。请另建一批。");
            static string Full(string raw)
            {
                var value=raw.TrimStart().Trim('"');
                SyncIO.ValidatePathSpelling(value);
                if(string.IsNullOrWhiteSpace(value))throw new ArgumentException("请先选择左右两侧文件或目录。");
                return Path.GetFullPath(value);
            }
            int index=BatchModePicker.SelectedIndex;
            bool byKey=index==Enum.GetValues<BatchMode>().Length;
            _jobs.Add(new(Full(LeftPath.Text),Full(RightPath.Text),byKey?BatchMode.Table:(BatchMode)index,byKey));
            _planDirty=true;
            LeftPath.Text=RightPath.Text="";
            ResetResults(_jobs.Count-1);
            LeftPath.Focus(FocusState.Programmatic);
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
    void RemoveJob()
    {
        int i=BatchIndex;
        if(Working||i<0||i>=_jobs.Count)return;
        _jobs.RemoveAt(i);_planDirty=_jobs.Count!=0;
        ResetResults(Math.Min(i,_jobs.Count-1));
    }
    void OpenJob()
    {
        int i=BatchIndex;
        if(Working||i<0||i>=_jobs.Count)return;
        _window.OpenJob(_jobs[i],i<_finished?_results[i].Mode:_jobs[i].Mode);
    }
    void ResetResults(int selected)
    {
        Alert.Visibility=Visibility.Collapsed;
        _finished=0;_results=new BatchResult[_jobs.Count];
        RenderBatch(selected);_window.RenderTabs();
    }
    void ImportJobs(string? path=null)
    {
        if(Working)return;
        Run(async token=>{
            if(path==null)
            {
                var picker=new FileOpenPicker(_window.AppWindow.Id);
                picker.FileTypeFilter.Add(".json");
                if(await picker.PickSingleFileAsync() is not {} file)return;
                path=file.Path;
            }
            var jobs=await Task.Run(()=>BatchFile.Load(path),token);
            token.ThrowIfCancellationRequested();
            if(_jobs.Count+jobs.Length>BatchRunner.MaxJobs)throw new InvalidDataException("合并清单后将超过 1,000 个任务。请新建一批。");
            int first=_jobs.Count;
            _planDirty=first>0;_jobs.AddRange(jobs);
            ResetResults(first);
            Status.Text=$"已导入 {jobs.Length} 个任务　核对路径后点「开始批量比较」";
        });
    }
    void SaveBatch(bool report)
    {
        if(_jobs.Count==0||Working||report&&_finished!=_jobs.Count)return;
        Run(async token=>{
            var picker=new FileSavePicker(_window.AppWindow.Id){
                SuggestedFileName=(report?"对比结果-":"批量清单-")+DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                DefaultFileExtension=report?".html":".json"};
            if(report)
            {
                picker.FileTypeChoices.Add("HTML 报告",[".html"]);
                picker.FileTypeChoices.Add("CSV 表格",[".csv"]);
            }
            picker.FileTypeChoices.Add(report?"JSON 报告":"JSON 任务清单",[".json"]);
            if(await picker.PickSaveFileAsync() is not {} file)return;
            token.ThrowIfCancellationRequested();
            var path=file.Path;
            if(report)await Engineering.Automation.SaveReportAsync(path,_results,token);
            else
            {
                var jobs=_jobs.ToArray();
                await Task.Run(()=>BatchFile.Save(path,jobs),token);
                _planDirty=false;_window.RenderTabs();
            }
            Status.Text=(report?"已导出报告　":"已保存任务清单　")+path;
            ToolTipService.SetToolTip(Status,Status.Text);
        });
    }
    void RunBatch()
    {
        if(Working||_jobs.Count==0)return;
        Run(async token=>{
            _batchRunning=true;_finished=0;
            _results=new BatchResult[_jobs.Count];
            RenderBatch(0);
            long last=Environment.TickCount64;
            var status=new Progress<BatchResult>(result=>{
                if(!_batchRunning||_work?.Token!=token||_finished>=_results.Length)return;
                _results[_finished++]=result;
                if(Environment.TickCount64-last>160)
                {
                    last=Environment.TickCount64;
                    ShowBatchRows(_finished-1);
                }
            });
            try
            {
                var results=await BatchRunner.RunAsync(_jobs,status,token);
                token.ThrowIfCancellationRequested();
                _results=results;_finished=results.Length;
            }
            finally
            {
                _batchRunning=false;
                if(!_closed&&_work?.Token==token)ShowBatchRows(0);
            }
        });
    }
    void RenderBatch(int? selected=null)
    {
        if(!InBatch)return;
        var current=selected??BatchIndex;
        BatchRows.Background=A.Paper;BatchHeader.Background=BatchFooter.Background=A.Header;
        BatchMetrics.Background=A.Frame;
        BatchHeader.BorderBrush=BatchFooter.BorderBrush=A.Border;BatchDetail.Foreground=A.Detail;
        BatchAdd.Foreground=A.Accent;BatchAdd.Background=A.Selection;
        Actions.Children.Clear();Nav.Children.Clear();BatchExtras.Children.Clear();_batchButtons.Clear();
        Button Action(StackPanel parent,string label,string glyph,Action run,string hint)
        {
            var button=Ui.Button(label,_widthMode==0?"":glyph,run,hint);
            parent.Children.Add(button);_batchButtons.Add(button);
            return button;
        }
        _runJobs=Action(Actions,"开始批量比较","\uE768",RunBatch,"依次比较所有任务 (F5)");
        _runJobs.Background=A.Accent;
        if(_runJobs.Content is StackPanel runPanel)
            foreach(var child in runPanel.Children)
            {
                if(child is TextBlock caption)caption.Foreground=A.AccentText;
                if(child is FontIcon icon)icon.Foreground=A.AccentText;
            }
        Action(Actions,"导入清单","\uE8B7",()=>ImportJobs(),"从 JSON 清单追加任务");
        _saveJobs=Action(Actions,"保存清单","\uE74E",()=>SaveBatch(false),"另存为新的 JSON 清单 (Ctrl+S)");
        _saveResults=Action(Nav,"导出汇总","\uE898",()=>SaveBatch(true),"导出 HTML、CSV 或 JSON 汇总报告 (Ctrl+E)");
        _removeJob=Action(BatchExtras,"移除任务","\uE711",RemoveJob,"仅从清单移除，不删除文件");
        _openJob=Action(BatchExtras,"查看比较","\uE8A7",OpenJob,"在新标签中查看这一对文件或目录");
        _openJob.Background=A.Selection;
        BatchHeader.Children.Clear();
        BatchHeader.Children.Add(BatchLine(-1));
        ShowBatchRows(current);
    }
    void ShowBatchRows(int index)
    {
        BatchWelcome.Visibility=Visible(_jobs.Count==0);
        BatchRows.ItemsSource=Enumerable.Range(0,_jobs.Count).ToArray();
        if(index>=0&&index<_jobs.Count)
        {
            BatchRows.SelectedIndex=index;
            BatchRows.ScrollIntoView(index);
        }
        BatchMetrics.Children.Clear();
        int same=0,changed=0,errors=0;
        foreach(var result in _results.Take(_finished))
            if(result.Outcome==BatchOutcome.Equal)same++;
            else if(result.Outcome==BatchOutcome.Different)changed++;
            else errors++;
        void Card(int col,string title,string value,string glyph,SolidColorBrush color)
        {
            var card=BatchMetrics.At(Columns(0,-1),col);
            card.Background=A.Paper;card.BorderBrush=A.Border;card.BorderThickness=new(1);card.CornerRadius=new(7);
            card.Padding=_widthMode==0?new(10,12,10,12):new(16,14,16,14);
            var items=card.At(new StackPanel{Orientation=Orientation.Horizontal,Spacing=9,VerticalAlignment=VerticalAlignment.Center},0);
            var icon=Icon(glyph,16);icon.Foreground=color;
            items.Children.Add(icon);
            if(_widthMode!=0||value.Length<=7)items.Children.Add(Label(title,13));
            card.At(StrongLabel(value,_widthMode==0?15:19,color),1);
        }
        Card(0,"进度",$"{_finished} / {_jobs.Count}","\uE8FD",A.Accent);
        Card(1,"不同",changed.ToString(),"\uE8AB",A.Modified);
        Card(2,"相同",same.ToString(),"\uE73E",A.Added);
        Card(3,"错误",errors.ToString(),"\uE783",A.Error);
        Status.Text=_jobs.Count==0?"先添加文件或目录，也可以导入任务清单":
            _batchRunning?$"正在比较　{_finished} / {_jobs.Count}":
            _finished==_jobs.Count?$"批量完成　{_finished} 个任务　{changed} 项不同　{same} 项相同　{errors} 项错误":
            $"{_jobs.Count} 个任务　按 F5 开始比较";
        ToolTipService.SetToolTip(Status,Status.Text);
        UpdateBatchButtons();
    }
    void UpdateBatchButtons()
    {
        if(!InBatch)return;
        var enabled=!Working;
        foreach(var b in _batchButtons)b.IsEnabled=enabled;
        BatchExample.IsEnabled=BatchAdd.IsEnabled=BatchModePicker.IsEnabled=enabled;
        LeftPath.IsReadOnly=RightPath.IsReadOnly=!enabled;
        PickLeft.IsEnabled=PickRight.IsEnabled=SwapButton.IsEnabled=enabled;
        RefreshButton.IsEnabled=enabled&&_jobs.Count>0;
        if(_runJobs==null)return;
        _saveJobs!.IsEnabled=_runJobs.IsEnabled=enabled&&_jobs.Count>0;
        _saveResults!.IsEnabled=enabled&&_jobs.Count>0&&_jobs.Count==_finished;
        int i=BatchIndex;
        bool valid=i>=0&&i<_jobs.Count;
        _removeJob!.IsEnabled=_openJob!.IsEnabled=enabled&&valid;
        string text=valid?_jobs[i].Left+"   ↔   "+_jobs[i].Right:"导入清单后先核对路径，再运行任务";
        BatchDetail.Text=valid&&i<_finished?NameOf(_jobs[i].Left)+"　·　"+_results[i].Summary:text;
        ToolTipService.SetToolTip(BatchDetail,valid&&i<_finished?text+"\n"+_results[i].Summary:text);
        if(BatchRows.ItemsPanelRoot is Panel container)
            foreach(var c in container.Children.OfType<ListViewItem>())
                if(c.Content is int row&&FindChild<Grid>(c,"BatchRow") is {} grid)PaintJob(grid,row);
    }
    void PaintJob(Grid row,int i)=>row.Background=i==BatchIndex?A.Selection:i%2==0?A.Paper:A.Stripe;
    void OnBatchBind(FrameworkElement sender,DataContextChangedEventArgs args)
    {
        if(sender is not Grid host)return;
        host.Children.Clear();
        if(args.NewValue is int index&&index>=0&&index<_jobs.Count)host.Children.Add(BatchLine(index));
    }
    Grid BatchLine(int index)
    {
        bool header=index<0;
        var row=Columns(_widthMode==0?44:62,0,0,_widthMode==0?72:96,_widthMode==0?76:92,0);
        row.ColumnDefinitions[5].Width=new GridLength(_widthMode==0?.9:1.12,GridUnitType.Star);
        void Cell(int col,string value,SolidColorBrush? brush=null,string? tip=null)
        {
            var label=row.At(Label(value,13,header?A.Detail:brush??A.Text),col);
            label.Margin=new(_widthMode==0?8:14,0,6,0);
            if(tip!=null)ToolTipService.SetToolTip(label,tip);
        }
        if(header)
        {
            string[] captions=["序号","左侧","右侧","方式","结果","说明"];
            for(int i=0;i<captions.Length;i++)Cell(i,captions[i]);
            return row;
        }
        row.Name="BatchRow";row.MinHeight=48;
        var job=_jobs[index];
        var result=index<_finished?_results[index]:null;
        Cell(0,(index+1).ToString("00"),A.Detail);
        void Side(int col,string path)
        {
            string? parent=Path.GetDirectoryName(path);
            var stack=row.At(new StackPanel{Spacing=1,VerticalAlignment=VerticalAlignment.Center,Margin=new(_widthMode==0?8:14,4,8,4)},col);
            stack.Children.Add(Label(NameOf(path)));
            var other=Path.GetDirectoryName(col==1?job.Right:job.Left);
            var directory=parent==null?"":NameOf(parent);
            if(parent!=null&&other!=null&&directory==NameOf(other)&&Path.GetDirectoryName(parent) is {} previous)
                directory=Path.Join(NameOf(previous),directory);
            stack.Children.Add(Label(directory,11.5,A.Detail));
            ToolTipService.SetToolTip(stack,path);
        }
        Side(1,job.Left);Side(2,job.Right);
        Cell(3,job.ByKey?"表格 · 键":BatchRunner.ModeName(result?.Mode??job.Mode),A.Detail);
        var brush=result?.Outcome switch{BatchOutcome.Different=>A.Modified,BatchOutcome.Equal=>A.Added,BatchOutcome.Error=>A.Error,_=>A.Detail};
        string state=result==null?_batchRunning&&index==_finished?"比较中":"待比较":BatchRunner.OutcomeName(result.Outcome);
        var status=row.At(new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Spacing=7,
            Margin=new(_widthMode==0?8:14,0,0,0)},4);
        var glyph=Icon(result?.Outcome switch{BatchOutcome.Equal=>"\uE73E",BatchOutcome.Different=>"\uE8AB",BatchOutcome.Error=>"\uE783",_=>"\uE823"},13);
        glyph.Foreground=brush;status.Children.Add(glyph);status.Children.Add(Label(state,13,brush));
        Cell(5,result?.Summary??"—",A.Detail,result?.Summary);
        PaintJob(row,index);
        row.PointerEntered+=(_,_)=>row.Background=A.Hover;
        row.PointerExited+=(_,_)=>PaintJob(row,index);
        AutomationProperties.SetName(row,$"任务 {index+1}　{NameOf(job.Left)}　{state}");
        return row;
    }
}
