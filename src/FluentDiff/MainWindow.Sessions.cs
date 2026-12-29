using Microsoft.UI.Xaml.Automation;
using Microsoft.Windows.Storage.Pickers;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class MainWindow
{
    readonly WorkspaceStore _store=new(Environment.GetEnvironmentVariable("FLUENTDIFF_WORKSPACE_HOME") is {Length:>0} home
        ?home:Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"FluentDiff"));
    bool _skipCheckpoint;
    // Following FluentGit's TabSession, keep order and the active tab. Only
    // persist references that can be reopened without replaying any action.
    CompareSession? Capture(string name)
    {
        int active=0;
        var saved=new List<CompareTab>();
        foreach(var tab in _tabs)
        {
            if(tab.SnapshotTab() is not {} state)continue;
            if(tab==_current)active=saved.Count;
            saved.Add(state);
        }
        return saved.Count==0?null:new(name,active,[..saved],DateTimeOffset.Now);
    }
    void Checkpoint()
    {
        if(MergeTool||_skipCheckpoint||Environment.GetEnvironmentVariable("FLUENTDIFF_DISABLE_RECENT")=="1")return;
        try
        {
            if(_store.Load().Remember&&Capture("上次退出") is {} snapshot)
                _store.Checkpoint(snapshot);
        }
        catch(Exception ex){App.Log(ex);}
    }

    static string TabDescription(CompareTab t)
    {
        string kind=t.Kind switch{"Text"=>"文本","Folders"=>"目录","Three"=>"三方","Image"=>"图片","Binary"=>"二进制","Firmware"=>"地址","Map"=>"MAP",
            "Table"=>"表格","Archive"=>"压缩包","Json"=>"JSON","Xml"=>"XML","Large"=>"大文件",_=>t.Kind};
        return $"{kind}　{Path.GetFileName(Path.TrimEndingDirectorySeparator(t.Left))}   ↔   {Path.GetFileName(Path.TrimEndingDirectorySeparator(t.Right))}";
    }
    static string Locations(CompareTab t)=>t.Kind=="Git"?t.Left+"\n"+t.Right
        :t.Basis==null?t.Left+"\n"+t.Right:t.Left+"\n"+t.Basis+"\n"+t.Right;

    static FrameworkElement SessionOverview(CompareSession item)
    {
        var panel=new StackPanel{Spacing=5};
        int i=0;
        foreach(var tab in item.Tabs)
        {
            var row=Columns(22,0,-1);
            row.ColumnSpacing=5;row.Padding=new(9,7,10,7);row.Background=A.Header;row.CornerRadius=new(5);
            var icon=Icon(tab.Kind switch{"Folders"=>"\uE8B7","Git" or "Three"=>"\uE8AB","Image"=>"\uEB9F","Map"=>"\uE9D9",_=>"\uE8A5"},14);
            icon.Foreground=i++==item.Active?A.Accent:A.Detail;
            row.At(icon,0);
            row.At(Label(TabDescription(tab),13),1);
            var badge=row.At(Label(tab.Rules.Name,12,A.Detail),2);
            badge.MaxWidth=96;
            ToolTipService.SetToolTip(row,Locations(tab));
            panel.Children.Add(row);
        }
        return new ScrollViewer{Content=panel,MaxHeight=168,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }

    async Task SaveSessionAsync()
    {
        var snapshot=Capture("新会话");
        if(snapshot==null)
        {
            await AskAsync("暂无可保存的比较","打开两个实际文件、两个目录、三份文件或未解决的 Git 冲突后再试。粘贴文本和临时示例不会保存。","知道了");
            return;
        }
        var panel=new StackPanel{Width=435,Spacing=10};
        var field=Field("会话名称","例如  ·  固件版本核对",64);
        var chosen=snapshot.Tabs[snapshot.Active];
        var suggestion=Path.GetFileName(Path.TrimEndingDirectorySeparator(chosen.Left));
        field.Text=suggestion.Length is >0 and <=56?suggestion+" 比较":"新会话";
        panel.Children.Add(field);
        panel.Children.Add(Section($"将保存 {snapshot.Tabs.Length} 个比较"));
        panel.Children.Add(SessionOverview(snapshot));
        panel.Children.Add(Note("会话仅保存路径、标签和比较设置。恢复时重新读取磁盘。粘贴内容、临时示例、未保存编辑、合并选择和同步计划不会保存。"));
        var alert=Note("");alert.Foreground=A.Error;alert.Visibility=Visibility.Collapsed;panel.Children.Add(alert);
        var dialog=new ContentDialog{Title="保存比较会话",Content=panel,PrimaryButtonText="确认保存",SecondaryButtonText="另存为文件",
            CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
        dialog.Opened+=(_,_)=>{field.Focus(FocusState.Programmatic);field.SelectAll();};
        bool Valid()
        {
            try{WorkspaceStore.ValidateName(field.Text.Trim());return true;}
            catch(ArgumentException e){alert.Text=e.Message;alert.Visibility=Visibility.Visible;return false;}
        }
        dialog.PrimaryButtonClick+=(_,e)=>e.Cancel=!Valid();
        dialog.SecondaryButtonClick+=(_,e)=>e.Cancel=!Valid();
        var result=await LibraryDialog(dialog);
        if(result==ContentDialogResult.None)return;
        snapshot=snapshot with {Name=field.Text.Trim()};
        if(result==ContentDialogResult.Secondary)
        {
            await ExportSessionAsync(snapshot);
            return;
        }
        bool replace=_store.Load().Sessions.Any(s=>s.Name.Equals(snapshot.Name,StringComparison.OrdinalIgnoreCase));
        if(replace&&await AskAsync("替换已有会话？",$"用当前比较替换「{snapshot.Name}」的路径和设置。","替换会话")!=ContentDialogResult.Primary)return;
        _store.Save(snapshot,replace);
        SessionNotice($"已保存「{snapshot.Name}」 · {snapshot.Tabs.Length} 个比较");
    }

    readonly DispatcherTimer _noticeTimer=new(){Interval=TimeSpan.FromSeconds(3)};
    void SessionNotice(string message)
    {
        _noticeTimer.Stop();NoticeLabel.Text=message;Notice.Visibility=Visibility.Visible;
        _noticeTimer.Tick-=ClearNotice;_noticeTimer.Tick+=ClearNotice;_noticeTimer.Start();
    }
    void ClearNotice(object? sender,object args){_noticeTimer.Stop();Notice.Visibility=Visibility.Collapsed;}

    async Task ManageSessionsAsync(bool save=false)
    {
        if(MergeTool||_dialog||_current?._toolsDialog==true)return;
        try
        {
            if(save){await SaveSessionAsync();return;}
            while(true)
            {
                var state=_store.Load();
                var items=state.Sessions.ToList();
                if(state.Last!=null)items.Add(state.Last);
                var content=new StackPanel{Spacing=10,Width=435};
                var list=new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch,PlaceholderText="还没有保存的会话"};
                AutomationProperties.SetName(list,"已保存的会话");
                foreach(var item in items)list.Items.Add($"{item.Name}　·　{item.Tabs.Length} 个比较");
                var overview=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch};
                var meta=Note("");
                content.Children.Add(list);content.Children.Add(meta);content.Children.Add(overview);
                var bar=new StackPanel{Spacing=6,Orientation=Orientation.Horizontal};
                content.Children.Add(bar);
                string? command=null;
                var dialog=new ContentDialog{Title="比较会话",Content=content,PrimaryButtonText="恢复会话",
                    SecondaryButtonText="保存会话",CloseButtonText="关闭",DefaultButton=ContentDialogButton.None};
                Button Operation(string name,string glyph)
                {
                    var b=Ui.Button(name,glyph,()=>{command=name;dialog.Hide();});
                    bar.Children.Add(b);return b;
                }
                Operation("打开文件","\uE8E5");
                var export=Operation("导出会话","\uE74E");
                var delete=Operation("删除会话","\uE74D");
                var remember=new CheckBox{Content="退出时记住可恢复的比较",IsChecked=state.Remember,FontSize=13};
                content.Children.Add(remember);
                content.Children.Add(Note("启用后会在本机保留上次退出时的路径和规则，关闭此选项会清除该记录。恢复会话会在新标签打开，不会执行同步或覆盖文件。"));
                list.SelectionChanged+=(_,_)=>{
                    int i=list.SelectedIndex;
                    if(i<0)return;
                    var selected=items[i];
                    meta.Text=$"{selected.Saved.ToLocalTime():yyyy-MM-dd  HH:mm} 保存　·　恢复后定位到第 {selected.Active+1} 个标签";
                    overview.Content=SessionOverview(selected);
                    delete.IsEnabled=selected!=state.Last;
                };
                if(items.Count>0)list.SelectedIndex=0;
                else
                {
                    list.IsEnabled=export.IsEnabled=delete.IsEnabled=dialog.IsPrimaryButtonEnabled=false;
                    meta.Text="可保存当前窗口中的多组文件、目录和比较设置。";
                    if(Capture("预览") is {} preview)overview.Content=SessionOverview(preview);
                }
                var answer=await LibraryDialog(dialog);
                if((remember.IsChecked==true)!=state.Remember)_store.SetRemember(remember.IsChecked==true);
                if(answer==ContentDialogResult.Secondary){await SaveSessionAsync();return;}
                if(command=="打开文件"){await ImportSessionAsync(null);return;}
                if(list.SelectedIndex<0)return;
                var entry=items[list.SelectedIndex];
                if(command=="导出会话"){await ExportSessionAsync(entry);return;}
                if(command=="删除会话")
                {
                    if(await AskAsync("删除会话？",$"仅删除本机记录「{entry.Name}」。原始文件和打开的标签不受影响。","删除会话")==ContentDialogResult.Primary)
                        _store.DeleteSession(entry.Name);
                    continue;
                }
                if(answer==ContentDialogResult.Primary)RestoreSession(entry);
                return;
            }
        }
        catch(Exception e){await SessionError(e);}
    }
    async Task SessionError(Exception e)
    {
        await AskAsync("会话操作未完成",e.Message,"知道了");
    }
    async Task ExportSessionAsync(CompareSession session)
    {
        var picker=new FileSavePicker(AppWindow.Id){SuggestedFileName="FluentDiff-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".fluentdiff",
            DefaultFileExtension=".fluentdiff"};
        picker.FileTypeChoices.Add("FluentDiff 会话",[".fluentdiff"]);
        if(await picker.PickSaveFileAsync() is not {} file)return;
        await Task.Run(()=>WorkspaceStore.Export(file.Path,session));
        SessionNotice($"会话已导出至 {file.Path}");
    }
    internal async Task ImportSessionAsync(string? path)
    {
        if(MergeTool||_dialog)return;
        try
        {
            if(path==null)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".fluentdiff");
                if(await picker.PickSingleFileAsync() is not {} file)return;
                path=file.Path;
            }
            var snapshot=await Task.Run(()=>WorkspaceStore.Import(path));
            var panel=new StackPanel{Width=435,Spacing=10};
            panel.Children.Add(Section($"{snapshot.Name}　·　{snapshot.Tabs.Length} 个比较"));
            panel.Children.Add(Note("仅打开来源可信的会话。请核对以下路径，恢复时会读取文件、枚举目录或查询 Git 仓库。"));
            panel.Children.Add(new ScrollViewer{MaxHeight=230,Content=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true,
                FontSize=13,Text=string.Join("\n\n",snapshot.Tabs.Select(t=>t.Kind+"　"+t.Rules.Name+"\n"+Locations(t)))}});
            if(await AskContentAsync("打开比较会话",panel,"恢复会话")==ContentDialogResult.Primary)RestoreSession(snapshot);
        }
        catch(Exception e){await SessionError(e);}
    }

    void RestoreSession(CompareSession snapshot)
    {
        var blank=_current?.EmptyStart==true?_current:null;
        var tabs=new List<CompareView>();
        foreach(var tab in snapshot.Tabs)
        {
            var view=tabs.Count==0&&blank!=null?blank:NewTab();
            tabs.Add(view);
            view.RestoreTab(tab);
        }
        ActivateView(tabs[snapshot.Active]);
        SessionNotice($"已打开「{snapshot.Name}」 · {tabs.Count} 个比较");
    }
}
