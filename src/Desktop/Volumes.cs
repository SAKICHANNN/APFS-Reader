using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Apfs.Core;
using Apfs.Device;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
using ReaderView=Apfs.Reader.View;
namespace Apfs.Desktop;

public partial class MainWindow
{
    Task<Partition?> PickPartition(Session s)=>Pick("选择 APFS 分区","仅列出分区标识和范围通过核对的 APFS 分区。",s.Layout,
        p=>$"{p.Label}   ·   {Display.Size(p.Length)}   ·   偏移 {p.Start:N0}",s.Active?.Partition);
    Task<ReaderView> Preview(Session s,Partition p,ulong? xid)=>Work("检查 APFS 容器","正在核对检查点与对象映射。",
        (ct,progress)=>Task.Run(()=>s.Preview(p,xid,ct,progress),ct));

    sealed record VolumeOption(int Number,VolumeHeader Volume)
    {
        public string Name=>DirectoryIndex.Label(Volume.Name);
        public override string ToString()=>$"{Number}  ·  {(Volume.Unsupported==null?"":"不可打开  ·  ")}{Name}  ·  {Volume.RoleName}  ·  ID {Volume.Id}";
        public string Search=>$"{this}  {Volume.Uuid:D}  版本 {Volume.Xid}  {Display.Stamp(Volume.ModifiedUtc)}  {Volume.FileCount:N0} 个文件";
    }
    Border VolumeFacts(VolumeOption row)
    {
        var v=row.Volume;
        return Facts(("卷名",row.Name),("卷 UUID",v.Uuid.ToString("D")),("卷对象 ID",v.Id.ToString()),
            ("更新时间",Display.Stamp(v.ModifiedUtc)),("卷版本",$"{v.Xid}  ·  {v.RoleName}  ·  {v.FileCount:N0} 个文件"));
    }
    async Task<VolumeOption?> PickVolumeRow(VolumeOption[] rows,ulong checkpoint)
    {
        var choices=new ComboBox{Margin=new Thickness(0,7,0,5)};
        AutomationProperties.SetName(choices,"选择 APFS 卷");
        var details=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Stretch};
        choices.SelectionChanged+=(_,_)=>details.Content=choices.SelectedItem is VolumeOption row?VolumeFacts(row):null;
        var fields=new List<UIElement>{Body($"检查点 {checkpoint} 有 {rows.Length} 个卷。遇到同名卷，请核对卷 UUID 和更新时间。")};
        TextBox? filter=null;
        if(rows.Length>16)
        {
            filter=new TextBox{MaxLength=200};
            AutomationProperties.SetName(filter,"筛选可选项");
            fields.Add(Caption("按卷名、UUID、版本号或日期筛选"));
            fields.Add(new Border{Style=(Style)FindResource("InputShell"),Child=filter});
        }
        var count=Body("");
        fields.Add(choices);
        if(filter!=null)fields.Add(count);
        fields.Add(details);
        var answer=Ask("选择 APFS 卷","\uE81C",fields,[("cancel","取消"),("ok","继续")]);
        var accept=(Button)ModalButtons.Children[1];
        void UpdateChoices()
        {
            string query=filter?.Text.Trim()??"";
            var found=query.Length==0?rows:rows.Where(x=>x.Search.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
            var prior=choices.SelectedItem as VolumeOption;
            choices.IsDropDownOpen=false;
            choices.ItemsSource=found;
            choices.SelectedItem=prior!=null && found.Contains(prior)?prior:
                found.FirstOrDefault(x=>x.Volume.Unsupported==null)??found.FirstOrDefault();
            choices.IsEnabled=accept.IsEnabled=found.Length>0;
            count.Text=found.Length==0?"没有匹配项，请修改筛选条件。":$"匹配 {found.Length:N0} 项，共 {rows.Length:N0} 项";
        }
        UpdateChoices();
        if(filter!=null)
        {
            filter.TextChanged+=(_,_)=>UpdateChoices();
            filter.KeyDown+=(_,e)=>
            {
                if(e.Key!=Key.Down || !choices.IsEnabled)return;
                choices.Focus();choices.IsDropDownOpen=true;e.Handled=true;
            };
            filter.Focus();
        }
        return await answer=="ok"?choices.SelectedItem as VolumeOption:null;
    }
    internal async Task<VolumeHeader?> PickVolume(Session s,IReadOnlyList<VolumeHeader> volumes,ulong checkpoint)
    {
        void CheckSource()
        {
            if(s.Failed)throw new IOException(s.InterruptionReason??"来源已停止读取，请重新打开。");
        }
        var rows=volumes.Select((v,i)=>new VolumeOption(i+1,v)).ToArray();
        while(!closed && rows.Length!=0)
        {
            CheckSource();
            var row=rows.Length==1?rows[0]:await PickVolumeRow(rows,checkpoint);
            if(row==null || closed)return null;
            CheckSource();
            if(row.Volume.Unsupported is not {} reason)return row.Volume;
            if(await Ask("暂时无法读取此卷","\uE72E",[VolumeFacts(row),Body(reason),
                Body("没有修改任何磁盘设置，也不会请求卷密码。")],
                rows.Length==1?null:[("cancel","取消"),("back","返回选卷")])!="back")return null;
        }
        return null;
    }
    async Task ChooseVolume(Session s,ReaderView view,bool prompt)
    {
        var select=view.Selection;
        if(select.Volumes.Count==0)
        {
            await Ask("没有可打开的卷","\uE946",[Body(string.Join("\n",select.Log.Notices.Select(n=>n.Detail)
                .DefaultIfEmpty("容器中没有可列出的 APFS 卷。")))]);
            return;
        }
        var volume=await PickVolume(s,select.Volumes,select.Checkpoint.Xid);
        if(volume==null)return;
        Snapshot? snap=null;
        if(prompt && volume.Snapshots>0)
        {
            string? action=await Ask("选择卷状态","\uE81C",
                [Body($"{volume.Name}  ·  卷版本 {volume.Xid}"),Body($"此卷保留了 {volume.Snapshots:N0} 个 APFS 快照。")],
                [("cancel","取消"),("snap","查看快照"),("live","打开这一版")]);
            if(action=="snap")
            {
                var choices=await Work("读取 APFS 快照","核对快照名称与版本号。",
                    (ct,_)=>Task.Run(()=>select.GetSnapshots(volume,ct),ct));
                snap=await Pick("选择卷快照","以下为保存在此卷中的具名快照，按版本从新到旧排列。",choices,
                    v=>$"{v.Name}    ·    {Display.Stamp(v.CreatedUtc)}    ·    {v.Xid}",next:"读取快照");
                if(snap==null)return;
            }
            else if(action!="live")return;
        }
        if(select.Historical)
        {
            string text=select.Log.Notices.FirstOrDefault(n=>n.Code=="checkpoint.fallback")?.Detail??
                $"你将查看检查点 {select.Checkpoint.Xid}。";
            if(await Ask("这是历史检查点","\uE7BA",[Body(text),Body("旧文件指向的数据块可能已被复用。请用另一份副本或旧哈希确认文件内容。")],
                [("cancel","取消"),("open","浏览历史目录")],true)!="open")return;
        }
        try
        {
            await Work("建立只读目录",volume.Name+"   ·   仅检查目录和文件区段，尚未校验全部内容。",
                (ct,progress)=>Task.Run(()=>s.Read(view,volume,snap,ct,progress),ct));
            await Replace(s);
        }
        catch(InvalidDataException ex)when(view.Container.Checkpoints.Count>1 && !prompt)
        {
            if(await Ask("目录未通过检查","\uE7BA",[Body(ex.Message),Body("可以检查其他历史版本。旧检查点的文件内容可能已经变化。")],
                [("cancel","取消"),("other","查看其他版本")],true)=="other")
                await PickCheckpoint(s,view);
        }
    }
    async Task PickCheckpoint(Session s,ReaderView view)
    {
        var list=view.Container.Checkpoints;
        var cp=list.Count>1?await Pick("选择容器检查点","容器检查点记录索引版本。历史检查点中的数据块未必仍由原文件占用。卷中如有 APFS 快照，下一步可单独选择。",list,
            item=>$"版本 {item.Xid}    ·    {item.VolumeIds.Count} 个卷    ·    "+
                (ReferenceEquals(item,view.Container.Latest)?"最新候选":"历史检查点"),view.Selection.Checkpoint):list.FirstOrDefault();
        if(cp==null)return;
        var next=ReferenceEquals(cp,view.Selection.Checkpoint)?view:await Preview(s,view.Partition,cp.Xid);
        await ChooseVolume(s,next,true);
    }
    async void ChooseVersion(object sender,RoutedEventArgs e)
    {
        if(Reader is not {Active:{ } view} s || OverlayOpen)return;
        if(s.Mount?.IsMounted==true){Toast("请先卸载当前盘符，再切换版本。");return;}
        await Protect(async ()=>
        {
            if(s.Layout.Count>1)
            {
                var p=await PickPartition(s);
                if(p==null)return;
                if(!ReferenceEquals(p,view.Partition))view=await Preview(s,p,null);
            }
            if(ReferenceEquals(view,s.Active) && view.Container.Checkpoints.Count==1 &&
                view.Selection.Volumes.Count==1 && view.Selection.Volumes[0].Snapshots==0)
            {
                await Ask("卷与版本","\uE81C",[Body("此分区只有一个可识别的检查点，且没有保存其他 APFS 卷快照。"),
                    Facts(("卷名",view.Selection.Volumes[0].Name),("检查点",view.Selection.Checkpoint.Xid.ToString()),
                    ("卷版本",view.Selection.Volumes[0].Xid.ToString()))]);
                return;
            }
            await PickCheckpoint(s,view);
        });
    }

