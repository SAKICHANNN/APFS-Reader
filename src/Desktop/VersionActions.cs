using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
namespace Apfs.Desktop;

public partial class MainWindow
{
    sealed record Choice(ulong? Checkpoint,string Title);
    void SetupDifferences()
    {
        Differences.BackButton.Click+=(_,_)=>CloseDifferences();
        Differences.ChangeButton.Click+=async (_,_)=>await Protect(ChooseBaseline);
        Differences.PairButton.Click+=async (_,_)=>await Protect(MountPair);
        Differences.DetailsButton.Click+=async (_,_)=>await Protect(InspectDifference);
        Differences.HashButton.Click+=async (_,_)=>await Protect(CheckPair);
        Differences.InfoButton.Click+=async (_,_)=>await Protect(VersionInfo);
        Differences.Inspect+=async ()=>await Protect(InspectDifference);
        Differences.SaveButton.Click+=async (_,_)=>await Protect(PickVersionReport);
    }
    void UpdateDifferences(Session s,Catalog c,bool failed,bool mounted)
    {
        bool ready=Differences.Current!=null;
        bool available=c.Snapshot!=null || c.Volume.Snapshots>0 || s.Active?.Container.Checkpoints.Count>1;
        DiffButton.Visibility=VisibleIf(available || ready);
        DiffButton.IsEnabled=ready || !failed && !mounted;
        DiffButton.ToolTip=ready?BrowserText.LastVersions:mounted?BrowserText.BeforeCompare:
            BrowserText.CompareVersionsHint;
        Differences.UpdateAvailability(failed,mounted);
        UpdatePairButton(s,failed,mounted);
    }
    void CloseDifferences(bool clear=false)
    {
        if(clear)Differences.Clear();
        if(Differences.Visibility==Visibility.Collapsed)return;
        Differences.Visibility=Visibility.Collapsed;
        Workspace.IsEnabled=SideRail.IsEnabled=true;
        if(!clear)DiffButton.Focus();
    }
    void ShowDifferences()
    {
        if(Differences.Current==null || Reader is not {Catalog:{} catalog} s)return;
        Notification.Visibility=Visibility.Collapsed;autoHide.Stop();
        Workspace.IsEnabled=SideRail.IsEnabled=false;
        Differences.Visibility=Visibility.Visible;
        UpdateDifferences(s,catalog,s.Failed,s.Mount?.IsMounted==true);
        Differences.BackButton.Focus();
    }
    async void OpenDifferences(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Reader==null || Review.IsVisible || Local.IsVisible || Differences.IsVisible)return;
        if(Differences.Current!=null){ShowDifferences();return;}
        await Protect(ChooseBaseline);
    }
    async Task ChooseBaseline()
    {
        if(OverlayOpen || Reader is not {Active:{} view,Catalog:{} current,Failed:false} s)return;
        if(s.Mount?.IsMounted==true){Toast("请先卸载本程序的只读盘。");return;}
        var volume=current.Snapshot?.Origin??current.Volume;
        var choices=new List<Choice>();
        if(volume.Snapshots>(current.Snapshot==null?0ul:1ul))
            choices.Add(new(null,$"选择具名快照…    ·    检查点 {view.Selection.Checkpoint.Xid}"));
        foreach(var cp in view.Container.Checkpoints)
        {
            if(cp.Xid==view.Selection.Checkpoint.Xid && current.Snapshot==null)continue;
            if(!cp.VolumeIds.Contains(volume.Id))continue;
            var kind=cp.Xid==view.Selection.Checkpoint.Xid?"同一检查点的普通卷":
                cp==view.Container.Latest?"最新候选":"历史检查点";
            choices.Add(new(cp.Xid,$"检查点 {cp.Xid}    ·    {kind}"));
        }
        if(choices.Count==0)
        {
            await Ask("版本对照","\uE8AB",[Body("没有找到该卷的其他检查点或具名快照。")]);
            return;
        }
        var point=current.Snapshot is {} snapshot?$"快照 {snapshot.Xid}":$"检查点 {view.Selection.Checkpoint.Xid}";
        string note=Differences.Current==null?"":"重新对照会替换上次结果，请先导出需要保留的报告。";
        var choice=await Pick("选择对照版",$"当前为 {volume.Name} · {point}。先按原始名称逐层对照目录，不读取文件正文，也不切换当前卷。"+note,
            choices,item=>item.Title,next:"继续");
        if(choice==null || closed || Reader!=s || s.Failed)return;
        ulong? snapId=null;
        if(choice.Checkpoint==null)
        {
            var snapshots=await Work("读取具名快照","正在核对快照索引。",
                (ct,_)=>Task.Run(()=>s.ComparableSnapshots(ct),ct));
            if(snapshots.Count==0){Toast("没有其他可对照的快照。");return;}
            var selected=await Pick("选择对照快照","只显示同一检查点内的其他可选快照。",snapshots,
                snap=>$"{snap.Name}    ·    {Display.Stamp(snap.CreatedUtc)}    ·    {snap.Xid}",next:"对照目录");
            if(selected==null || closed || Reader!=s || s.Failed)return;
            snapId=selected.Xid;
        }
        var before=current.IndexProtection;
        VersionComparison result;
        try
        {
            result=await Work("对照同卷目录","正在核验卷与版本身份。",
                (ct,p)=>Task.Run(()=>s.CompareVersions(choice.Checkpoint,snapId,ct,p),ct));
        }
        finally
        {
            if(before!=current.IndexProtection && Current==current && !closed)
            {
                // A later index can expose reuse of a block that was previously offered as a file.
                // A cancelled display update must not bring back an older permission decision.
                CloseReview(true);CloseDifferences(true);CloseLocal(true);
                ApplyTypes(current);UpdateMount();
                if(!s.Failed)await RelistAsync();
            }
            else if(!closed && Current==current && Differences.Current is {} prior && !s.ReviewStillApplies(prior))
            {
                // A cancelled comparison can still have finished validating a newly seen index.
                CloseDifferences(true);
                UpdateMount();
            }
        }
        if(Current!=current || s.Failed || closed)return;
        Differences.Bind(result);
        ShowDifferences();
    }

    async Task VersionInfo()
    {
        if(OverlayOpen || Differences.Current is not {} v || Reader is not {} s)return;
        var t=v.Diff.Totals;
        List<UIElement> body=[
            Body("对照按每级目录中的 APFS 原名精确匹配，区分大小写和不同的字符组合。未按 Windows 别名或文件编号合并。"),
            Facts(("对照版",Describe(v.Reference)),("当前版",Describe(v.Current)),("卷 UUID",v.VolumeId.ToString("D")),
                ("有提醒的路径",$"{t.WithWarnings:N0} 条"),("复核正文",$"{v.CheckedFiles:N0} 对，其中 {v.DifferentFiles:N0} 对不同")),
            Body("字段包括类型、对象编号、长度、创建和修改时间、压缩标记、可见映射和附加数据记录。字段相同不能证明内容相同。"),
            Body("单侧列出可能来自目录缺页、改名、移动或其他变化。历史检查点中的旧数据块可能已复用。"),
            Body("复核正文只比较当前可读的文件主数据，不包括资源分支或其他附加数据。确认历史原文仍需可信的旧摘要或副本。")
        ];
        bool open=!s.Failed && s.Mount?.IsMounted!=true;
        if(await Ask("对照说明","\uE946",body,open?[("close","关闭"),("open","打开对照版…")]:[("close","关闭")])=="open")
            await ActivateReference(v,null);
        static string Describe(VersionPoint p)=>p.Label+$"  ·  卷版本 {p.VolumeXid}"+
            (p.Snapshot!=null?$"  ·  检查点 {p.Checkpoint}  ·  {p.SnapshotName}":"")+
            $"\n目录树缺口 {p.MissingBranches:N0}，缺记录 {p.MissingRecords:N0}，未连接到目录的普通文件 {p.UnreachableFiles:N0}"+
            (p.Protection is {} blocked?$"\n与较新索引或管理区重叠，已拦截 {blocked.BlockedStreams:N0} 个数据流。":"");
    }
    async Task InspectDifference()
    {
        if(OverlayOpen || Differences.Current is not {} v || Differences.Selected is not {} row || Reader is not {} s)return;
        var hash=v.Hashes(row);
        var body=new List<UIElement>();
        if(row.Warnings!=0)body.Add(Body(VersionLabels.Warnings(row.Warnings)));
        if(row.Fields!=0)body.Add(Body("变化字段包括"+VersionLabels.Fields(row.Fields)+"。"));
        if(row.Reference==null || row.Current==null)body.Add(Body("另一版没有列出这条路径。单凭这点不能认定文件已删除。"));
        if(hash!=null)body.Add(Body(hash.Same?"两边正文的 SHA-256 相符。未比较附加数据。":"两边正文的 SHA-256 不同。还需要可信的原件或旧摘要来判断原因。"));
        else if(row.CanHash)body.Add(Body("尚未核对正文。可返回列表选择「复核正文」。"));
        Describe("对照版",v.Reference,row.Reference,hash?.ReferenceSha256);
        Describe("当前版",v.Current,row.Current,hash?.CurrentSha256);
        List<(string,string)> actions=[("close","关闭")];
        if(!s.Failed && row.Reference!=null && s.Mount?.IsMounted!=true)actions.Add(("open","打开对照版…"));
        if(!s.Failed && row.Current!=null)actions.Add(("locate","定位当前项"));
        var action=await Ask(VersionLabels.Result(row.Result),"\uE8AB",body,actions.ToArray(),row.Warnings!=0 || hash?.Same==false);
        if(Reader!=s || s.Failed || closed)return;
        if(action=="open")await ActivateReference(v,row.Reference);
        else if(action=="locate" && row.Current!=null){CloseDifferences();await LocateCompared(row.Current);}

        void Describe(string side,VersionPoint point,Entry? e,string? sha)
        {
            body.Add(Caption(side+"  ·  "+point.Label));
            if(e==null){body.Add(Body("没有列出这条路径。"));return;}
            List<(string,string)> fields=[("显示路径",e.Path)];
            if(e.Renamed)fields.Add(("原名",e.OriginalName));
            fields.Add(("状态",e.Status));
            if(e.Kind==EntryKind.File)fields.Add(("大小",$"{e.Length:N0} 字节"));
            fields.Add(("对象编号",e.ObjectId==0?"未知":e.ObjectId.ToString()));
            fields.Add(("创建时间",Display.Stamp(e.CreatedUtc)));
            fields.Add(("修改时间",Display.Stamp(e.ModifiedUtc)));
            if(e.Attributes.Count!=0)fields.Add(("附加数据",$"{e.Attributes.Count:N0} 项"));
            if(sha!=null)fields.Add(("正文 SHA-256",sha));
            body.Add(Facts(fields.ToArray()));
        }
    }
    async Task ActivateReference(VersionComparison pair,Entry? focus)
    {
        if(Reader is not {Failed:false} s || s.Mount?.IsMounted==true)return;
        string note=pair.Reference.Historical?"旧检查点引用的数据块可能已被复用，请用原件或旧摘要核实内容。":
            "将打开同一卷的指定版本。";
        if(await Ask("切换到对照版","\uE81C",[
            Body(pair.Reference.Label+"   ·   "+note),Body("当前对照和核对结果会关闭。需要保留记录时请先导出报告。")],
            [("cancel","取消"),("open","打开对照版")],pair.Reference.Partial || pair.Reference.Historical)!="open")return;
        await Work("打开对照版","正在重新核对来源和卷身份。",(ct,_)=>Task.Run(()=>s.OpenReference(pair,ct),ct));
        if(Reader!=s || closed)return;
        await Replace(s);
        if(focus!=null && !s.Failed)await LocateCompared(focus);
    }
    async Task LocateCompared(Entry file)
    {
        if(file.Parent==null)return;
        await Go(file.Parent);
        var row=Listing.Items.OfType<FileRow>().FirstOrDefault(r=>r.Entry==file);
        if(row==null)return;
        Listing.SelectedItem=row;Listing.ScrollIntoView(row);Listing.Focus();
    }

    async Task CheckPair()
    {
        if(OverlayOpen || Reader is not {Failed:false} s || Differences.Current is not {} pair ||
            Differences.Selected is not {CanHash:true} row || s.Mount?.IsMounted==true)return;
        var fields=new List<UIElement>
        {
            Facts(("对照版",row.Reference!.Path+"   ·   "+Display.Size(row.Reference.Length)),
                ("当前版",row.Current!.Path+"   ·   "+Display.Size(row.Current.Length))),
            Body("分别读取两遍并比较正文 SHA-256，不含资源分支或其他扩展属性。")
        };
        if(pair.Limited)fields.Add(Body("存在历史检查点或受限记录。旧数据块可能已被复用。此处只能确认本次读到的内容。"));
        if(await Ask("复核两个版本的正文","\uE9D5",fields,[("cancel","取消"),("read","开始复核")],pair.Limited)!="read"
            || closed || Reader!=s || s.Failed)return;
        var result=await Work("复核文件正文","正在确认两个版本。",
            (ct,p)=>Task.Run(()=>s.CompareFile(pair,row,ct,p),ct));
        if(closed || Reader!=s)return;
        Differences.RefreshSelected();
        await Ask(result.Same?"两个版本的正文相同":"两个版本的正文不同",result.Same?"\uE73E":"\uE7BA",[
            Body(row.DisplayEntry.Path),Facts(("对照 SHA-256",result.ReferenceSha256),("当前 SHA-256",result.CurrentSha256)),
            Body("两版各自复读一致。结果只描述本次可读的正文，不包含附加数据。"+
                (result.Same?"":"若需判断哪一份与原件相符，请对照可信的旧摘要。"))
        ],[("close","返回对照")],!result.Same);
    }
    async Task PickVersionReport()
    {
        if(OverlayOpen || Differences.Current is not {} pair)return;
        if(await Ask("导出版本对照","\uE74E",[
            Body($"将保存全部 {pair.Diff.Totals.Count:N0} 条路径和已复核的 {pair.CheckedFiles:N0} 对正文摘要，不受显示筛选影响。"),
            Body("新建的 JSONL 报告会回读核对。报告可能含有私密名称，不包含文件正文。请选择可信的本地文件夹。")
        ],[("cancel","取消"),("save","选择文件夹")])!="save")return;
        var picker=new OpenFolderDialog{Title="另存版本对照报告",Multiselect=false,AddToRecent=false};
        if(picker.ShowDialog(this)==true)await SaveVersionReport(pair,picker.FolderName);
    }
    internal async Task<SavedReport> SaveVersionReport(VersionComparison pair,string folder)
    {
        var report=await Work("保存版本对照报告","正在检查目标位置。",(ct,p)=>Task.Run(()=>pair.Save(folder,p,ct),ct));
        await ShowSavedReport(report,"对照路径");
        return report;
    }
}
