using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class ReviewPanel:UserControl
{
    internal sealed record Row(FileComparison Item,Brush StatusBrush,CandidateRow? Independent=null)
    {
        public string Label=>Independent?.Label??(Item.CandidateId!=null?"路径缺失 · 有线索":Item.Label);
        public string Size=>Independent!=null?Display.Size(Independent.Length):
            Item.File is {Kind:EntryKind.File} file?Display.Size(file.Length):
            Item.Expected.Length is long n?Display.Size(n)+" *":"—";
        public override string ToString()=>Item.Expected.Number+"  "+Item.Expected.Path+"  "+Label;
    }
    internal DigestReview? Current {get;private set;}
    internal FileComparison? Selected=>(Entries.SelectedItem as Row)?.Item;
    internal Task PendingFilter {get;private set;}=Task.CompletedTask;
    internal string Filename {get;private set;}="";
    bool changing;
    CancellationTokenSource? search;
    Brush good=null!,muted=null!,attention=null!;
    internal event Action? Inspect;

    public ReviewPanel()
    {
        InitializeComponent();
        good=(Brush)FindResource("Good");
        muted=(Brush)FindResource("Muted");
        attention=(Brush)FindResource("Amber");
        Filter.ItemsSource=NormalFilters;
        Filter.SelectedIndex=0;
    }
    internal void Clear()
    {
        search?.Cancel();search=null;
        Current=null;Filename="";Independent=null;LastBatch=null;
        Entries.ItemsSource=null;Source.Text="";Source.ToolTip=null;Count.Text="";
        Query.Clear();
    }
    internal void Bind(DigestReview value,string filename)
    {
        changing=true;
        try
        {
            if(Current!=value)LastBatch=null;
            Current=value;Filename=filename;Independent=null;
            PrepareReference(value);
            var t=value.Totals;
            bool preview=value.State==ReviewState.Preview;
            bool warn=t.Issues>0 || value.State is ReviewState.Cancelled or ReviewState.Stopped;
            StateTitle.Text=value.State switch
            {
                ReviewState.Preview=>"目录预检",
                ReviewState.Cancelled=>"核对已取消",
                ReviewState.Stopped=>"核对已停止",
                _=>value.AllMatched?"清单内全部一致":"清单内有待检查项"
            };
            StateTitle.Foreground=warn?attention:preview?(Brush)FindResource("Accent"):good;
            StatePill.Background=new SolidColorBrush(warn?Color.FromRgb(255,239,215):
                preview?Color.FromRgb(224,237,255):Color.FromRgb(218,244,235));
            var cat=value.Catalog;
            Source.Text=$"{cat.Quality}  ·  {cat.Volume.Name}  ·  {value.Folder.Path}  ·  {System.IO.Path.GetFileName(filename)}";
            Source.ToolTip=Source.Text+"\n"+filename;
            Total.Text=t.Count.ToString("N0");Pending.Text=t.Pending.ToString("N0");
            Matched.Text=t.Matches.ToString("N0");Issues.Text=t.Issues.ToString("N0");
            AmountTitle.Text=preview?"可核对大小":"相符大小";
            Amount.Text=Display.Size(preview?t.EligibleBytes:t.MatchedBytes);
            ReadButton.Content=preview?"核对文件内容":"重新核对…";
            Filter.SelectedIndex=0;Query.Clear();
            UpdateAvailability();
        }
        finally{changing=false;}
        Relist(false);
    }
    internal void UpdateAvailability()
    {
        if(Current is not { } v)return;
        if(Independent!=null){UpdateIndependent();return;}
        CandidateButton.IsEnabled=!v.Catalog.Faulted || LastBatch!=null;
        ReadButton.IsEnabled=v.Totals.Eligible>0 && !v.Catalog.Faulted;
        SwitchButton.IsEnabled=!v.Catalog.Faulted;
        Hint.Text=v.Catalog.Faulted?"来源已停止读取。仅显示停读前的记录。":
            v.State==ReviewState.Preview?"预检只对照路径和已知大小，尚未核对文件内容。":
            v.State==ReviewState.Cancelled?"已取消。未核对项目仍计入总数。":
            v.State==ReviewState.Stopped?"核对已停止。请查看清单信息。":
            "仅对照清单所列文件的主数据。双击查看路径和摘要。";
        Hint.ToolTip=v.StopReason??Hint.Text;
    }
    void Relist(bool debounce)
    {
        if(changing || Current==null)return;
        search?.Cancel();
        var cancel=new CancellationTokenSource();
        search=cancel;
        PendingFilter=ApplyAsync(Current,Independent,Query.Text,Filter.SelectedIndex,cancel,debounce);
    }
    async Task ApplyAsync(DigestReview review,CandidateReview? independent,string keyword,int filter,CancellationTokenSource cancel,bool debounce)
    {
        var ct=cancel.Token;
        Count.Text="筛选中…";Entries.ItemsSource=null;NoResults.Visibility=Visibility.Collapsed;
        try
        {
            if(debounce)await Task.Delay(105,ct);
            var results=await Task.Run(()=>
            {
                var list=new List<Row>();
                if(independent!=null)return FilterIndependent(independent,filter,keyword,ct);
                foreach(var row in review.Rows)
                {
                    ct.ThrowIfCancellationRequested();
                    bool show=filter switch
                    {
                        1=>row.Issue,2=>row.Outcome==DigestOutcome.Pending,3=>row.Outcome==DigestOutcome.Missing,
                        4=>row.Outcome==DigestOutcome.Unavailable,5=>row.Outcome==DigestOutcome.SizeMismatch,
                        6=>row.Outcome==DigestOutcome.Mismatch,7=>row.Outcome is DigestOutcome.ReadError or DigestOutcome.Unstable,
                        8=>row.Outcome==DigestOutcome.Match,9=>row.CandidateId!=null,10=>row.CandidateExcluded!=null,_=>true
                    };
                    if(show && (keyword.Length==0 || row.Expected.Path.Contains(keyword,StringComparison.OrdinalIgnoreCase)))
                        list.Add(new(row,row.Issue?attention:row.Outcome==DigestOutcome.Match?good:muted));
                }
                return list;
            },ct);
            if(ct.IsCancellationRequested || Current!=review || Independent!=independent || search!=cancel)return;
            Entries.ItemsSource=results;
            Count.Text=$"{results.Count:N0} / {independent?.Rows.Count??review.Totals.Count:N0} 项";
            if(independent!=null)UpdateIndependent();
            NoResults.Visibility=results.Count==0?Visibility.Visible:Visibility.Collapsed;
            if(results.Count>0)Entries.ScrollIntoView(results[0]);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        finally
        {
            if(ReferenceEquals(search,cancel))search=null;
            cancel.Dispose();
        }
    }
    void Resize(object sender,SizeChangedEventArgs e)
    {
        bool shortWindow=e.NewSize.Height<580;
        Page.Margin=shortWindow?new(17,12,17,11):e.NewSize.Width<1000?new(22,18,22,17):new(32,26,32,22);
        Metrics.Padding=shortWindow?new(15,5,15,5):new(22,13,22,13);
        Metrics.Margin=shortWindow?new(0,10,0,9):new(0,21,0,18);
        FilterRow.Margin=new(0,0,0,shortWindow?7:12);
        QueryBox.Width=e.NewSize.Width<900?220:264;
        Footer.Margin=new(0,shortWindow?9:16,0,0);
        TableHeading.Height=shortWindow?29:35;
    }
    void OnFilter(object sender,SelectionChangedEventArgs e)=>Relist(false);
    void OnQuery(object sender,TextChangedEventArgs e)
    {
        bool blank=Query.Text.Length==0;
        SearchHint.Visibility=blank?Visibility.Visible:Visibility.Collapsed;
        ResetQuery.Visibility=blank?Visibility.Collapsed:Visibility.Visible;
        Relist(true);
    }
    void Reset(object sender,RoutedEventArgs e){Query.Clear();Query.Focus();}
    void OnSelection(object sender,SelectionChangedEventArgs e)
    {
        InspectButton.IsEnabled=Selected!=null;
        if(!changing && Independent!=null)UpdateIndependent();
    }
    void ListKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter || Selected==null)return;
        e.Handled=true;Inspect?.Invoke();
    }
    void ClickEntry(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject child ||
            ItemsControl.ContainerFromElement(Entries,child) is not ListBoxItem {Content:Row row})return;
        Entries.SelectedItem=row;e.Handled=true;Inspect?.Invoke();
    }
}
