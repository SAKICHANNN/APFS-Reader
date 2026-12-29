using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;
namespace Apfs.Desktop;

public partial class MainWindow
{
    async void ShowVolume(object sender,RoutedEventArgs e)
        =>await Protect(()=>VolumeDialog(sender!=AlertDetail?0:Current?.SpaceReview?.Consistent==false?1:SparseNotice?4:0));
    async Task VolumeDialog(int page)
    {
        while(!closed && Reader is {Active:{ },Catalog:{ }} s && !OverlayOpen)
        {
            var action=await VolumeCard(page);
            if(closed || Reader!=s || s.Failed)return;
            if(action=="check"){page=1;await ReviewAllocation(s);}
            else if(action=="image"){page=4;await ReviewImage(s);}
            else if(action=="index"){await ChooseSaveIndex(s);return;}
            else return;
        }
    }
    async Task<string?> VolumeCard(int page)
    {
        if(Reader is not {Active:{ } view,Catalog:{ } catalog} s || OverlayOpen)return null;
        var v=catalog.Volume;
        var n=catalog.Stats;
        var a=catalog.Allocations;
        var usage=catalog.VolumeSpace;
        var shared=catalog.Space;
        string Amount(long? bytes,string missing="未确认")=>bytes is long value?Display.Size(value):missing;
        var pane=new VolumePanel();
        pane.Usage(catalog);
        ShowImageInfo(s,pane);
        pane.Pages.SelectedIndex=page;
        var main=pane.Overview.Children;
        if(!s.Failed)
        {
            var saveIndex=new Button{Content="保存离线目录…",Tag="\uE74E",HorizontalAlignment=HorizontalAlignment.Left,
                Margin=new Thickness(0,0,0,10),ToolTip="记录可见目录，拔盘后也能搜索名称  Ctrl+Shift+S"};
            System.Windows.Automation.AutomationProperties.SetAcceleratorKey(saveIndex,"Ctrl+Shift+S");
            saveIndex.Click+=(_,_)=>Answer("index");
            main.Add(saveIndex);
        }
        if(s.Failed)main.Add(Body("读取已停止，以下是停读前的目录统计。"+catalog.Failure));
        if(n.LocatedBranches>0)
            main.Add(Body($"已定位 {n.LocatedBranches:N0} 个缺失分支，涉及 {n.FoldersWithGaps:N0} 个目录。详情见“诊断”。"));
        main.Add(Facts(("名称",IndexPathText.Display(v.Name)),(s.SegmentFiles.Count>1?"首段位置":"来源",IndexPathText.Display(s.Location)),("目录状态",catalog.Quality),("卷 UUID",v.Uuid.ToString("D")),
                ("检查点 / 卷",view.Selection.Checkpoint.Xid+" / "+v.Xid),
                ("快照",catalog.Snapshot is {} snap?IndexPathText.Display(snap.Name):$"未选择  ·  可选 {v.Snapshots:N0} 个"),
                ("更新时间",Display.Stamp(v.ModifiedUtc)),("卷用途",v.RoleName),
            ("区分大小写",v.CaseSensitive?"是，Windows 侧使用唯一别名":"否")));
        if(s.Device is {} physical)main.Add(Body(PhysicalDriveNotice(physical)));
        if(v.GroupId!=Guid.Empty)main.Add(Facts(("卷组 UUID",v.GroupId.ToString("D"))));
        if(catalog.IndexProtection is {} guard)
            main.Add(Facts(("跨版本保护",$"对照到卷版本 {guard.ThroughVolumeXid}"),
                ("已拦截",$"{guard.BlockedFiles:N0} 个文件、{guard.BlockedAttributes:N0} 项附加数据、{guard.BlockedCandidates:N0} 条独立线索")));
        main.Add(Body(Display.Risk(catalog)));

        var space=pane.Storage.Children;
        ShowSpaceAction(s,pane,catalog);
        if(catalog.SpaceReview is {Consistent:false} inspection)
        {
            space.Add(Facts(("容器容量",Display.Size(catalog.Capacity)),("记录空闲",Amount(shared?.FreeBytes)),
                ("按位图复算",Amount(inspection.CountedFreeBytes)),("计数不符",inspection.Complete?$"{inspection.CountMismatches:N0} 个块组":"未完成"),
                ("保留区冲突",inspection.Complete?$"{inspection.FreeReservedBlocks:N0} 个块":"未完成"),
                ("索引引用冲突",inspection.Complete?$"{inspection.FreeIndexBlocks:N0} 个块":"未完成")));
            if(inspection is {Complete:true,FreeIndexBlocks:>0})
                space.Add(Body("分配表将这次索引引用的块标为空闲。仅有这种冲突时不会拦截文件。请用可信原件或摘要核对文件内容。"));
            if(inspection.BlockedStreams>0)space.Add(Facts(("主文件",$"{inspection.BlockedFiles:N0} 项已拦截"),
                ("附加数据",$"{inspection.BlockedAttributes:N0} 项已拦截"),("独立候选",$"{inspection.BlockedCandidates:N0} 条已拦截")));
        }
        if(shared?.FreeBytes==null)
            space.Add(Facts(("容器容量",Display.Size(catalog.Capacity)),("容器共享空闲","未确认")));
        space.Add(Facts(("块大小",$"{catalog.BlockSize:N0} B"),
                ("本卷已分配",Amount(usage.AllocatedBytes)),("本卷配额",Amount(usage.QuotaBytes,usage.Consistent?"未设置":"未确认")),
                ("本卷预留",Amount(usage.ReservedBytes,usage.Consistent?"未设置":"未确认")),("盘符权限","只读，不可写入")));
        space.Add(Body(catalog.SpaceReview?.Consistent==false?"分配表未通过核对。此视图不向 Windows 报告可用空间。":
            shared?.FreeBytes!=null?
                $"空闲量来自容器检查点 {shared.Checkpoint}，由所有卷共享。"+
                (catalog.Snapshot!=null?"这里不代表快照创建时的剩余空间。":"")+
                (catalog.ExplorerFreeBytes==null?"此视图不向 Windows 报告可用空间。":""):
                (shared?.Detail??"未能确认空间记录。")+"盘符可能显示空闲为零，无法据此判断硬盘已满。"));

        var layout=pane.Layout.Children;
        layout.Add(Facts(("目录页",$"{n.TreePages:N0} 页"),("文件夹",$"{n.Folders:N0} 个"),("有路径的文件",$"{n.VisibleFiles:N0} 个"),
                ("有可读布局",$"{n.ReadableFiles:N0} 个  ·  {Display.Size(n.VisibleBytes)}"),("不可直接读取",$"{n.Unavailable:N0} 项"),
                ("无法确认路径",$"{n.UnreachableFiles:N0} 条记录")));
        layout.Add(Body("可读布局表示已找到文件的数据位置。字节数按路径相加，硬链接可能重复计算，稀疏文件按逻辑大小统计。"));
        layout.Add(Caption("文件对象与硬链接"));
        layout.Add(Facts(("可见文件对象",$"{n.DistinctVisibleFiles:N0} 个"),
            ("有多个名字",$"{n.MultiNameFiles:N0} 个对象  ·  多出 {n.AdditionalNames:N0} 条路径"),
            ("链接数不同",$"{n.DifferentLinkCounts:N0} 个对象")));
        layout.Add(Body("同一卷版本中，多个路径可能指向同一个文件对象。链接数不同不能单独说明文件丢失。"));
        layout.Add(Caption("数据块归属"));
        layout.Add(Body(a.Detail));
        layout.Add(Facts(("分配记录相符",$"{a.Matched:N0} 个数据流"),("共享或克隆",$"{a.Shared:N0} 个"),
                ("归属未核实",$"{a.Unchecked:N0} 个"),("冲突已拦截",$"{a.Conflicts:N0} 个")));
        layout.Add(Body("只统计有独立数据块的文件流和属性流，硬链接只计一次。归属相符还不能证明内容完整。"));

        var fields=pane.Diagnostic.Children;
        if(catalog.SpaceReview is {} review)
        {
            fields.Add(Caption("分配表核对"));
            fields.Add(Body(Display.SpaceResult(review)));
            fields.Add(Facts(("管理数据",Display.Size(review.MetadataBytes)),("地址表",$"{review.AddressTables:N0} 页"),
                ("块组索引",$"{review.Groups:N0} 页"),("分配位图",$"{review.Maps:N0} 页")));
        }
        if(n.LocatedBranches>0)
        {
            fields.Add(Facts(("已定位缺口",$"{n.LocatedBranches:N0} 个分支  ·  {n.FoldersWithGaps:N0} 个目录"),
                ("未定位分支",Math.Max(0,catalog.Log.Count("tree.branch")-n.LocatedBranches).ToString("N0"))));
            if(catalog.Root.MissingBranches>0)fields.Add(Body("根目录  ·  "+Display.Gap(catalog.Root)));
            fields.Add(Body("缺失分支数与缺少的文件数不同。这里只标出可以定位到同一个目录的缺口。"));
            var hints=catalog.DetachedSummary;
            if(hints.BudgetExceeded)fields.Add(Body("独立记录超过内存预算，未生成线索。"));
            else if(hints.Considered>0)
            {
                fields.Add(Caption("缺口目录中的独立记录"));
                fields.Add(Facts(("参与筛选",$"{hints.Considered:N0} 项"),("名称缺失或冲突",$"{hints.NoName+hints.Ambiguous:N0} 项"),
                    ("种类受限",$"{hints.Unsupported:N0} 项"),("区段不符或重叠",$"{hints.InvalidLayout+hints.Overlap:N0} 项"),
                    ("可与清单对照",$"{hints.Eligible:N0} 项")));
                fields.Add(Body("仅依据元数据筛选。可从“清单核对”对照可信迁移记录，原路径不会自动补入。"));
            }
        }
        if(s.Mount is {IsMounted:true} m)
        {
            var c=m.Counters;
            fields.Add(Facts(("本次盘符",m.Root),("累计读取",Display.Size(c.BytesRead)),("读取错误",c.Errors.ToString("N0"))));
            fields.Add(Body(StreamSummary(m)));
            if(c.DecodedTailBytes>0)fields.Add(Body($"顺序读取时有 {Display.Size(c.DecodedTailBytes)} 直接取自本次已展开的压缩块。"));
            if(c.LastError!=null)fields.Add(Body(c.LastError));
            if(m.Reference is {} other && m.Comparison is {} pair)
            {
                var side=other.Counters;
                fields.Add(Facts(("对照盘符",other.Root),("对照版",pair.Reference.Label),
                    ("累计读取",Display.Size(side.BytesRead)),("读取错误",side.Errors.ToString("N0"))));
                if(side.LastError!=null)fields.Add(Body(side.LastError));
                fields.Add(Body(PairDescription(pair)));
            }
        }
        if(!catalog.Log.IsEmpty)
        {
            fields.Add(Caption("诊断明细"));
            foreach(var line in catalog.Log.Notices)
                fields.Add(Body($"{line.Count:N0} 次  ·  {line.Detail}"));
        }
        else fields.Add(Body("读取目录时没有产生诊断记录。文件正文需要单独核对。"));
        var options=new List<(string,string)>{("close","关闭")};
        if(n.Unavailable>0 && !s.Failed)options.Add(("filter","查看不可读项"));
        if(n.FoldersWithGaps>(catalog.Root.MissingBranches>0?1:0) && !s.Failed)options.Add(("gaps","查看缺口目录"));
        string? answer=await Ask("卷详情","\uE946",[],options.ToArray(),catalog.NeedsAttention,pane);
        if(answer=="filter"){ClearListingState();BrowseScope.SelectedIndex=1;TypeFilter.SelectedIndex=(int)TypeFilterKind.Issues;}
        if(answer=="gaps"){ClearListingState();BrowseScope.SelectedIndex=1;TypeFilter.SelectedIndex=(int)TypeFilterKind.Gaps;}
        if(answer=="conflicts"){ClearListingState();BrowseScope.SelectedIndex=1;TypeFilter.SelectedIndex=(int)TypeFilterKind.Conflicts;}
        return answer;
    }
    internal async Task Details(Entry entry)
    {
        if(Current is not { } cat)return;
        var listing=PendingListing;
        var pane=FileMetadata(cat,entry);
        var fields=pane.Overview.Children;
        fields.Add(Facts(("显示名称",IndexPathText.Display(entry.Name)),("原始名称",IndexPathText.Original(entry.OriginalName)),
                ("卷内路径",IndexPathText.Display(entry.Path)),
                ("文件标识",entry.Kind==EntryKind.Ambiguous?"未确定":entry.ObjectId.ToString()),
                ("状态",DirectoryIndex.Label(entry.Resource==null?entry.Status:new FileRow(entry).State)),
                (entry.Resource!=null && !entry.IsFolder?"主数据":"大小",entry.IsFolder?$"{entry.Children.Count:N0} 个直接子项":
                    entry.Readable || entry.Length>0?$"{Display.Size(entry.Length)}  ·  {entry.Length:N0} 字节":"未知"),
                ("创建时间",Display.Stamp(entry.CreatedUtc)),("修改时间",Display.Stamp(entry.ModifiedUtc))));
        if(entry.MissingBranches>0)fields.Insert(0,Body(Display.Gap(entry)+"复制时只能包含当前可列出的内容。"));
        if(entry.Allocation!=null)fields.Add(Facts(("数据块归属",Display.Allocation(entry.Allocation))));
        if(entry.Renamed)fields.Add(Body("Windows 名称已转换。复制记录中会同时保留卷内原名和目标路径。"));
        if(entry.VisibleNames>1 || entry.LinkCountDiffers)
        {
            var count=entry.Inode?.LinkCount?.ToString("N0")??"未知";
            var links=new Button{Tag="\uE71B",Content=$"查看路径  ·  可见 {entry.VisibleNames:N0} 条，记录 {count} 条",
                HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,0,9)};
            links.Click+=(_,_)=>pane.Pages.SelectedIndex=2;
            fields.Add(links);
        }
        if(entry.Attributes.Count!=0)
        {
            if(FinderTags.HasAttribute(entry) && Reader?.Failed==false)fields.Insert(0,TagDetailsButton());
            var extras=new Button{Tag="\uE946",Content=$"查看扩展属性  ·  {entry.Attributes.Count:N0} 项",
                HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,0,8)};
            extras.Click+=(_,_)=>pane.Pages.SelectedIndex=3;
            fields.Add(extras);
            if(entry.Resource?.Readable==true)
            {
                bool named=Reader?.Mount is {Ready:true,ResourceStreams:true} &&
                    entry.Kind==EntryKind.File && entry.Readable && !entry.UsesCompression;
                fields.Add(Body((named?"本次挂载的资源分支可通过 AFP_Resource 读取，目标位置需支持命名流。":
                    "独立资源分支不包含在文件正文中。")+"使用「校验复制」可将它另存到「附加数据」。"));
            }
        }
        if(entry.IdentityNotice is {} notice)
            fields.Insert(0,Body(notice+(entry.Readable?" 即使两次读取的哈希相同，也要另行核对文件归属。":"")));
        if(entry.Readable)fields.Add(Body("可计算两次 SHA-256，确认当前读取结果是否一致。核实历史原件还需要可信的原始摘要。"));
        if(entry.Kind==EntryKind.SymbolicLink)fields.Add(Body("不会跟随链接到本机或其他设备。"));
        var actions=new List<(string value,string label)>{("close","关闭")};
        if(Filtering && entry.Parent!=null)actions.Add(("locate","所在目录"));
        if(entry.Readable && Reader?.Failed==false)actions.Add(("hash","计算哈希"));
        if((entry.IsFolder||entry.Readable) && Reader?.Failed==false)actions.Add(("plain","对照副本…"));
        if((entry.IsFolder||entry.Readable) && Reader?.Failed==false)actions.Add(("copy","校验复制…"));
        string? answer;
        while(true)
        {
            answer=await Ask(entry.IsFolder?"文件夹详情":"文件详情",entry.IsFolder?"\uE8B7":"\uE7C3",[],actions.ToArray(),
                entry.Problem!=null||entry.MissingBranches>0||entry.LinkCountDiffers||entry.IdentityNotice!=null,pane);
            if(closed || Current!=cat || Reader?.Failed!=false)return;
            if(answer!="tags")break;
            await Protect(()=>ShowFinderTags(cat,entry));
            if(closed || Current!=cat || Reader?.Failed!=false || OverlayOpen)return;
        }
        if(answer=="locate")
        {
            if(PendingListing==listing)await LocateSearchResult(entry);
        }
        else if(answer=="path")
        {
            var target=pane.Selected;
            if(PendingListing!=listing || target?.Parent==null || cat.Find(target.Path)!=target)return;
            await Go(target.Parent,highlight:target);
        }
        else if(answer=="hash")await HashItem(cat,entry);
        else if(answer=="plain")await Protect(()=>ChooseLocal(entry));
        else if(answer=="copy")await CopyEntries([entry]);
    }

    async void CheckFile(object sender,RoutedEventArgs e)
    {
        if(Selected is [var row] && row.Entry.Readable && Current!=null && Reader?.Failed==false)await HashItem(Current,row.Entry);
        else Toast("请选择一个可读取的文件。");
    }
    async Task HashItem(Catalog cat,Entry entry)
    {
        await Protect(async ()=>
        {
            MacAttribute? attr=null;
            if(entry.Resource is {Readable:true} fork)
            {
                string? part=await Ask("选择要核对的数据","\uE9D5",
                    [Body(IndexPathText.Display(entry.Name)),Facts(("主数据",Display.Size(entry.Length)),("资源分支",Display.Size(fork.Length)))],
                    [("cancel","取消"),("fork","资源分支"),("file","主数据")]);
                if(part=="fork")attr=fork;
                else if(part!="file")return;
            }
            string label=IndexPathText.Display(entry.Name)+(attr!=null?"  ·  资源分支":entry.Resource!=null?"  ·  主数据":"");
            long length=attr?.Length??entry.Length;
            var hashes=await Work("计算 SHA-256",label,(ct,p)=>Task.Run(()=>
            {
                string ReadOnce(int i)
                {
                    long last=-1000;
                    return cat.ComputeHash(entry,ct,n=>
                    {
                        long ms=Environment.TickCount64;
                        if(n!=length && ms-last<100)return;
                        last=ms;
                        p.Report(ScanProgress.Fraction($"第 {i} 次读取  ·  {label}",(i-1)*0.5+0.5*n/Math.Max(1,length)));
                    },attr);
                }
                return (First:ReadOnce(1),Second:ReadOnce(2));
            },ct));
            if(cat.ConfirmReads(hashes.First,hashes.Second))await ShowStableDigest(label,hashes.First,entry.IdentityNotice);
            else await Ask("两次读取不一致","\uE7BA",
                [Body(label),Facts(("第一次",hashes.First),("第二次",hashes.Second)),
                 Body("同一文件两次读取的字节不同。请暂停复制并保留所有现有副本。")],[("close","关闭")],true);
        });
    }

    async void CopySelection(object sender,RoutedEventArgs e)
    {
        if(!CopyButton.IsEnabled||OverlayOpen){Toast("请选择可读取的文件或文件夹。");return;}
        await CopyEntries(Selected.Select(row=>row.Entry).ToArray());
    }
    async void CompareSelection(object sender,RoutedEventArgs e)
    {
        if(!CopyButton.IsEnabled||OverlayOpen){Toast("请选择可读取的文件或文件夹。");return;}
        await CopyEntries(Selected.Select(row=>row.Entry).ToArray(),true);
    }
    async Task CopyEntries(IReadOnlyList<Entry> entries,bool compare=false)
    {
        if(Reader is not {Catalog:{ } cat} s)return;
        await Protect(async ()=>
        {
            var plan=await Work("准备复制","统计文件、目录与所需空间。",
                (ct,_)=>Task.Run(()=>s.Plan(entries,ct),ct));
            if(plan.Files==0 && plan.Folders==0 && plan.ExtraCount==0 && plan.OptionalAttributes==0)
            {
                await Ask("没有可复制的内容","\uE946",[Body("路径冲突、目录项缺失、特殊设备和符号链接不会被导出。")]);
                return;
            }
            bool warn=cat.NeedsAttention || plan.Unavailable>0 || plan.IdentityWarnings>0;
            if(warn || plan.OptionalAttributes>0 || plan.ResourceForks>0)
            {
                var fields=new List<UIElement>{
                    Facts(("可复制文件",$"{plan.Files:N0} 个"),("默认复制量",Display.Size(plan.Bytes)),
                        ("资源分支",$"{plan.ResourceForks:N0} 项"),("将跳过",$"{plan.Unavailable:N0} 项"))};
                if(plan.IdentityWarnings>0)
                    fields.Add(Body($"默认范围有 {plan.IdentityWarnings:N0} 项正文或附加数据需核对名称与归属。复制记录会保留相应提示。"));
                if(warn)fields.Add(Body(Display.Risk(cat)));
                if(plan.ResourceForks>0)fields.Add(Body("独立资源分支将一同核对，单独保存在「附加数据」中。"));
                var optional=new CheckBox{Content=$"另存其余 {plan.OptionalAttributes:N0} 项 Mac 扩展属性",
                    Foreground=Brush("#253E5D"),Margin=new Thickness(0,8,0,7),VerticalContentAlignment=VerticalAlignment.Center};
                if(plan.OptionalAttributes>0)
                {
                    fields.Add(optional);
                    fields.Add(Body("每项属性会生成一个小文件，可能含个人信息。复制时间和空间开销会增加。"));
                }
                string? a=await Ask("检查复制范围",warn?"\uE7BA":"\uE8C8",fields,
                    [("cancel","取消"),("choose",compare?"选择旧批次":"选择目标文件夹")],warn);
                if(a!="choose")return;
                if(optional.IsChecked==true)plan=await Work("准备复制","正在统计扩展属性。",
                    (ct,_)=>Task.Run(()=>s.Plan(entries,ct,true),ct));
            }
            if(compare)
            {
                if(PickBatch() is not string folder)return;
                var remaining=await CompareBatch(plan,folder);
                if(remaining==null)return;
                plan=remaining;
            }
            var picker=new OpenFolderDialog{Title=$"选择本地目标文件夹  ·  {plan.Files:N0} 个文件  ·  {Display.Size(plan.Bytes)}",
                Multiselect=false};
            if(picker.ShowDialog(this)!=true)return;
            await ExecuteCopy(plan,picker.FolderName);
        });
    }
    internal async Task<CopyResult> ExecuteCopy(CopyPlan plan,string destination)
    {
        var panel=new TransferPanel(plan);
        var progress=panel.Feed;
        var result=await Work("校验复制","",(ct,_)=>Task.Run(()=>
            VerifiedCopy.Run(plan,destination,progress,ct,plan.Catalog.NeedsAttention),ct),transfer:panel);
        lastCopy=result;
        var info=new List<UIElement>{
            Facts(("文件",$"{result.VerifiedFiles:N0} 个通过核对"),("附加数据",$"{result.VerifiedAttributes:N0} 项通过核对"),
                ("写入大小",Display.Size(result.VerifiedBytes)),
                ("跳过 / 失败",$"{result.Skipped:N0} / {result.Failed:N0}"),
                ("目标文件夹",result.Folder),("核对记录",Path.GetFileName(result.Manifest)))};
        if(plan.FromLocalReview)info.Insert(0,Body("这是从 APFS 另存的新批次。原本地副本未被替换，核对结果仍指向旧位置。"));
        if(result.Comparison is { } prior)
        {
            info.Add(Body($"另有 {prior.AlreadyMatched:N0} 项已与旧副本一致，未重复导出。本次只核对补拷内容，请保留新批次和原来的 {prior.Batches.Count} 个批次。"));
            if(prior.Warnings>0)info.Add(Body($"核对旧批次时另有 {prior.Warnings:N0} 条异常或差异。请保留所有版本。"));
            AddBatchHistory(info,prior);
            if(result.PreviousDifferences>0)info.Add(Body($"其中 {result.PreviousDifferences:N0} 项与各自留存的一个旧摘要不符。每项至多保留一个旧摘要，无法据此判断哪个版本正确。"));
        }
        if(result.IdentityWarnings>0)info.Add(Body($"其中 {result.IdentityWarnings:N0} 项内容核对通过，名称或归属仍有疑问。请查看核对记录。"));
        if(result.Comparison is {PriorIdentityWarnings:>0} review)
            info.Add(Body($"所用旧批次的全部记录中有 {review.PriorIdentityWarnings:N0} 项名称或归属提示。请保留旧记录。"));
        if(result.Error!=null)info.Add(Body(result.Error));
        if(result.Cancelled)info.Add(Body("已停止。先前通过核对的副本及本次记录均已保留。"));
        info.Add(Body("已通过项目的两次来源读取与副本回读均相符。核实历史原件还需要可信的旧摘要。"));
        if(plan.ExtraCount!=0)info.Add(Body("「附加数据」按文件标识保存。核对记录包含路径与属性名，未还原 Mac 权限或扩展属性。"));
        if(plan.Catalog.NeedsAttention)info.Add(Body(Display.Risk(plan.Catalog,includeMethod:false)));
        info.Add(Caption("核对记录的 SHA-256"));
        info.Add(ValueBox(result.ManifestSha256));
        info.Add(Body("建议单独保存此摘要，日后可在「复核副本」中验证记录本身。"));
        bool history=result.PreviousDifferences>0 || result.Comparison is {Warnings:>0};
        var title=result.Complete?history?"已补拷，仍有历史差异":result.Comparison==null?
            "所选文件已复制并核对":"本次补拷已核对":result.Cancelled?"已取消复制":"部分文件未完成";
        bool names=result.IdentityWarnings>0 || result.Comparison is {CheckNames:true};
        if(names && result.Complete && !history)title="内容已核对，请复查名称与归属";
        bool earlier=result.Comparison?.HistoryNeedsReview==true;
        if(earlier && !history && !names && result.Complete)title="本批已核对，旧记录需复查";
        bool warning=!result.Complete || history || earlier || names;
        var answer=await Ask(title,warning?"\uE7BA":"\uE73E",info,
            [("close","关闭"),("digest","复制记录摘要"),("open","打开目标文件夹")],warning);
        if(answer=="open")OpenFolder(result.Folder);
        if(answer=="digest"){Clipboard.SetText(result.ManifestSha256);Toast("已复制核对记录的 SHA-256。");}
        return result;
    }
    async void ShowHelp(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        var copyright=Body("WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos");
        var address="https://github.com/winfsp/winfsp";
        var link=new Hyperlink(new Run(address)){NavigateUri=new Uri(address)};
        link.RequestNavigate+=(_,ev)=>
        {
            try{Process.Start(new ProcessStartInfo(address){UseShellExecute=true})?.Dispose();}
            catch(Exception ex){Toast(Display.Error(ex));}
            ev.Handled=true;
        };
        copyright.Inlines.Add(new LineBreak());copyright.Inlines.Add(link);
        var help=new HelpPanel(copyright);
        var choice=await Ask(BrowserText.Help,"\uE897",[],
            [("check",BrowserText.CheckApp),("close",BrowserText.Close)],panel:help);
        if(choice=="check")await Protect(Diagnose);
    }
}
