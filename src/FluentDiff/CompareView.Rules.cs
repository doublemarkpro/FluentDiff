using Microsoft.UI.Xaml.Automation;
using static FluentDiff.Ui;
namespace FluentDiff;

public sealed partial class CompareView
{
    CompareRules _rules=CompareRules.Presets[0];
    PathFilter? _pathFilter;
    bool CanEditRules=>!_window.MergeTool&&(_page is Page.Home or Page.Input or Page.Folders ||
        _page==Page.File&&(!InEngineering||_mode==FileModeChoice.Archive)&&!InImages&&_binary==null)&&!EditingText&&!IsSaving&&!Working;

    internal void SetRules(CompareRules rules)
    {
        var filter=rules.CompileFilter();
        _pathFilter=filter.IsActive?filter:null;
        _rules=rules;
        _textOptions=rules.Apply(_textOptions);
        RefreshRulesButton();
    }
    void SyncRuleToggles()
    {
        var value=_rules with{IgnoreTrailingWhitespace=_textOptions.IgnoreTrailingWhitespace,IgnoreLineEndings=_textOptions.IgnoreLineEndings};
        if(value!=_rules)SetRules(CompareRules.Presets.FirstOrDefault(x=>x with{Name=value.Name}==value)??value with{Name="自定义"});
    }
    void RefreshRulesButton()
    {
        bool active=_rules!=CompareRules.Presets[0];
        RuleButton.Visibility=Visible(_page is Page.Home or Page.Folders||_page==Page.File&&!InImages&&(!InEngineering||_mode==FileModeChoice.Archive)&&_binary==null&&!EditingText);
        RuleButton.IsEnabled=CanEditRules;
        RuleButton.Background=active?A.Selection:A.Input;
        RuleButton.Foreground=active?A.Accent:A.Text;
        RuleCaption.Text=active?_rules.Name:"比较规则";
        RuleCaption.Visibility=Visible(_widthMode==2||_page==Page.Home);
        ToolTipService.SetToolTip(RuleButton,$"比较规则与过滤器 (Ctrl+R)\n当前规则  {_rules.Name}");
    }
    internal async Task EditRulesAsync()
    {
        if(!CanEditRules)return;
        try
        {
            var next=await _window.PickRulesAsync(_rules);
            if(next==null||_closed||!CanEditRules)return;
            if(_merge!=null)
            {
                Recompare(_=>{},next.Apply(_textOptions),profile:next);
                return;
            }
            SetRules(next);
            if(IsFolder){_debounce.Stop();_filterText=Search.Text;RenderFolder();}
            else if(_document is {Kind:DocumentKind.Archive})FilterDocument();
            else if(_page==Page.File)ShowComparison();
        }
        catch(Exception ex){AlertUser(ex.Message);}
    }
}

public sealed partial class MainWindow
{
    static TextBox Field(string caption,string hint,int max)
    {
        var input=new TextBox{PlaceholderText=hint,MaxLength=max,IsSpellCheckEnabled=false,IsTextPredictionEnabled=false,
            HorizontalAlignment=HorizontalAlignment.Stretch,FontSize=13};
        AutomationProperties.SetName(input,caption);
        return input;
    }
    static TextBlock Note(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,Foreground=A.Detail,FontSize=12.5};
    static TextBlock Section(string text)=>new(){Text=text,FontSize=13,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground=A.Text,Margin=new(0,5,0,0)};
    async Task<ContentDialogResult> LibraryDialog(ContentDialog dialog)
    {
        if(_dialog||MergeTool||_current?._toolsDialog==true)return ContentDialogResult.None;
        _dialog=true;
        try
        {
            dialog.XamlRoot=Root.XamlRoot;
            dialog.RequestedTheme=A.Theme;
            return await dialog.ShowAsync();
        }
        finally{_dialog=false;}
    }

