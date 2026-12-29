using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class LocalPanel:UserControl
{
    internal sealed record Line(LocalRow Item)
    {
        public string Label=>Item.Label;
        public string DisplayName=>IndexPathText.Display(Item.Source.Name);
        public string NameHint=>Item.Source.Kind==EntryKind.Ambiguous?"路径冲突":
            Item.Source.IdentityNotice!=null?"归属待核对":Item.DisplayWarning?"含特殊字符":Item.PathRenamed?"名称已转换":"";
        public Visibility NameHintVisible=>Item.NeedsNameReview?Visibility.Visible:Visibility.Collapsed;
        public string Tone=>Item.Status switch
        {
            LocalStatus.Match=>"#08705A",LocalStatus.Folder=>"#526580",LocalStatus.Pending=>"#1E5DBF",
            LocalStatus.Missing=>"#965009",_=>Item.Different?"#AA3823":"#85480C"
        };
        public string Folder=>IndexPathText.Display(Item.Source.Parent?.Path??@"\");
        public string OriginalSize=>Item.Source.IsFolder?"文件夹":Item.Source.Readable?Display.Size(Item.Source.Length):"受限";
        public string LocalSize=>Item.LocalLength is long n?Display.Size(n):Item.Status==LocalStatus.Folder?"文件夹":"—";
        public string Tip=>IndexPathText.Display(Item.Source.Path)+"\n本地  "+IndexPathText.Display(Item.Relative)+
            (Item.Reason!=null?"\n"+Item.Reason:"")+(Item.Source.IdentityNotice is {} hint?"\n"+hint:"")+
            (Item.PathRenamed?"\n卷内原路径  "+IndexPathText.Original(Item.Source.OriginalPath):"");
        public string Passes=>Item.Status switch
        {
            LocalStatus.Folder=>"—",
            LocalStatus.Match or LocalStatus.Mismatch=>Item.SourceRepeat==null?"各读一遍":"各读两遍",
            _=>Item.LocalHash==null && Item.SourceHash==null?"未核对正文":"未完成"
        };
        public override string ToString()=>IndexPathText.Display(Item.Source.Path)+"  "+Label+"  "+Passes+"  "+NameHint;
    }

    internal LocalReview? Current {get;private set;}
    internal LocalRow? Selected=>(Entries.SelectedItem as Line)?.Item;
    internal Task PendingFilter {get;private set;}=Task.CompletedTask;
    internal event Action? Inspect;
    bool changing;
    int category;
    CancellationTokenSource? search;

    public LocalPanel()
    {
        InitializeComponent();
        Filter.ItemsSource=new[]{"全部类型","需要关注","普通文件","文件夹","仅大小不同","仅正文不同","已转换名称",
            "含资源分支","照片与视频","图片与 RAW","视频","仅复读异常","名称与归属"};
        Filter.SelectedIndex=0;
    }

    internal void Clear()
    {
        search?.Cancel();search=null;Current=null;
        Entries.ItemsSource=null;Query.Clear();Source.Text=Count.Text="";Source.ToolTip=Hint.ToolTip=null;
    }

    internal void Bind(LocalReview shown,bool keep=false)
    {
        changing=true;
        var selected=keep?Selected?.Source:null;
        try
        {
            Current=shown;
            string name=System.IO.Path.GetFileName(shown.LocalPath);
            string source=IndexPathText.Display(shown.Catalog.Volume.Name)+"  "+IndexPathText.Display(shown.Source.Path);
            Source.Text="APFS  "+source+"     ↔     本地  "+IndexPathText.Display(name.Length==0?shown.LocalPath:name);
            Source.ToolTip="APFS  "+source+"\n本地  "+IndexPathText.Display(shown.LocalPath);
            var t=shown.Totals;
            int[] counts=[t.Count,t.Pending,t.Matches,t.Different,t.Missing,t.Blocked+t.Changed+t.ReadErrors+t.Unstable];
            for(int i=0;i<counts.Length;i++)
            {
                var button=(RadioButton)Scopes.Children[i];
                button.Tag=counts[i].ToString("N0");
                AutomationProperties.SetName(button,button.Content+"  "+button.Tag);
            }
            // Do not leave a completed run hidden under the 'pending' scope.
            if(!keep || category==1 && t.Pending==0)
            {
                ((RadioButton)Scopes.Children[0]).IsChecked=true;
                category=0;
            }
            if(!keep){Filter.SelectedIndex=0;Query.Clear();}
        }
        finally{changing=false;}
        UpdateAvailability();
        Relist(false,selected);
    }

    internal void UpdateAvailability()
    {
        if(Current is not {} shown)return;
        var t=shown.Totals;
        bool failed=shown.Catalog.Faulted,preview=shown.State==ReviewState.Preview;
        bool plain=!shown.Limited && t.NameReview==0;
        bool good=!failed && shown.AllVisibleMatch && plain;
        StateTitle.Text=failed?"源端已停读":shown.State switch
        {
            ReviewState.Stopped=>"核对已中止",ReviewState.Cancelled=>"已取消",
            ReviewState.Preview=>shown.Limited?"受限预检":"仅预检",
            _=>shown.AllVisibleMatch?(t.NameReview>0?"正文一致 · 核对名称":"可见正文一致"):
                t.Attention>0?"需要关注":"未核对正文"
        };
        StatePill.Background=new SolidColorBrush(good?Color.FromRgb(220,245,235):
            preview && !failed && plain?Color.FromRgb(229,240,255):Color.FromRgb(255,241,216));
        StateTitle.Foreground=(Brush)FindResource(good?"Good":preview && !failed && plain?"Accent":"Amber");
        string scope=shown.Limited?"受限目录，仅核对可见正文。":"仅核对可见正文。";
        Hint.Text=failed?"来源已停止读取。仅显示之前的核对结果。":shown.StopReason??(preview?
            $"未读取正文。可核对 {shown.Eligible:N0} 个文件，每遍每端 {Display.Size(shown.EligibleBytes)}。"+
                (shown.Limited?"含历史或受限记录。":""):
            $"相符 {t.Matches:N0} 个文件，共 {Display.Size(t.MatchedBytes)}。"+scope);
        if(t.NameReview>0)
            Hint.Text=$"名称与归属待核对 {t.NameReview:N0} 项。"+Hint.Text;
        Hint.ToolTip=Hint.Text+" 未检查本地多出的文件和 Mac 附加数据。";
        ChangeButton.IsEnabled=!failed;
        SubsetButton.Visibility=shown.MayCopy?Visibility.Visible:Visibility.Collapsed;
        ReadButton.IsEnabled=!failed && (!preview || shown.Eligible>0);
        ReadButton.Content=preview?"核对正文…":"重新预检…";
        ReadButton.ToolTip=failed?"请重新打开来源":!preview?"重新检查同一范围，替换当前结果":
            shown.Eligible==0?"没有大小相符的可读文件":"读取本次预检中所有可核对文件的正文，筛选仅影响显示";
        UpdateSelection();
    }

    void Relist(bool debounce=false,Entry? keep=null)
    {
        if(changing || Current==null)return;
        search?.Cancel();
        search=new();
        PendingFilter=Apply(Current,category,Filter.SelectedIndex,Query.Text,search,debounce,keep);
    }
    static bool Contains(string? value,string key)=>value?.Contains(key,StringComparison.OrdinalIgnoreCase)==true;
    static bool Show(LocalRow row,int area,int filter,string keyword)
    {
        bool categoryMatch=area switch
        {
            1=>row.Status==LocalStatus.Pending,2=>row.Status==LocalStatus.Match,3=>row.Different,
            4=>row.Status==LocalStatus.Missing,5=>row.Blocked,_=>true
        };
        if(!categoryMatch)return false;
        var e=row.Source;
        bool type=filter switch
        {
            1=>row.Issue,2=>e.Kind==EntryKind.File,3=>e.IsFolder,4=>row.Status==LocalStatus.LengthMismatch,
            5=>row.Status==LocalStatus.Mismatch,6=>row.PathRenamed,7=>e.Resource!=null,
            8=>FileRow.Category(e) is TypeFilterKind.Images or TypeFilterKind.Videos,
            9=>FileRow.Category(e)==TypeFilterKind.Images,10=>FileRow.Category(e)==TypeFilterKind.Videos,
            11=>row.Status is LocalStatus.LocalUnstable or LocalStatus.SourceUnstable,12=>row.NeedsNameReview,_=>true
        };
        return type && (keyword.Length==0 || Contains(e.Path,keyword) || Contains(row.Relative,keyword) ||
            Contains(e.OriginalName,keyword) || (row.PathRenamed && Contains(e.OriginalPath,keyword)) ||
            Contains(row.LocalHash,keyword) || Contains(row.SourceHash,keyword) ||
            Contains(row.SourceRepeat,keyword) || Contains(row.LocalRepeat,keyword));
    }
    async Task Apply(LocalReview review,int scope,int filter,string keyword,CancellationTokenSource token,
        bool debounce,Entry? keep)
    {
        var cancel=token.Token;
        Count.Text="筛选中…";Entries.ItemsSource=null;Empty.Visibility=Visibility.Collapsed;
        try
        {
            if(debounce)await Task.Delay(100,cancel);
            var (results,selected)=await Task.Run(()=>
            {
                List<Line> lines=[];
                Line? choice=null;
                foreach(var row in review.Rows)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(!Show(row,scope,filter,keyword))continue;
                    var line=new Line(row);
                    lines.Add(line);
                    if(keep==row.Source)choice=line;
                }
                return (lines,choice);
            },cancel);
            if(cancel.IsCancellationRequested || review!=Current || search!=token)return;
            Count.Text=$"{results.Count:N0} / {review.Rows.Count:N0} 项"+
                (review.Totals.Directories>0 && review.Rows.Count==results.Count?$"  ·  含 {review.Totals.Directories:N0} 个目录":"");
            Entries.ItemsSource=results;
            Empty.Visibility=results.Count==0?Visibility.Visible:Visibility.Collapsed;
            if(selected!=null)Entries.SelectedItem=selected;
            if(results.Count>0)Entries.ScrollIntoView(selected??results[0]);
        }
        catch(OperationCanceledException)when(cancel.IsCancellationRequested){}
        finally
        {
            if(search==token)search=null;
            token.Dispose();
        }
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
    void UpdateSelection()=>DetailsButton.IsEnabled=Selected!=null;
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
