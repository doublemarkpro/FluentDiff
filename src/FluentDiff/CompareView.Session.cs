using FluentDiff.Engineering;

namespace FluentDiff;

public sealed partial class CompareView
{
    internal bool EmptyStart=>_page==Page.Home&&!Working&&LeftPath.Text.Length==0&&RightPath.Text.Length==0;
    internal CompareTab? SnapshotTab()
    {
        if(_paste||IsSaving||_window.MergeTool||_staged||_page is Page.Home or Page.Input or Page.Batch)return null;
        if(InThree)
        {
            if(_three==null)return null;
            if(_gitFile!=null)return new("Git",_gitFile.Root,_gitFile.RelativePath,_rules);
            if(!_threeNames.All(Path.IsPathFullyQualified))return null;
            return new("Three",_threeNames[0],_threeNames[2],_rules,Basis:_threeNames[1]);
        }
        if(IsFolder||InSync)
        {
            if(_folders==null||_rootL==_syncSampleLeft)return null;
            return new("Folders",_rootL,_rootR,_rules,HideBuild:HideBuild.IsChecked==true,Categories:_folderFilter,
                Search:IsFolder?Search.Text:_filterText,Sort:_sortColumn,Descending:_descending,
                Selected:(Entries.SelectedItem as FolderRow)?.RelativePath);
        }
        if(_left==null||_right==null||_sampleCopies==Path.GetDirectoryName(_left))return null;
        if(_mode==FileModeChoice.Large)return new("Large",_left,_right,_rules,
            OnlyChanges:_only,Offset:Math.Max(0,_largeCursor),Excerpt:_largeText);
        if(DocumentMode)return new(_mode.ToString(),_left,_right,_rules,OnlyChanges:_only,
            Search:Search.Text,ByKey:_byKey,Sheet:_sheet,Difference:Math.Max(_resultIndex,0));
        return new(_mode.ToString(),_left,_right,_rules,OnlyChanges:_only,
            LeftEncoding:_textOptions.LeftEncoding,RightEncoding:_textOptions.RightEncoding,
            LeftAddress:_leftBase,RightAddress:_rightBase,Group:_group.ToString(),Image:_imageMode.ToString(),
            Blend:_blend,Tolerance:_tolerance,Difference:Math.Max(0,_hunk));
    }
    internal void RestoreTab(CompareTab state)
    {
        SetRules(state.Rules);
        if(state.Kind=="Three"){OpenThree(state.Basis!,state.Left,state.Right);return;}
        if(state.Kind=="Git"){OpenGit(state.Left,state.Right);return;}
        LeftPath.Text=state.Left;RightPath.Text=state.Right;
        RunPaths(state);
    }
    void RestoreSettings(CompareTab state)
    {
        if(state.Kind=="Folders")
        {
            _folderFilter=state.Categories;_filterText=state.Search;_sortColumn=state.Sort;_descending=state.Descending;
            return;
        }
        _mode=Enum.Parse<FileModeChoice>(state.Kind);_autoMode=false;_only=state.OnlyChanges;
        if(_mode==FileModeChoice.Large){_largeCursor=state.Offset;_largeText=state.Excerpt;}
        if(DocumentMode){_byKey=state.ByKey;_sheet=state.Sheet;_documentQuery=state.Search;}
        _textOptions=_rules.Apply(new(LeftEncoding:state.LeftEncoding,RightEncoding:state.RightEncoding));
        _leftBase=state.LeftAddress;_rightBase=state.RightAddress;
        _group=Enum.Parse<MapGroup>(state.Group);
        _imageMode=Enum.Parse<ImageMode>(state.Image);_blend=state.Blend;_tolerance=state.Tolerance;
    }
    void RestorePosition(CompareTab state)
    {
        if(_document!=null&&state.Difference<_documentRows.Length)
        {
            _resultIndex=state.Difference;UpdateDocumentDetail();MarkEngineering(_resultIndex,true);return;
        }
        if(_comparison is { Hunks.Count:>0 } diff&&state.Difference>0)
            Jump(Math.Min(state.Difference,diff.Hunks.Count-1));
    }
}