    internal async Task<CompareRules?> PickRulesAsync(CompareRules current)
    {
        while(true)
        {
            var saved=_store.Load().Rules;
            var presets=CompareRules.Presets;
            var list=presets.Concat(saved).ToList();
            if(!list.Contains(current))list.Add(current);
            var panel=new StackPanel{Spacing=8,Width=435,MaxWidth=435};
            var top=Columns(0,0,-1);top.ColumnSpacing=8;
            var picker=top.At(new ComboBox{HorizontalAlignment=HorizontalAlignment.Stretch,FontSize=13},0);
            AutomationProperties.SetName(picker,"规则组");
            foreach(var entry in list)picker.Items.Add(entry.Name);
            var name=top.At(Field("规则名称","自定义规则名称",64),1);
            bool deleting=false;
            var dialog=new ContentDialog{Title="比较规则与过滤器",Content=panel,PrimaryButtonText="应用规则",
                SecondaryButtonText="保存并应用",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary};
            var remove=top.At(Ui.Button("","\uE74D",()=>{deleting=true;dialog.Hide();},"删除规则组"),2);
            panel.Children.Add(top);

            panel.Children.Add(Section("文本比较"));
            var checks=Columns(0,0);
            checks.RowDefinitions.Add(new(){Height=GridLength.Auto});checks.RowDefinitions.Add(new(){Height=GridLength.Auto});
            CheckBox Box(string label,int x,int y)
            {
                var box=checks.At(new CheckBox{Content=label,MinWidth=0,FontSize=13},x);
                AutomationProperties.SetName(box,label);
                Grid.SetRow(box,y);return box;
            }
            var casing=Box("忽略大小写",0,0);var whitespace=Box("忽略全部空白",1,0);
            var ending=Box("忽略换行符",0,1);var trailing=Box("忽略行尾空白",1,1);
            whitespace.Click+=(_,_)=>trailing.IsEnabled=whitespace.IsChecked!=true;
            panel.Children.Add(checks);
            var regex=Field("忽略正则","忽略正则  ·  每行忽略匹配的片段，如  build=\\d+",512);
            panel.Children.Add(regex);
            panel.Children.Add(Section("目录过滤"));
            var include=Field("包含路径","*.c;*.h;src/**/*.cpp",4096);
            var exclude=Field("排除路径",".git/;obj/;*.bak",4096);
            foreach(var (label,input) in new[]{("包含",include),("排除",exclude)})
            {
                var row=Columns(48,0);row.At(Label(label,13,A.Detail),0);row.At(input,1);panel.Children.Add(row);
            }
            panel.Children.Add(Note("用分号分隔，* 匹配文件名，** 跨目录，排除优先。同步预览只包含可见项。目录按字节核验，文本规则在打开文件后生效。"));
            var warning=Note("");warning.Foreground=A.Error;warning.Visibility=Visibility.Collapsed;panel.Children.Add(warning);
            void Fill()
            {
                int i=picker.SelectedIndex;
                if(i<0)return;
                var v=list[i];
                remove.IsEnabled=i>=presets.Count&&i<presets.Count+saved.Length;
                name.Text=remove.IsEnabled?v.Name:"";
                casing.IsChecked=v.IgnoreCase;whitespace.IsChecked=v.IgnoreWhitespace;
                trailing.IsChecked=v.IgnoreTrailingWhitespace;trailing.IsEnabled=!v.IgnoreWhitespace;
                ending.IsChecked=v.IgnoreLineEndings;
                regex.Text=v.IgnorePattern;
                include.Text=v.Include.ReplaceLineEndings(";");exclude.Text=v.Exclude.ReplaceLineEndings(";");
                warning.Visibility=Visibility.Collapsed;
            }
            picker.SelectionChanged+=(_,_)=>Fill();
            picker.SelectedIndex=list.IndexOf(current);Fill();
            CompareRules? picked=null;
            bool Accept(bool save)
            {
                try
                {
                    var n=name.Text.Trim();
                    if(save&&n.Length==0)throw new ArgumentException("请输入一个名称，用于保存自定义规则。");
                    var rule=new CompareRules(n.Length==0?"自定义":n,trailing.IsChecked==true,ending.IsChecked==true,
                        casing.IsChecked==true,whitespace.IsChecked==true,regex.Text,include.Text.Trim(),exclude.Text.Trim());
                    rule.CompileFilter();
                    var chosen=list[picker.SelectedIndex];
                    if(!save)
                    {
                        var equivalent=list.FirstOrDefault(x=>x with{Name=rule.Name}==rule);
                        if(equivalent!=null)rule=equivalent;
                        else if(chosen.Name==rule.Name)rule=rule with{Name="自定义"};
                    }
                    picked=rule;
                    return true;
                }
                catch(Exception ex){warning.Text=ex.Message;warning.Visibility=Visibility.Visible;return false;}
            }
            dialog.PrimaryButtonClick+=(_,e)=>e.Cancel=!Accept(false);
            dialog.SecondaryButtonClick+=(_,e)=>e.Cancel=!Accept(true);
            var result=await LibraryDialog(dialog);
            if(deleting)
            {
                var original=list[picker.SelectedIndex];
                if(await AskAsync("删除规则组？",$"从本机删除「{original.Name}」。已保存的会话仍保留各自的规则。","删除规则组")==ContentDialogResult.Primary)
                {
                    _store.DeleteRule(original.Name);
                    if(current==original)current=original with{Name="自定义"};
                }
                continue;
            }
            if(result==ContentDialogResult.None||picked==null)return null;
            if(result==ContentDialogResult.Secondary)
            {
                bool replace=saved.Any(x=>string.Equals(x.Name,picked.Name,StringComparison.OrdinalIgnoreCase));
                if(replace&&await AskAsync("替换已有规则？",$"仅更新本机规则组「{picked.Name}」，已保存会话保持不变。","替换规则")!=ContentDialogResult.Primary)continue;
                _store.SaveRule(picked,replace);
            }
            return picked;
        }
    }
}
