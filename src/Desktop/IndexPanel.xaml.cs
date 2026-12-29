using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using static Apfs.Export.DirectoryIndex;

namespace Apfs.Desktop;

/// An offline page has no Session, Catalog, or file-opening callback. None of
/// its row names are ever passed to the shell, the live volume or System.IO.
public partial class IndexPanel:UserControl
{
    internal sealed class Line(IndexRow row,bool search)
    {
        public IndexRow Row=>row;
        public string Name=>IndexPathText.Display(row.Name);
        public string Path=>IndexPathText.Display(row.VirtualPath);
        public string Folder=>search?IndexPathText.Display(row.Parent!.VirtualPath):"";
        public Visibility ShowPath=>search?Visibility.Visible:Visibility.Collapsed;
        public string Size=>row.Length is {} bytes?Display.Size(bytes):row.Folder?$"{row.Children:N0} 项":"—";
        public string Date=>Display.Stamp(row.ModifiedUtc);
        public string State=>row.MissingBranches>0?"目录有缺口":row.Conflict?"区段冲突":row.Problem!=null?row.Kind switch
        {
            EntryKind.SymbolicLink=>"链接未跟随",EntryKind.Special=>"特殊文件",EntryKind.Missing=>"记录缺失",
            EntryKind.Ambiguous=>"路径冲突",_=>"布局不可用"
        }:row.IdentityNotice!=null?"名称待核对":row.UnavailableAttributes>0?"附加数据受限":row.Alias?"显示名已转换":row.Folder?"文件夹":
            row.Resource?"含资源分支":row.Compressed?"APFS 压缩":"普通文件";
        TypeFilterKind Category=>FileRow.Category(row.Folder,row.Name);
        public string Icon=>FileRow.Glyph(row.Kind,row.Problem!=null,Category);
        public string Tint=>FileRow.Tint(row.Problem!=null,Category);
        public string Tone=>row.Issue?"#A95B14":row.Alias?"#2459BA":"#586B85";
        public override string ToString()=>Name;
    }
    sealed record Choice(IndexFilter Value,string Title)
    {
        public override string ToString()=>Title;
    }
    enum Order { Name,Size,Date }
    Order order;
    bool descending,changing;
    CancellationTokenSource? search;
    readonly AddressQuery addressQuery=new();
    internal DirectoryIndex? Current {get;private set;}
    internal IndexRow? Folder {get;private set;}
    internal IndexRow? Selected=>(Items.SelectedItem as Line)?.Row;
    internal Task Pending {get;private set;}=Task.CompletedTask;
    internal event Action? Inspect,Copy;
    internal event Action<string>? Message;
    public IndexPanel()
    {
        InitializeComponent();
        IsVisibleChanged+=PageVisibilityChanged;
        ToolTipService.SetShowOnDisabled(CopyButton,true);
        Filter.SelectedIndex=-1;
    }
    internal void Clear()
    {
        Current=null;Folder=null;
        ForgetView();
        Query.Clear();Address.Clear();
        Summary.Text=Heading.Text=NoticeText.Text=Count.Text=Hint.Text="";
        Summary.ToolTip=Heading.ToolTip=Hint.ToolTip=Address.ToolTip=null;
        Filter.ItemsSource=null;
        InfoButton.ToolTip=null;
    }
    internal void Bind(DirectoryIndex index)
    {
        Clear();
        var origin=index.Origin;
        var n=index.Totals;
        Heading.Text=Label(origin.VolumeName);
        Heading.ToolTip=Heading.Text;
        Summary.Text=$"保存于 {Display.Stamp(origin.SavedUtc)}   ·   卷版本 {origin.VolumeXid}   ·   {n.Entries:N0} 项";
        Summary.ToolTip=Summary.Text;
        const string note="仅保存目录，不含文件正文。";
        bool alert=origin.Partial || origin.Historical || origin.ZeroBytes>0 || n.MissingBranches>0;
        Notice.Background=(System.Windows.Media.Brush)FindResource(alert?"IndexWarn":"IndexInfo");
        NoticeText.Foreground=NoticeGlyph.Foreground=(System.Windows.Media.Brush)FindResource(alert?"Amber":"Muted");
        NoticeGlyph.Text=alert?"\uE7BA":"\uE946";
        var flags=new List<string>();
        if(origin.Historical)flags.Add(origin.Snapshot!=null?"历史快照":"历史版本");
        if(origin.Partial)flags.Add("目录不完整");
        if(n.MissingBranches>0)flags.Add($"已定位 {n.MissingBranches:N0} 个缺失分支");
        if(origin.ZeroBytes>0)flags.Add("稀疏镜像含补零区域");
        NoticeText.Text=(flags.Count==0?"":string.Join(" · ",flags)+"。")+note+
            (index.Pinned?"已比对给定的目录摘要。":"可在「来源与摘要」核对 SHA-256。");
        InfoButton.ToolTip="查看保存时的来源、目录限制和完整 SHA-256";
        Filter.ItemsSource=new Choice[]{
            new(IndexFilter.All,"全部类型"),new(IndexFilter.Images,"图片与 RAW"),new(IndexFilter.Videos,"视频"),
            new(IndexFilter.Audio,"音频"),new(IndexFilter.Documents,"文档"),new(IndexFilter.Folders,"文件夹"),
            new(IndexFilter.Files,"普通文件"),new(IndexFilter.Issues,"受限或异常"),new(IndexFilter.Aliases,"转换名称"),
            new(IndexFilter.Gaps,"缺口目录"),new(IndexFilter.Conflicts,"区段冲突")};
        Filter.SelectedIndex=0;
        order=Order.Name;descending=false;SetSortHeader();
        Current=index;
        ShowFolder(index.Root);
    }
    internal void ParentFolder()
    {
        if(Folder is {Parent:{} parent} old)
        {
            Navigate(parent,old);
        }
    }
    internal bool ResetFilter()
    {
        if(Query.Text=="" && Filter.SelectedIndex<=0)return false;
        if(Folder!=null)ShowFolder(Folder);
        return true;
    }
    void SetAddress()
    {
        Address.Text=Folder==null?"":IndexPathText.Display(Folder.VirtualPath);
        Address.ToolTip=Address.Text;
        Address.CaretIndex=Address.Text.Length;
        Address.ScrollToEnd();
    }
    void RootClick(object sender,RoutedEventArgs e){if(Current!=null)Navigate(Current.Root);}
    void UpClick(object sender,RoutedEventArgs e)=>ParentFolder();
    void AddressSelect(object sender,KeyboardFocusChangedEventArgs e)=>Dispatcher.BeginInvoke(Address.SelectAll);
    void AddressBlur(object sender,KeyboardFocusChangedEventArgs e)
    {
        addressQuery.Cancel();SetAddress();
    }
    internal void Locate()
    {
        if(Current is not {} index)return;
        string text=Address.Text;
        var parent=Folder;
        Pending=addressQuery.Run(Address,
            ct=>AddressQuery.Resolve(text,mode=>PathLookup.For(index,mode,ct)(text),row=>row.VirtualPath,ct),
            ()=>Current==index && parent==Folder,async hit=>
        {
            if(hit.Item is not {} found)
            {
                Address.SelectAll();
                Message?.Invoke(hit.Problem??"在这份目录中未找到该路径。请使用保存的卷内显示名。");
                return;
            }
            if(found!=Folder || text!=found.VirtualPath)
            {
                Navigate(found,fromAddress:true);
                var listing=Pending;
                await listing;
                if(Pending!=listing || !IsEnabled || !IsVisible || Current!=index)return;
            }
            if(hit.Ambiguous)Message?.Invoke(AddressQuery.Notice);
            Items.Focus();
        },message=>Message?.Invoke(message));
    }
    void AddressKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape){addressQuery.Cancel();SetAddress();Items.Focus();e.Handled=true;}
        if(e.Key==Key.Enter){if(!e.IsRepeat)Locate();e.Handled=true;}
    }
    void FilterChanged(object sender,SelectionChangedEventArgs e)=>Refresh();
    void QueryChanged(object sender,TextChangedEventArgs e)
    {
        SearchHint.Visibility=Query.Text==""?Visibility.Visible:Visibility.Collapsed;
        ResetQuery.Visibility=Query.Text==""?Visibility.Collapsed:Visibility.Visible;
        Refresh(true);
    }
    void ClearQuery(object sender,RoutedEventArgs e){Query.Clear();Query.Focus();}
    async void QueryKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter)return;
        e.Handled=true;
        Refresh();
        var pending=Pending;
        await pending;
        if(Pending==pending && Items.Items.Count>0 && IsVisible && IsEnabled){Items.SelectedIndex=0;Items.Focus();}
    }
    void SetSortHeader()
    {
        void Set(Button button,Order key,string title)
        {
            button.Foreground=(System.Windows.Media.Brush)FindResource(order==key?"Accent":"Muted");
            button.Content=title+(order==key?descending?"  ↓":"  ↑":"");
        }
        Set(NameSort,Order.Name,"名称");
        Set(SizeSort,Order.Size,"大小");
        Set(DateSort,Order.Date,"修改时间");
    }
    void Sort(object sender,RoutedEventArgs e)
    {
        var next=sender==NameSort?Order.Name:sender==SizeSort?Order.Size:Order.Date;
        descending=order==next?!descending:next!=Order.Name;
        order=next;SetSortHeader();Refresh(keep:Selected);
    }
    void Refresh(bool debounce=false,IndexRow? keep=null)
    {
        if(changing || !IsVisible || Current==null || Folder==null || Filter.SelectedItem is not Choice choice)return;
        UpdateHistoryButtons();
        addressQuery.Cancel();
        search?.Cancel();search=new();
        Items.ItemsSource=null;
        Empty.Visibility=Visibility.Collapsed;
        Count.Text="正在查找…";Hint.Text="";
        Pending=SearchAsync(Current,Folder,Query.Text,choice.Value,order,descending,keep,debounce,search);
    }
    static List<Line> Results(DirectoryIndex index,IndexRow parent,string keyword,IndexFilter filter,bool deep,
        Order sort,bool reverse,CancellationToken cancel)
    {
        var result=new List<Line>();
        foreach(var row in index.Browse(parent,deep,filter,keyword,cancel))result.Add(new(row,deep));
        if(result.Count<2)return result;
        // The underlying listing already sorts each sibling set. Keep that
        // order and use two passes to put folders first for a large directory.
        if(!deep && sort==Order.Name)
        {
            if(reverse)result.Reverse();
            if(result.All(x=>x.Row.Folder) || result.All(x=>!x.Row.Folder))return result;
            var grouped=new List<Line>(result.Count);
            foreach(bool folder in new[]{true,false})
            {
                cancel.ThrowIfCancellationRequested();
                foreach(var item in result)if(item.Row.Folder==folder)grouped.Add(item);
            }
            return grouped;
        }
        int calls=0;
        try
        {
            result.Sort((a,b)=>
            {
                if((++calls&8191)==0)cancel.ThrowIfCancellationRequested();
                var x=a.Row;var y=b.Row;
                if(x.Folder!=y.Folder)return x.Folder?-1:1;
                int difference=sort switch
                {
                    Order.Size=>Nullable.Compare(x.Length,y.Length),
                    Order.Date=>Nullable.Compare(x.ModifiedUtc,y.ModifiedUtc),
                    _=>StringComparer.OrdinalIgnoreCase.Compare(x.Name,y.Name)
                };
                if(difference!=0)return Math.Sign(difference)*(reverse?-1:1);
                int name=StringComparer.OrdinalIgnoreCase.Compare(x.Name,y.Name);
                return name!=0?name:x.Number.CompareTo(y.Number);
            });
        }
        catch(InvalidOperationException)when(cancel.IsCancellationRequested){throw new OperationCanceledException(cancel);}
        return result;
    }
    async Task SearchAsync(DirectoryIndex index,IndexRow parent,string keyword,IndexFilter filter,
        Order sort,bool reverse,IndexRow? keep,bool debounce,CancellationTokenSource token)
    {
        var cancel=token.Token;
        try
        {
            bool deep=filter!=IndexFilter.All || !string.IsNullOrWhiteSpace(keyword);
            if(debounce)await Task.Delay(125,cancel);
            var (found,selection)=await Task.Run(()=>
            {
                var rows=Results(index,parent,keyword,filter,deep,sort,reverse,cancel);
                return (rows,keep==null?null:rows.Find(x=>x.Row==keep));
            },cancel);
            if(cancel.IsCancellationRequested || search!=token || Current!=index || Folder!=parent)return;
            Count.Text=$"{found.Count:N0} 项   ·   "+(deep?"包含子目录":"当前目录")+
                (parent.MissingBranches>0?$"   ·   本层缺失 {parent.MissingBranches:N0} 个分支":"");
            Empty.Text=deep?"未找到匹配记录。":parent.MissingBranches>0?"本层有缺口，未保存可见子项。":"目录中没有可见项目。";
            Empty.Visibility=found.Count==0?Visibility.Visible:Visibility.Collapsed;
            Items.ItemsSource=found;
            if(selection!=null && IsVisible && IsEnabled)Items.SelectedItem=selection;
            if(found.Count>0 && IsVisible)Items.ScrollIntoView(selection??found[0]);
            Selection();
        }
        catch(OperationCanceledException)when(cancel.IsCancellationRequested){}
        catch(Exception)
        {
            if(search==token)
            {
                Count.Text="未能完成查找";Hint.Text="请调整筛选范围或搜索文字。";
                Empty.Visibility=Visibility.Visible;Empty.Text="搜索未完成。";
            }
        }
        finally{if(search==token)search=null;token.Dispose();}
    }
    void Selection(object sender,SelectionChangedEventArgs e)=>Selection();
    void Selection()
    {
        var selected=Selected;
        LocateButton.Visibility=selected?.Parent!=null && Filtering?Visibility.Visible:Visibility.Collapsed;
        DetailsButton.IsEnabled=selected!=null;
        bool blocked=selected!=null && (Current==null || IndexPathText.ForCopy(Current,selected)==null);
        CopyButton.IsEnabled=selected!=null && !blocked;
        string help=blocked?IndexPathText.Blocked:"复制目录内的显示路径  Ctrl+C";
        CopyButton.ToolTip=help;
        System.Windows.Automation.AutomationProperties.SetHelpText(CopyButton,help);
        Hint.Text=selected==null?"双击文件夹进入。双击文件查看记录。":
            blocked?IndexPathText.Blocked:IndexPathText.Original(selected.OriginalPath);
        Hint.ToolTip=Hint.Text;
    }
    void OpenSelected(bool details=false)
    {
        if(Selected==null)return;
        if(Selected.Folder && !details)Navigate(Selected);
        else Inspect?.Invoke();
    }
    void ListKey(object sender,KeyEventArgs e)
    {
        var key=e.Key==Key.System?e.SystemKey:e.Key;
        if(key==Key.Enter){e.Handled=true;OpenSelected(Keyboard.Modifiers==ModifierKeys.Alt);}
        if(key==Key.Back){e.Handled=true;ParentFolder();}
        if(TryCopyKey(key,Keyboard.Modifiers))e.Handled=true;
    }
    internal bool TryCopyKey(Key key,ModifierKeys modifiers)
    {
        if(key!=Key.C || modifiers!=ModifierKeys.Control)return false;
        Copy?.Invoke();
        return true;
    }
    void DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject child ||
            ItemsControl.ContainerFromElement(Items,child) is not ListBoxItem {Content:Line line})return;
        Items.SelectedItem=line;e.Handled=true;OpenSelected();
    }
    void Resize(object sender,SizeChangedEventArgs e)
    {
        bool slim=e.NewSize.Width<900,low=e.NewSize.Height<550;
        Page.Margin=low?new(18,13,18,11):slim?new(21,20,21,16):new(32,26,32,20);
        Notice.Margin=low?new(0,9,0,9):new(0,18,0,15);
        Notice.Padding=low?new(10,6,10,6):new(13,9,13,9);
        Columns.Height=low?30:36;
        NavBar.Margin=new(0,0,0,low?8:12);
        SearchBox.Width=slim?202:276;
        Filter.Width=slim?124:153;
        Footer.Margin=new(0,low?9:16,0,0);
    }
}
