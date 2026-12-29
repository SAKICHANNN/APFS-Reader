using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class CoveragePanel:UserControl
{
    public CoveragePanel()
    {
        InitializeComponent();
        Filter.ItemsSource=new[]{"全部路径","需要关注","尚未完成","已找到匹配","没有匹配副本","副本缺失","内容不同",
            "无法核对","记录冲突","无可用记录","名称与归属","多个候选","未读的重复项","普通文件","文件夹","附加数据"};
        Filter.SelectedIndex=0;
    }
    internal sealed record Line(CoverageRow Item,bool Preview)
    {
        // Display only. Never pass this representation to the file system.
        static string Limit(string value,int cap)
        {
            if(value.Length<=cap)return DirectoryIndex.Label(value);
            int n=cap/2;
            int a=char.IsHighSurrogate(value[n-1])?n-1:n;
            int b=char.IsLowSurrogate(value[^n])?n-1:n;
            return DirectoryIndex.Label(value[..a])+"…"+DirectoryIndex.Label(value[^b..]);
        }
        public string Title=>Limit((Item.Source=="/"?"/":Item.Source[(Item.Source.LastIndexOf('/')+1)..])+
            (Item.Attribute==null?"":"  ·  "+Item.Attribute),300);
        public string Location=>Limit(Item.Path,450);
        public string Tip=>Limit(Item.Source,750)+"\n"+Location+"\n"+Label+(Note.Length>0?"  ·  "+Note:"");
        public string Size=>Item.Folder?"文件夹":Item.Status==CoverageStatus.Conflict?"待确认":
            Item.Size is long len?Display.Size(len):"—";
        public string Batch=>Item.ChosenBatch is int n?$"第 {n} 批":"—";
        public string Options=>$"{Item.Candidates.Count} 条记录";
        public string Label=>Item.Status switch
        {
            CoverageStatus.Pending when Item.Candidates.Any(c=>c.Check==CoverageCheck.Match && !c.Rechecked)=>"尚未终检",
            CoverageStatus.Pending=>Preview?"待复核":"未完成",
            CoverageStatus.Conflict=>"记录冲突",
            CoverageStatus.Covered when Item.Extra=>"附加数据相符",
            CoverageStatus.NoRecord=>"无可用记录",
            CoverageStatus.Missing=>"未找到副本",
            CoverageStatus.Unavailable=>"无法复核",
            CoverageStatus.Different=>"内容不同",
            _=>Item.Label
        };
        public string Note=>Item.NameReview?"名称或归属待核":
            !Preview && Item.HasUnfinishedChecks && Item.Status==CoverageStatus.Covered?"另有候选未完成":
            Item.Status==CoverageStatus.Covered && Item.Issue?"另有异常记录":
            Item.Candidates.Any(c=>c.Check==CoverageCheck.NotRead)?"另有重复项未读":"";
        public Visibility NoteVisible=>Note.Length>0?Visibility.Visible:Visibility.Collapsed;
        public string Tone=>Item.Issue || Note.Length>0?"#93510C":Item.Status==CoverageStatus.Covered?
            "#08715D":Preview?"#3C5C87":"#93510C";
        public override string ToString()=>Title+"  "+Location+"  "+Size+"  "+Batch+"  "+Label+"  "+Note;
    }

    internal BatchCoverage? Current {get;private set;}
    internal CoverageRow? Selected=>(Entries.SelectedItem as Line)?.Item;
    internal Task PendingFilter {get;private set;}=Task.CompletedTask;
    internal event Action? ShowEntry,ShowBatches;
    CancellationTokenSource? search;
    static Visibility Shown(bool visible)=>visible?Visibility.Visible:Visibility.Collapsed;

    internal void Show(BatchCoverage report)
    {
        int? keep=Selected?.Number;
        Current=report;
        var t=report.Totals;
        var area=report.Baseline is int n?$"仅第 {n} 批列出的路径":"合并所有列出路径";
        string id=$"{report.Batches.Count} 批  ·  {area}  ·  卷版本 {report.Batches[0].Xid}";
        bool preview=report.State==ReviewState.Preview;
        bool caution=report.State is ReviewState.Cancelled or ReviewState.Stopped ||
            !preview && (!report.AllListedCovered || report.HasWarnings) || preview && (report.HasWarnings || t.Pending==0);

        Status.Foreground=(System.Windows.Media.Brush)FindResource(caution?"Amber":preview?"Muted":"Good");
        string amount=preview?$"{t.Files:N0} 个文件  ·  {t.Attributes:N0} 项附加数据  ·  {t.Folders:N0} 个文件夹":
            $"已匹配 {t.Covered:N0} / {t.Count:N0} 项  ·  {Display.Size(t.CoveredBytes)}";
        Scope.Text=amount;
        var notes=new List<string>();
        void Add(string item,int count){if(count!=0)notes.Add($"{item} {count:N0}");}
        if(report.StopReason is {} why)notes.Add(why);
        if(preview)notes.Add("未读取副本正文");
        if(t.Count==0)notes.Add("没有列出路径");
        Add("冲突",t.Conflicts);
        Add("无可用记录",t.NoRecord);
        Add("缺失",t.Missing);
        Add("内容不同",t.Different);
        Add("无法核对",t.Unavailable);
        Add("名称或归属待核",t.NameReview);
        if(!preview)
        {
            Add("候选异常",t.FailedChecks);
            Add("初读后待终检",t.AwaitingRecheck);
            Add("尚未检查的候选",t.PendingChecks);
            Add("未读重复项",t.Unused);
            Add("改用其他批次",t.Fallbacks);
        }
        int unpinned=report.Batches.Count(x=>!x.Pinned);
        if(unpinned>0)notes.Add($"{unpinned} 批未提供原摘要");
        if(report.Batches.Any(x=>x.HasRecordWarnings()))
            notes.Add("请查看批次与历史");
        Status.Text=notes.Count>0?string.Join("  ·  ",notes):"列出项目均已匹配。文件夹仅核对存在性。";
        Status.ToolTip=Status.Text;
        Hint.Text=id+"。仅核对本地记录中的项目，未检查源盘。";
        Hint.ToolTip=Hint.Text;
        Apply(false,keep);
    }

    internal void Release()
    {
        search?.Cancel();
        Current=null;
        Entries.ItemsSource=null;
    }

    void Apply(bool debounce=false,int? selected=null)
    {
        if(Current is not {} report)return;
        search?.Cancel();
        var cancel=search=new CancellationTokenSource();
        PendingFilter=Relist(report,selected??Selected?.Number,Filter.SelectedIndex,Query.Text,cancel,debounce);
    }
    static bool Include(CoverageRow row,int category,string keyword,bool preview)
    {
        bool show=category switch
        {
            1=>row.Issue || !preview && row.HasUnfinishedChecks || row.Candidates.Any(c=>c.Check==CoverageCheck.NotRead),
            2=>row.HasUnfinishedChecks || row.Status==CoverageStatus.Pending,
            3=>row.Status==CoverageStatus.Covered,
            4=>row.Status is not (CoverageStatus.Covered or CoverageStatus.Pending),
            5=>row.Status==CoverageStatus.Missing || row.Candidates.Any(c=>c.Check==CoverageCheck.Missing),
            6=>row.Status==CoverageStatus.Different || row.Candidates.Any(c=>c.Check==CoverageCheck.Different),
            7=>row.Status==CoverageStatus.Unavailable || row.Candidates.Any(c=>c.Check is CoverageCheck.Unavailable or CoverageCheck.Changed),
            8=>row.Status==CoverageStatus.Conflict,
            9=>row.Status==CoverageStatus.NoRecord,
            10=>row.NameReview,11=>row.Candidates.Count>1,12=>row.Candidates.Any(c=>c.Check==CoverageCheck.NotRead),
            13=>!row.Folder && !row.Extra,14=>row.Folder,15=>row.Extra,_=>true
        };
        if(!show || keyword.Length==0)return show;
        bool Hit(string? value)=>value?.Contains(keyword,StringComparison.OrdinalIgnoreCase)==true;
        foreach(var c in row.Candidates)
            if(Hit(c.Path)||Hit(c.Source)||Hit(c.Attribute)||Hit(c.Digest)||Hit(c.First)||Hit(c.Second))return true;
        return false;
    }
    async Task Relist(BatchCoverage report,int? keep,int filter,string keyword,CancellationTokenSource task,bool debounce)
    {
        var token=task.Token;
        Count.Text="筛选中…";Entries.ItemsSource=null;
        Inspect.IsEnabled=false;Empty.Visibility=Visibility.Collapsed;
        bool preview=report.State==ReviewState.Preview;
        try
        {
            if(debounce)await Task.Delay(130,token);
            var (matches,selected)=await Task.Run(()=>
            {
                List<Line> lines=[];
                Line? choice=null;
                foreach(var row in report.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    if(!Include(row,filter,keyword,preview))continue;
                    var line=new Line(row,preview);
                    if(row.Number==keep)choice=line;
                    lines.Add(line);
                }
                return (lines,choice);
            },token);
            if(token.IsCancellationRequested || search!=task || Current!=report)return;
            Count.Text=$"{matches.Count:N0} / {report.Rows.Count:N0} 项";
            Count.ToolTip=Count.Text;
            Entries.ItemsSource=matches;
            Empty.Visibility=Shown(matches.Count==0);
            if(selected!=null)Entries.SelectedItem=selected;
            if(matches.Count>0)Entries.ScrollIntoView(selected??matches[0]);
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        finally
        {
            if(search==task)search=null;
            task.Dispose();
        }
    }
    void FilterChanged(object sender,SelectionChangedEventArgs e)=>Apply();
    void QueryChanged(object sender,TextChangedEventArgs e)
    {
        if(ResetQuery==null)return;
        var clear=Query.Text.Length==0;
        ResetQuery.Visibility=Shown(!clear);Placeholder.Visibility=Shown(clear);
        Apply(true);
    }
    void Reset(object sender,RoutedEventArgs e){Query.Clear();Query.Focus();}
    void Selection(object sender,SelectionChangedEventArgs e)=>Inspect.IsEnabled=Selected!=null;
    void Details(object sender,RoutedEventArgs e){if(Selected!=null)ShowEntry?.Invoke();}
    void Batches(object sender,RoutedEventArgs e)=>ShowBatches?.Invoke();
    void Activate(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton!=MouseButton.Left || e.OriginalSource is not DependencyObject child ||
            ItemsControl.ContainerFromElement(Entries,child) is not ListBoxItem {Content:Line line})return;
        Entries.SelectedItem=line;e.Handled=true;ShowEntry?.Invoke();
    }
    void PanelKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter && Entries.IsKeyboardFocusWithin && Selected!=null)
        {e.Handled=true;ShowEntry?.Invoke();}
        else if(e.Key==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
        {e.Handled=true;Query.Focus();Query.SelectAll();}
    }
    void Resize(object sender,SizeChangedEventArgs e)
    {
        bool small=e.NewSize.Height<365;
        bool narrow=e.NewSize.Width<735;
        QueryBox.Width=narrow?199:270;
        Tools.Margin=new(0,small?6:14,0,small?6:13);
        Hint.Margin=new(1,small?5:10,1,0);
        Summary.Padding=small?new(10,5,10,6):new(15,10,15,10);
        Header.Height=small?26:34;
    }
}
