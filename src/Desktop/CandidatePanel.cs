using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Export;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class ReviewPanel
{
    static readonly string[] NormalFilters=["全部项目","需检查","未核对内容","未找到路径","不可直接读取","大小不同",
        "摘要不同","读取异常","摘要一致"];
    static readonly string[] IndependentFilters=["本批全部","未完成","与清单相符","与清单不同","核对异常","已另存"];
    internal CandidateReview? Independent {get;private set;}
    internal CandidateReview? LastBatch {get;private set;}
    internal CandidateRow? Highlighted=>(Entries.SelectedItem as Row)?.Independent;
    internal int[] Chosen()=>Entries.SelectedItems.Cast<Row>().Select(r=>r.Item.Expected.Number).ToArray();
    string previousQuery="";
    int previousFilter;

    void PrepareReference(DigestReview review)
    {
        Entries.ItemsSource=null;Entries.SelectionMode=SelectionMode.Single;
        Heading.Text="清单核对";
        BackButton.ToolTip="返回文件列表  Esc";
        AutomationProperties.SetName(BackButton,"返回文件列表");
        InfoButton.Content="清单信息";
        SwitchButton.Visibility=Visibility.Visible;
        SwitchButton.Content="更换清单…";SwitchButton.Tag="\uE8E5";
        TotalTitle.Text="清单项目";PendingTitle.ToolTip="已定位且可以读取，尚未核对内容";
        SaveButton.ToolTip="保存全清单的逐项结果，包含文件名和摘要";
        bool partial=review.Catalog.Stats.FoldersWithGaps>0;
        Filter.ItemsSource=partial?[..NormalFilters,"有独立线索","已排除的线索"]:NormalFilters;
        CandidateButton.Visibility=review.Totals.Candidates>0?Visibility.Visible:Visibility.Collapsed;
        CandidateButton.Content=$"独立线索  {review.Totals.Candidates:N0}";
        CandidateButton.ToolTip="未定位项中有同名、同大小的独立记录。查看线索，不读取文件正文。";
        CandidateButton.IsEnabled=true;
        CandidateButton.Tag="\uEE1A";
    }
    internal void BackToList()
    {
        if(Current==null || Independent==null)return;
        Bind(Current,Filename);
        Filter.SelectedIndex=previousFilter;Query.Text=previousQuery;
        CandidateButton.Focus();
    }
    internal void ShowIndependent(CandidateReview plan)
    {
        if(Current==null || plan.Reference.Catalog!=Current.Catalog || plan.Reference.Folder!=Current.Folder ||
            plan.Reference.List.Sha256!=Current.List.Sha256)throw new InvalidOperationException("这批结果来自不同的卷或清单。");
        if(Independent==null){previousFilter=Filter.SelectedIndex;previousQuery=Query.Text;}
        changing=true;
        try
        {
            Current=plan.Reference;Independent=plan;
            bool preview=plan.State==ReviewState.Preview;
            if(!preview)LastBatch=plan;
            Heading.Text="独立核对";
            Entries.ItemsSource=null;Entries.SelectionMode=SelectionMode.Extended;
            BackButton.ToolTip="返回清单核对  Esc";
            AutomationProperties.SetName(BackButton,"返回清单核对");
            SwitchButton.Content="上批结果";SwitchButton.Tag="\uE81C";
            SwitchButton.Visibility=preview && LastBatch!=null?Visibility.Visible:Visibility.Collapsed;
            SwitchButton.IsEnabled=true;
            InfoButton.Content="核对范围";
            StateTitle.Text=plan.State switch
            {
                ReviewState.Preview=>"原路径缺失",
                ReviewState.Cancelled=>"已取消",
                ReviewState.Stopped=>"读取已停止",
                _=>plan.AllMatched?"本批正文相符":"本批有差异"
            };
            StateTitle.Foreground=plan.AllMatched?good:attention;
            StatePill.Background=new SolidColorBrush(plan.AllMatched?Color.FromRgb(218,244,235):Color.FromRgb(255,239,215));
            var t=Current.Totals;
            Source.Text=$"清单 {t.Count:N0} 项  ·  未找到路径 {t.Missing:N0} 项  ·  可核对线索 {t.Candidates:N0} 项  ·  {Current.Folder.Path}";
            Source.ToolTip=Source.Text+"\n"+Filename;
            TotalTitle.Text=preview?"独立线索":"本批项目";
            PendingTitle.ToolTip="有可检查的独立记录，但尚未完成两次读取";
            Total.Text=plan.Rows.Count.ToString("N0");Pending.Text=plan.Pending.ToString("N0");
            Matched.Text=plan.Matches.ToString("N0");Issues.Text=(plan.Mismatches+plan.Errors).ToString("N0");
            AmountTitle.Text=preview?"每遍读取":"相符大小";
            Amount.Text=Display.Size(preview?plan.Bytes:plan.MatchingBytes);
            Filter.ItemsSource=preview?new[]{"全部线索"}:IndependentFilters;
            Filter.SelectedIndex=0;Query.Clear();
            SaveButton.ToolTip="保存本视图全部线索的结果，不受筛选或选择影响";
            CandidateButton.Tag=preview?"\uE762":"\uEE1A";
            ReadButton.Content="核对所选…";
            UpdateIndependent();
        }
        finally{changing=false;}
        Relist(false);
        BackButton.Focus();
    }

    void UpdateIndependent()
    {
        if(Independent is not {} view)return;
        bool preview=view.State==ReviewState.Preview;
        int selected=Entries.SelectedItems.Count;
        bool all=selected>0 && selected==Entries.Items.Count;
        CandidateButton.Content=preview?all?"取消全选":"全选筛选结果":"查看全部线索";
        CandidateButton.IsEnabled=preview?Entries.Items.Count>0:!view.Reference.Catalog.Faulted;
        CandidateButton.ToolTip=preview?"只选择当前筛选命中的行。也可以按 Ctrl+A。":"返回所有通过筛选的线索。可随时打开上批结果。";
        bool failed=view.Reference.Catalog.Faulted;
        ReadButton.IsEnabled=!failed && selected>0;
        InspectButton.IsEnabled=selected==1;
        Hint.Text=failed?"来源已停止读取，仅保留现有结果。":
            selected>0?$"已选 {selected:N0} 项，仅读取选中的文件正文。":
            !preview && view.Batch!=null?$"已另存 {view.Batch.Verified:N0} 项。目标位置见“核对范围”。":
            !preview?"双击对照摘要。原目录项仍缺失。":
            "请选中要核对的行。不会还原原路径。";
        Hint.ToolTip=view.StopReason??Hint.Text;
    }
    internal void ToggleShown()
    {
        if(Independent is not {State:ReviewState.Preview})return;
        if(Entries.SelectedItems.Count==Entries.Items.Count)Entries.UnselectAll();else Entries.SelectAll();
    }
    List<Row> FilterIndependent(CandidateReview review,int filter,string keyword,CancellationToken cancel)
    {
        var results=new List<Row>();
        foreach(var row in review.Rows)
        {
            cancel.ThrowIfCancellationRequested();
            bool show=filter switch
            {
                1=>row.State==CandidateState.Pending,2=>row.State==CandidateState.Match,
                3=>row.State==CandidateState.Mismatch,4=>row.State is CandidateState.Stopped or CandidateState.Unstable,
                5=>row.SavedName!=null,_=>true
            };
            if(show && (keyword.Length==0 || row.Expected.Path.Contains(keyword,StringComparison.OrdinalIgnoreCase)))
                results.Add(new(row.Reference,row.State==CandidateState.Match?good:row.State==CandidateState.Pending?muted:attention,row));
        }
        return results;
    }
}
