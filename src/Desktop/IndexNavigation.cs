using System.Windows;
using System.Windows.Input;
using Apfs.Export;

namespace Apfs.Desktop;

public partial class IndexPanel
{
    // Row numbers identify paths (even for hard links) within this binding.
    // Keep neither line collections nor rows from a previous directory index.
    sealed record SearchReturn(int Hit,string Text,int Filter,Order Sort,bool Descending);
    readonly Stack<(int Folder,SearchReturn? Query)> history=new();
    readonly Stack<int> ahead=new();
    bool Filtering=>Filter.SelectedIndex>0 || Query.Text.Length!=0;

    void ForgetView()
    {
        addressQuery.Cancel();
        search?.Cancel();search=null;
        Pending=Task.CompletedTask;
        history.Clear();ahead.Clear();
        PrevButton.IsEnabled=NextButton.IsEnabled=false;
        Items.ItemsSource=null;
    }
    void PageVisibilityChanged(object sender,DependencyPropertyChangedEventArgs e)
    {
        if(Current==null)return;
        if(!IsVisible)ForgetView();
        else if(Folder!=null){SetAddress();Refresh();}
    }
    void UpdateHistoryButtons()
    {
        PrevButton.IsEnabled=Filtering || history.Count!=0;
        PrevButton.ToolTip=Filtering?"清除筛选  Alt+←":history.TryPeek(out var last) && last.Query!=null?
            "返回搜索结果  Alt+←":"后退  Alt+←";
        NextButton.IsEnabled=!Filtering && ahead.Count!=0;
    }
    void ShowFolder(IndexRow target,IndexRow? keep=null,SearchReturn? query=null)
    {
        changing=true;
        try
        {
            Folder=target;
            Filter.SelectedIndex=query?.Filter??0;
            Query.Text=query?.Text??"";
            if(query!=null)
            {
                order=query.Sort;
                descending=query.Descending;
                SetSortHeader();
            }
            SetAddress();
            RootButton.IsEnabled=UpButton.IsEnabled=target.Parent!=null;
        }
        finally{changing=false;}
        Refresh(keep:keep);
    }
    bool BelongsHere(IndexRow item)=>Current is {} index && item.Number>=0 &&
        item.Number<=index.Totals.Entries && index[item.Number]==item;
    internal void Navigate(IndexRow item,IndexRow? highlight=null,bool fromAddress=false)
    {
        if(!IsVisible || !IsEnabled || Folder==null || !BelongsHere(item))return;
        var target=item.Folder?item:item.Parent!;
        // Details and Enter act on the selected row. A typed address has
        // independent semantics, even when it names the selected record.
        var hit=!fromAddress && Filtering && Selected==item?item:null;
        MoveTo(target,item.Folder?highlight:item,hit);
    }
    void LocateResult(object sender,RoutedEventArgs e)
    {
        if(!IsVisible || !IsEnabled || !Filtering || search!=null ||
            Selected is not {Parent:{} parent} row || !BelongsHere(row))return;
        MoveTo(parent,row,row);
    }
    void MoveTo(IndexRow target,IndexRow? keep,IndexRow? hit)
    {
        if(Folder!=null && (target!=Folder || hit!=null))
        {
            SearchReturn? query=hit==null?null:new(hit.Number,Query.Text,Filter.SelectedIndex,order,descending);
            history.Push((Folder.Number,query));
            ahead.Clear();
        }
        ShowFolder(target,keep);
    }
    void PreviousClick(object sender,RoutedEventArgs e)=>Previous();
    void NextClick(object sender,RoutedEventArgs e)=>Next();
    void Previous()
    {
        if(!IsVisible || !IsEnabled || Current is not {} index || Folder==null || ResetFilter() ||
            !history.TryPop(out var previous))return;
        if(Folder.Number!=previous.Folder)ahead.Push(Folder.Number);
        var hit=previous.Query is {} query?index[query.Hit]:null;
        ShowFolder(index[previous.Folder],hit,previous.Query);
    }
    void Next()
    {
        if(!IsVisible || !IsEnabled || Current is not {} index || Folder==null || Filtering ||
            !ahead.TryPop(out int next))return;
        history.Push((Folder.Number,null));
        ShowFolder(index[next]);
    }
    internal bool TryHistoryKey(Key key,ModifierKeys modifiers)
    {
        if(!IsVisible || !IsEnabled || Current==null || Filter.IsDropDownOpen ||
            modifiers!=ModifierKeys.Alt || key is not (Key.Left or Key.Right))return false;
        if(key==Key.Left)Previous();
        else Next();
        return true;
    }
    void NavigationKey(object sender,KeyEventArgs e)
    {
        if(TryHistoryKey(e.Key==Key.System?e.SystemKey:e.Key,Keyboard.Modifiers))e.Handled=true;
    }
}
