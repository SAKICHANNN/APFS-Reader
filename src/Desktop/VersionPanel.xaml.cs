using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class VersionPanel:UserControl
{
    internal sealed record Line(VersionRow Item,VersionHashes? Hashes)
    {
        public string Label=>VersionLabels.Result(Item.Result);
        public string Tone=>Item.Warnings!=0?"#A5530C":Item.Result switch
        {
            VersionResult.OnlyReference=>"#6850AB",VersionResult.OnlyCurrent=>"#1957C1",
            VersionResult.ChangedFields=>"#A5530C",_=>"#566785"
        };
        public string HashTone=>Hashes==null?"#566785":Hashes.Same?"#04755F":"#A63C20";
        public string HashLabel=>Hashes==null?Item.CanHash?"未核对":"—":Hashes.Same?"正文相同":"正文不同";
        public string Folder=>Item.DisplayEntry.Parent?.Path??@"\";
        public string Reference=>Size(Item.Reference);
        public string Current=>Size(Item.Current);
        public string Tip=>Item.DisplayEntry.Path+(Item.Fields==0?"":"\n"+VersionLabels.Fields(Item.Fields))+
            (Item.Warnings==0?"":"\n"+VersionLabels.Warnings(Item.Warnings));
        static string Size(Entry? e)=>e switch
        {
            null=>"未列出",{IsFolder:true}=>"文件夹",{Kind:EntryKind.File,Readable:true}=>Display.Size(e.Length),
            {Allocation:AllocationCheck.IndexOverlap or AllocationCheck.Conflict}=>"已拦截",_=>"受限"
        };
        public override string ToString()=>Item.DisplayEntry.Path+"  "+Label+"  "+HashLabel;
    }
    internal VersionComparison? Current {get;private set;}
    internal VersionRow? Selected=>(Entries.SelectedItem as Line)?.Item;
    internal Task PendingFilter {get;private set;}=Task.CompletedTask;
    internal event Action? Inspect;
    bool changing,stopped,attached;
    int category;
    CancellationTokenSource? search;

    public VersionPanel()
    {
        InitializeComponent();
        Filter.ItemsSource=new[]{"全部类型","需要关注","普通文件","文件夹","含风险提醒","可复核正文","待核对正文","正文相同","正文不同",
            "照片与视频","图片与 RAW","视频","含资源分支"};
        Filter.SelectedIndex=0;
    }

    internal void Clear()
    {
        search?.Cancel();search=null;
        Current=null;
        Entries.ItemsSource=null;
        Query.Clear();Count.Text="";Source.Text="";Source.ToolTip=null;
    }

    internal void Bind(VersionComparison pair)
    {
        changing=true;
        try
        {
            Current=pair;stopped=attached=false;
            Source.Text=$"对照版 {Point(pair.Reference)}    →    当前版 {Point(pair.Current)}";
            Source.ToolTip=Source.Text;
            var t=pair.Diff.Totals;
            int[] counts=[t.Count,t.OnlyReference,t.OnlyCurrent,t.ChangedFields,t.SameFields,t.Inconclusive];
            for(int i=0;i<counts.Length;i++)
            {
                var b=(RadioButton)Scopes.Children[i];
                b.Tag=counts[i].ToString("N0");
                AutomationProperties.SetName(b,b.Content+"  "+b.Tag);
            }
            ((RadioButton)Scopes.Children[0]).IsChecked=true;
            category=0;Filter.SelectedIndex=0;Query.Clear();
        }
        finally{changing=false;}
        UpdateAvailability(false,false);
        Relist();
        static string Point(VersionPoint p)=>p.Snapshot is ulong id?$"快照 {id}":$"检查点 {p.Checkpoint}";
    }

    internal void UpdateAvailability(bool failed,bool mounted)
    {
        if(Current is not {} pair)return;
        stopped=failed;attached=mounted;
        StatePill.Visibility=pair.Limited || failed || mounted?Visibility.Visible:Visibility.Collapsed;
        StateTitle.Text=failed?"已停止读取":mounted?"只读盘已挂载":
            pair.Reference.Protection!=null||pair.Current.Protection!=null?"跨版本区段冲突":
            pair.Current.Partial||pair.Reference.Partial?"部分目录":pair.Current.Historical||pair.Reference.Historical?"含历史检查点":"含受限记录";
        Hint.Text=failed?"来源已停止。以下为先前的对照结果。":mounted?"卸载本程序的盘符后可复核正文或切换版本。":
            (pair.Reference.Protection??pair.Current.Protection) is {} guard?
                $"与较新索引或管理区重叠，已拦截 {guard.BlockedStreams:N0} 个数据流。可筛选「含风险提醒」。":
            pair.CheckedFiles>0?$"已复核正文 {pair.CheckedFiles:N0} 对，{pair.DifferentFiles:N0} 对不同。仅单侧列出不能证明删除。":
            "单侧列出不能证明删除。字段相同也需另行核对正文。";
        Hint.ToolTip=Hint.Text;
        ChangeButton.IsEnabled=!stopped && !attached;
        UpdateSelection();
    }

    internal void RefreshSelected()
    {
        UpdateAvailability(stopped,attached);
        Relist(false,Selected);
    }
    internal void SelectReference(VersionRow? row)
    {
        changing=true;
        try
        {
            ((RadioButton)Scopes.Children[0]).IsChecked=true;
            category=0;Filter.SelectedIndex=0;Query.Clear();
        }
        finally{changing=false;}
        Relist(false,row);
    }
    void Relist(bool debounce=false,VersionRow? keep=null)
    {
        if(changing || Current==null)return;
        search?.Cancel();
        var next=new CancellationTokenSource();
        search=next;
        PendingFilter=Apply(Current,category,Filter.SelectedIndex,Query.Text,next,debounce,keep);
    }
    async Task Apply(VersionComparison pair,int scope,int filter,string keyword,CancellationTokenSource token,
        bool debounce,VersionRow? keep)
    {
        var ct=token.Token;
        Count.Text="筛选中…";Entries.ItemsSource=null;Empty.Visibility=Visibility.Collapsed;
        try
        {
            if(debounce)await Task.Delay(100,ct);
            var (results,selected)=await Task.Run(()=>
            {
                var list=new List<Line>();
                Line? selection=null;
                foreach(var row in pair.Diff.Rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if(scope>0 && (int)row.Result!=scope-1)continue;
                    var hashes=pair.Hashes(row);
                    bool show=filter switch
                    {
                        1=>row.Attention || hashes is {Same:false},
                        2=>row.Reference?.Kind==EntryKind.File || row.Current?.Kind==EntryKind.File,
                        3=>row.Reference?.IsFolder==true || row.Current?.IsFolder==true,
                        4=>row.Warnings!=0,5=>row.CanHash,6=>row.CanHash && hashes==null,
                        7=>hashes?.Same==true,8=>hashes?.Same==false,
                        9=>Media(row,TypeFilterKind.Images)||Media(row,TypeFilterKind.Videos),
                        10=>Media(row,TypeFilterKind.Images),11=>Media(row,TypeFilterKind.Videos),
                        12=>row.Reference?.Resource!=null || row.Current?.Resource!=null,
                        _=>true
                    };
                    if(!show || !VersionLabels.Matches(row,keyword))continue;
                    var line=new Line(row,hashes);
                    list.Add(line);
                    if(row==keep)selection=line;
                }
                return (list,selection);
            },ct);
            if(ct.IsCancellationRequested || pair!=Current || search!=token)return;
            Count.Text=$"{results.Count:N0} / {pair.Diff.Totals.Count:N0} 项";
            Entries.ItemsSource=results;
            Empty.Visibility=results.Count==0?Visibility.Visible:Visibility.Collapsed;
            if(selected!=null)Entries.SelectedItem=selected;
            if(results.Count>0)Entries.ScrollIntoView(selected??results[0]);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        finally
        {
            if(search==token)search=null;
            token.Dispose();
        }
        static bool Media(VersionRow row,TypeFilterKind type)=>
            row.Reference is {Kind:EntryKind.File} a && FileRow.Category(a)==type ||
            row.Current is {Kind:EntryKind.File} b && FileRow.Category(b)==type;
    }
    void Resize(object sender,SizeChangedEventArgs e)
    {
        bool low=e.NewSize.Height<580,narrow=e.NewSize.Width<900;
        Page.Margin=low?new(16,12,16,11):narrow?new(21,18,21,17):new(32,26,32,22);
        Metrics.Margin=low?new(0,9,0,8):new(0,18,0,15);
        Scopes.Height=low?51:65;
        FilterRow.Margin=new(0,0,0,low?7:12);
        QueryBox.Width=narrow?213:264;
        Footer.Margin=new(0,low?9:16,0,0);
        TableHeading.Height=low?29:35;
    }
    void Category(object sender,RoutedEventArgs e)
    {
        category=Scopes.Children.IndexOf((UIElement)sender);
        Relist();
    }
    void OnFilter(object sender,SelectionChangedEventArgs e)=>Relist();
    void OnQuery(object sender,TextChangedEventArgs e)
    {
        var blank=Query.Text.Length==0;
        SearchHint.Visibility=blank?Visibility.Visible:Visibility.Collapsed;
        ResetQuery.Visibility=blank?Visibility.Collapsed:Visibility.Visible;
        Relist(true);
    }
    void Reset(object sender,RoutedEventArgs e){Query.Clear();Query.Focus();}
    void OnSelection(object sender,SelectionChangedEventArgs e)=>UpdateSelection();
    void UpdateSelection()
    {
        DetailsButton.IsEnabled=Selected!=null;
        HashButton.IsEnabled=!stopped && !attached && Selected?.CanHash==true;
    }
    void ListKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter || Selected==null)return;
        e.Handled=true;Inspect?.Invoke();
    }
    void ClickEntry(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject child ||
            ItemsControl.ContainerFromElement(Entries,child) is not ListBoxItem {Content:Line line})return;
        Entries.SelectedItem=line;e.Handled=true;Inspect?.Invoke();
    }
}