    void RefreshLetters()
    {
        string? old=LetterChoice.SelectedItem as string;
        var names=DriveLetters.Choices().Select(c=>c+":").ToArray();
        LetterChoice.ItemsSource=names;
        LetterChoice.SelectedIndex=names.Length==0?-1:Math.Max(0,Array.IndexOf(names,old));
        if(Current!=null)AttachButton.IsEnabled=Reader?.Failed==false && MountRuntime.Version!=null && names.Length>0;
        AttachButton.ToolTip=names.Length==0?"没有可用盘符":MountRuntime.Version==null?
            "未安装 WinFsp。仍可在此窗口浏览并复制。":"把整个卷挂载为只读盘。直接挂载只显示正文，可从旁边的选项启用独立资源分支。";
    }
    void LetterRefresh(object? sender,EventArgs e)=>RefreshLetters();
    void UpdateMount()
    {
        if(Reader is not {Catalog:{ } c} s)return;
        var m=s.Mount;
        bool mounted=m?.IsMounted==true;
        bool dual=mounted && m?.Reference!=null;
        bool disconnected=s.Failed;
        LocationTools.IsEnabled=TypeFilter.IsEnabled=LetterChoice.IsEnabled=!disconnected;
        MountPanel.Visibility=VisibleIf(!mounted);
        MountedPanel.Visibility=VisibleIf(mounted);
        if(!mounted)RefreshLetters();
        ExplorerButton.IsEnabled=!disconnected && m?.Ready==true;
        UpdateExplorerCaption();
        ReviewButton.IsEnabled=!disconnected || Review.Current?.Catalog==c;
        UpdateLocalButton();
        UpdateDifferences(s,c,disconnected,mounted);
        VersionButton.IsEnabled=!mounted && !disconnected;
        VersionButton.Visibility=VisibleIf(!mounted);
        MountStatusButton.Visibility=VisibleIf(mounted);
        MountStatusButton.IsEnabled=mounted && !disconnected && m?.Ready==true;
        AlertClose.Visibility=VisibleIf(disconnected);
        VersionButton.ToolTip=mounted?"请先卸载以切换卷或版本":"查看其他卷、检查点和快照";
        QualityPill.Visibility=VisibleIf(mounted || c.NeedsAttention || c.Snapshot!=null || disconnected);
        var tag=disconnected?"已停读":dual?m!.Letter+": / "+m.Reference!.Letter+":  ·  只读":mounted?m!.Letter+":  ·  只读":c.Quality;
        QualityText.Text=tag;
        bool attention=disconnected || c.NeedsAttention || m?.Comparison?.Limited==true;
        QualityText.Foreground=Brush(attention?"#945113":"#047861");
        QualityPill.Background=Brush(attention?"#FFF0DA":"#DCF5EB");
        QualityPill.ToolTip=dual?$"当前 {m!.Letter}:   {m.Comparison!.Current.Label}\n对照 {m.Reference!.Letter}:   {m.Comparison.Reference.Label}":null;
        string origin=SourceKind(s);
        ActiveDetail.Text=disconnected?"读取已停止":mounted?
            origin+"  ·  "+(dual?$"{m!.Letter}: / {m.Reference!.Letter}:":m!.Letter+":"):c.Snapshot!=null?"APFS 卷快照":origin;
        ActiveDetail.ToolTip=origin+"\n"+s.Location;
        UpdateWarning(c,disconnected);
        SelectionChanged(this,null!);
    }
    bool SparseNotice=>Reader is {Failed:false,SparseInfo:{Directory:true,ZeroBytes:>0},Catalog:{NeedsAttention:false}} &&
        Reader.Mount?.Comparison?.Limited!=true;
    void UpdateWarning(Catalog c,bool disconnected)
    {
        if(SparseNotice && !disconnected)
        {
            Alert.Visibility=Visibility.Visible;
            AlertText.Text="稀疏包含填零区段，建议与原始镜像的摘要核对。";
            AlertText.ToolTip="填零可能来自原本的空白，也可能来自打开前已丢失的分片。";
            return;
        }
        if(!disconnected && !c.NeedsAttention && Reader?.Mount is {Comparison:{Limited:true} pair,Reference:{} other} m)
        {
            Alert.Visibility=Visibility.Visible;
            AlertText.Text=$"当前 {m.Letter}:   对照 {other.Letter}:   "+PairDescription(pair);
            AlertText.ToolTip=AlertText.Text;
            return;
        }
        Alert.Visibility=VisibleIf(c.NeedsAttention||c.Stats.PathsToReview>0||disconnected);
        string reason=Reader?.InterruptionReason??c.Failure??"来源已断开。";
        AlertText.ToolTip=disconnected?reason:null;
        AlertText.Text=disconnected?(reason.Length>88 || reason.Contains('\n') || reason.Contains('\r')?
            "读取已停止。请查看卷详情了解原因。":reason.Contains("停止读取")?reason:"读取已停止。"+reason):
            c.IndexProtection is {} guard?$"跨版本区段重叠，已拦截 {guard.BlockedStreams:N0} 个数据流。请查看卷详情。":
            c.SpaceReview is {Complete:true,FreeIndexBlocks:>0} index?
                $"索引引用的 {index.FreeIndexBlocks:N0} 个块标为空闲。"+(index.BlockedStreams>0?$"另有 {index.BlockedStreams:N0} 个数据流已拦截。":"")+"请查看卷详情。":
            c.SpaceReview is {Consistent:false} check?(check.BlockedStreams>0?
                $"分配位图存在冲突，已拦截 {check.BlockedStreams:N0} 个数据流。请查看卷详情。":
                "分配表未通过核对。请查看卷详情。"):
            !Whole && here is {MissingBranches:>0} folder?(c.Historical?"历史目录，区段可能已复用。":"")+Display.Gap(folder):
            c.Historical?"历史检查点的区段可能已被复用。请核对原始文件哈希。":
            c.Stats.LocatedBranches>0?$"已定位 {c.Stats.FoldersWithGaps:N0} 个有缺口的目录。未标出的目录也可能不完整。":
            c.Stats.PathsToReview>0?
                Display.IdentitySummary(c.Stats)+"请在整卷筛选「名称与归属」。":
            $"索引不完整，可能缺少文件。本卷有 {c.Stats.Unavailable:N0} 项不可直接读取。";
    }
    void OpenDrives(object sender,RoutedEventArgs e)
    {
        if(closed || closing || OverlayOpen)return;
        try
        {
            DriveChoice? choice=null;
            if(Reader is {Catalog:not null,Failed:false} s && ActiveGroup.IsVisible && !HomePage.IsVisible)
                choice=DriveCenter.Capture(s);
            else if(HomePage.IsVisible && !refreshing && selectedDevice is {} device && !device.Ambiguous(devices) &&
                device.HasHardwareToken)
                choice=DriveCenter.Physical(device);
            ManageDrives(choice,null,false);
        }
        catch(Exception ex){Toast(Display.Error(ex));}
    }
    void ManageDrives(DriveChoice? choice,char? prefer,bool resources)
    {
        if(ManagedDrives!=null){ManagedDrives(choice,prefer,resources);return;}
        var center=new DriveCenter(choice,prefer,resources){Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        center.ShowDialog();
        if(Reader!=null && !closed)UpdateMount();
    }
    async void Attach(object sender,RoutedEventArgs e)
    {
        if(Reader is not {Catalog:{ } cat,Failed:false,Mount:null} s ||
            LetterChoice.SelectedItem is not string letter || OverlayOpen)return;
        bool choose=sender==MountOptions;
        await Protect(async ()=>
        {
            bool acknowledge=cat.NeedsAttention || cat.Stats.PathsToReview>0,resources=false;
            if(choose)
            {
                var enable=ResourceOption(false);
                var fields=new List<UIElement>{Facts(("打开为",letter+@"\  ·  只读"),("来源",SourceKind(s)),
                    ("卷与版本",$"{cat.Volume.Name}  ·  {cat.Volume.Xid}"))};
                if(acknowledge)fields.Add(Body(Display.Risk(cat)));
                fields.Add(enable);
                fields.Add(Body(ForkNote));
                fields.Add(Body("后台挂载可在关闭窗口后继续使用。普通只读挂载随当前窗口卸载。"));
                string? answer=await Ask("只读挂载选项",acknowledge?"\uE7BA":"\uE713",fields,
                    [("cancel","取消"),("background","后台挂载…"),("mount","只读挂载")],acknowledge);
                if(answer=="background")
                {
                    if(!closed && Reader==s && s.Catalog==cat && !s.Failed)
                        ManageDrives(DriveCenter.Capture(s),letter[0],enable.IsChecked==true);
                    return;
                }
                if(answer!="mount")return;
                resources=enable.IsChecked==true;
            }
            else if(acknowledge && await Ask("确认挂载受限目录","\uE7BA",[Body(Display.Risk(cat))],
                [("cancel","取消"),("open","只读挂载")],true)!="open")return;
            if(closed || Reader!=s || s.Catalog!=cat || s.Failed || s.Mount!=null)return;
            try
            {
                var m=await Work("正在挂载 "+letter,"将检查盘符占用、读取权限及 Windows 只读卷属性。",
                    (_,_)=>Task.Run(()=>s.Attach(letter[0],acknowledge,resources)),false);
                if(Reader==s && s.Mount==m && m.Ready)Toast($"已只读挂载 {m.Root}"+(resources?"   独立资源分支已启用":""));
            }
            finally{UpdateMount();}
        });
    }
    async void OpenExplorer(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || Reader?.Mount is not {Ready:true} m)return;
        await Protect(async ()=>
        {
            if(m.Reference!=null){await ManagePair(m);return;}
            await Task.Run(m.Check);
            if(Reader?.Mount!=m || !m.Ready)return;
            OpenFolder(m.Root);
        });
    }
    void UpdateExplorerCaption()
    {
        var group=Reader?.Mount;
        ExplorerButton.Content=group?.Reference!=null?"管理双盘…":group!=null?
            (layoutBand?.Narrow==true?"打开 "+group.Root:"打开 "+group.Root+" 根目录"):"打开盘符";
        ExplorerButton.ToolTip=group?.Reference!=null?"管理并排挂载的两个只读盘":
            "用资源管理器打开盘符根目录。直接复制不会生成本程序的核对记录。";
    }
    internal static void OpenFolder(string path)
    {
        // Always launch the OS Explorer binary. No file or URI from APFS is executable here.
        string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
        var options=new ProcessStartInfo(explorer){UseShellExecute=false,WorkingDirectory=AppContext.BaseDirectory};
        options.ArgumentList.Add(path);
        Process.Start(options)?.Dispose();
    }
    static string StopAdvice(MountedVolumes group)=>group.Reference==null?
        "请先结束资源管理器中正在进行的复制，并关闭使用此盘的文件。":
        "两个只读盘符会一起卸载。请先结束资源管理器中的复制，并关闭两边正在使用的文件。";
    async Task<bool> ConfirmUnmount()=>Reader?.Mount is not {} group ||
        await UnmountDecision(group,false)=="unmount" && Reader?.Mount==group;
    async Task UnmountAsync()
    {
        CancelReveal();
        var approval=acceptedStop;
        acceptedStop=null;
        if(Reader is not {Mount:{} group} s)return;
        if(approval is not {} prior || prior.Owner!=group.Counters)
            throw new InvalidOperationException("挂载状态已经改变，请重新确认卸载。");
        var before=StopSnapshot.Capture(group);
        try
        {
            await Work("正在卸载","等待挂载端结束读取。",async (_,_)=>{await Task.Run(s.Unmount);return true;},false);
        }
        catch(Exception error)
        {
            var last=StopSnapshot.Capture(group);
            if(!last.HasIncidents)throw;
            throw new IOException(Display.Error(error)+"\n"+last.IncidentSummary()+"\n"+StopCountNote,error);
        }
        var final=StopSnapshot.Capture(group);
        UpdateMount();
        if(!closed && Reader==s)await ShowUnmountResult(prior.Shown,before,final,!s.Failed);
    }
    async void DetachDrive(object sender,RoutedEventArgs e)
    {
        if(Reader?.Mount is not {IsMounted:true} drive || OverlayOpen)return;
        await Protect(()=>AskToDetach(drive));
    }
    async Task AskToDetach(MountedVolumes drive)
    {
        if(Reader is not {} session || session.Mount!=drive)return;
        if(session.Device==null)
        {
            if(await ConfirmUnmount() && Reader?.Mount==drive)await UnmountAsync();
            return;
        }
        var answer=await UnmountDecision(drive,true);
        if(answer is not ("keep" or "close") || Reader?.Mount!=drive)return;
        await UnmountAsync();
        if(answer=="close" && Reader==session)
        {
            await ReleaseWithNotice();
        }
    }
}
