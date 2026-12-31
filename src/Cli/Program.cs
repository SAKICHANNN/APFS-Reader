using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Apfs.Core;
using Apfs.Device;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static readonly JsonSerializerOptions Json=new()
    {Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    static readonly CancellationTokenSource Stop=new();
    static Options opt=null!;
    static CancellationToken Token=>Stop.Token;
    static string Safe(string value)
    {
        if(opt?.Command=="tags")return DirectoryIndex.Label(value);
        var b=new StringBuilder(value.Length);
        foreach(var c in value)b.Append(char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'?'�':c);
        return b.ToString();
    }
    static void Emit(object item,string line)=>Console.WriteLine(opt.Json?JsonSerializer.Serialize(item,Json):Safe(line));
    const string EarlierHistory="更早批次有待复查的记录，本轮计数不包含这些历史提示。";
    static string EarlierDigests(int differences)=>differences==0?"":
        $"另存内容中有 {differences:N0} 项与留存的旧摘要不同。每行最多留存一个旧摘要，未统计其他候选。";
    static string NameRisk(int current,int prior)=>
        (current>0?$"有 {current} 项正文或附加数据的名称与归属待核对。":"")+
        (prior>0?$"旧批次全记录中另有 {prior} 项名称或归属提示。":"");
    static void Status(string text){if(!opt.Quiet)Console.Error.WriteLine(Safe(text));}
    public static async Task<int> Main(string[] args)
    {
        if(DriveController.IsWorker(args))return await DriveController.RunWorkerAsync(args);
        MountRuntime.UseEnglishLabels(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName!="zh");
        Console.OutputEncoding=new UTF8Encoding(false);
        if(CommandHelp.TryRun(args) is int helpResult)return helpResult;
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;Stop.Cancel();};
        var exit=new HelperExitCli(message=>Console.Error.WriteLine(Safe(message)));
        var indexDevice=new IndexDeviceCommand();
        int code=1;
        try{code=await RunAsync(args,exit,indexDevice);}
        finally{code=await exit.FinishAsync(code);}
        return indexDevice.Finish(code,Token);
    }
    static async Task<int> RunAsync(string[] args,HelperExitCli exit,IndexDeviceCommand indexDevice)
    {
        try
        {
            opt=new(args);
            if(opt.Command is "create-image" or "save-image")return ImageCommand();
            if(opt.Command is "attach" or "drives" or "detach" or "new-drive" or "edit-drive" or "resume-drive" or "continue-drive")
                return await DriveCommand();
            if(opt.Command=="workspace-recover")return RecoverWorkspace();
            if(opt.Command=="recover-device")return await RecoverDevice();
            if(opt.Command=="browse")return BrowseIndex();
            if(opt.Command=="coverage")return CheckCoverage();
            if(opt.Command=="check")
            {
                var check=Session.SelfTest(Token);
                Emit(new {type="check",result=check},$"示例原文相符 {check.Files:N0} 个文件。解码通过 {check.Decoders.Count(t=>t.Passed)} / {check.Decoders.Count}。"+
                    "读取助手 "+(check.BridgeError??"匹配")+"。WinFsp "+(check.WinFsp??"未安装")+"。");
                if(!opt.Json)foreach(var item in check.Decoders.Where(t=>!t.Passed))
                    Console.WriteLine(Safe(item.Name+"   "+item.Problem));
                return !check.Passed?4:check.WinFsp==null?3:0;
            }
            if(opt.Command=="list")
            {
                var inventory=Discovery.Inspect(Token);
                var list=inventory.Targets;
                var skipped=inventory.Skipped.Select(s=>new {s.DiskNumber,s.PartitionNumber,reason=s.Reason.ToString(),s.Description});
                Emit(new {type="devices",winfsp=MountRuntime.Version,devices=list,skipped},
                    $"可选 APFS 分区 {list.Count} 个，未开放 {inventory.Skipped.Count} 个。WinFsp {MountRuntime.Version??"未安装"}");
                if(!opt.Json)
                {
                    foreach(var d in list)
                        Console.WriteLine(Safe($"{d}   {Display.Size(d.Size)}   --device {d.PartitionId:D}"+
                            (d.WindowsDriveLetter is char letter?$"   检测时 Windows 盘符 {letter}:":"")));
                    foreach(var item in inventory.Skipped)
                        Console.WriteLine($"  未开放   {item.Location}   {item.Description}");
                }
                return 0;
            }
            if(opt.Command=="audit")
            {
                var audit=ArchiveAudit.Run(Path.GetFullPath(opt.Get("folder")!),opt.Get("expected"),
                    new Throttle<ScanProgress>(p=>p.Step),Token,
                    issue=>Emit(new {type="problem",issue},issue.Path+"   "+issue.Reason));
                Emit(new {type="audit",result=audit},$"复核相符 {audit.VerifiedFiles} 个文件、{audit.VerifiedAttributes} 项附加数据，异常 {audit.Problems} 项。"+
                    (audit.PreviousReceipts.Count==0?"":$"仅本次补拷，另有 {audit.PreviousReceipts.Count} 批旧记录。")+
                    EarlierDigests(audit.PreviousDifferences)+(audit.InheritedHistoryNeedsReview?EarlierHistory:"")+
                    (audit.PriorWarningsUnknown?"旧版单批记录没有保存补拷前的异常数，无法按零处理。":"")+
                    (audit.PriorWarnings>0?$"当时比对旧批次有 {audit.PriorWarnings} 条异常或差异。":"")+
                    (audit.IndependentManifest==null?"":$"独立核对批次，仅另存的内容。清单 SHA-256 {audit.IndependentManifest}。")+
                    NameRisk(audit.IdentityWarnings,audit.PriorIdentityWarnings)+
                    (audit.OriginalComplete?"":"原任务未完成。")+
                    (audit.Partial||audit.Historical?"原目录受限。":"")+$"  记录 SHA-256 {audit.ManifestSha256}");
                return audit.Problems>0?4:!audit.Complete||audit.Historical||audit.Partial||audit.PreviousDifferences>0||audit.PriorWarnings>0||audit.PriorWarningsUnknown||
                    audit.InheritedHistoryNeedsReview||audit.IdentityWarnings+audit.PriorIdentityWarnings>0?3:0;
            }
            // Parse the local reference before any physical-drive confirmation.
            var references=opt.Command is "verify" or "candidates"?DigestList.Open(opt.Get("manifest")!,opt.Get("expected"),Token):null;
            if(opt.Command=="candidates" && references!.Format!=DigestFormat.TransferList)
                throw new ArgumentException("独立核对需要含路径、大小、摘要的迁移 JSON。");
            if(opt.Command=="index-device")Status("将只读核对整个分区两遍，可能耗时较长。索引不能代替备份。");
            var session=await Start();
            // Only a physical session needs to outlive the command's return
            // so cleanup can preserve its result and await independent evidence.
            using var image=session.Device==null?session:null;
            if(image==null)exit.Track(session);
            if(session.SparseInfo is {Directory:true,ZeroBytes:>0} bundle)
                Console.Error.WriteLine($"稀疏包按格式填零 {bundle.ZeroBytes:N0} 字节。仅凭目录无法确认是否曾丢失分片，请核对逻辑扇区摘要。");
            if(opt.Command=="image-check")return CheckImage(session);
            session.Error+=reason=>{exit.Report(reason);Stop.Cancel();};
            if(opt.Command=="index-device")return indexDevice.Capture(session);
            int index=checked((int)(opt.Number("partition")??1))-1;
            if(index<0 || index>=session.Layout.Count)throw new ArgumentException("分区序号超出范围。");
            if(session.Layout.Count>1 && !opt.Has("partition") && opt.Command!="inspect")
                throw new ArgumentException("镜像有多个分区。请先用 inspect 检查，再用 --partition 指定。");
            var reporter=new Throttle<ScanProgress>(s=>$"{s.Step}  {s.Count:N0}"+(s.Total==null?"":$" / {s.Total:N0}"));
            var view=session.Inspect(session.Layout[index],opt.Number("checkpoint"),Token,reporter);
            var selection=view.Selection;
            var volumes=selection.Volumes.Where(v=>!opt.Has("volume") || v.Uuid==Guid.Parse(opt.Get("volume")!)).ToArray();
            if(volumes.Length==0 && opt.Has("volume"))throw new ArgumentException("该卷不属于所选检查点。");
            if(opt.Command=="inspect")
            {
                Emit(new {type="container",id=view.Container.Uuid,index=index+1,partitions=session.Layout,session.ImageInfo,session.SparseInfo,
                    capacity=view.Container.Capacity,blockSize=view.Container.BlockSize,selection.Space,
                    selected=selection.Checkpoint.Xid,historical=selection.Historical,notices=selection.Log.Notices,
                    checkpoints=view.Container.Checkpoints.Select(c=>new{c.Xid,c.Block})},
                    $"APFS   {Display.Size(view.Container.Capacity)}   {view.Container.BlockSize} B/块   检查点 {selection.Checkpoint.Xid}"+
                    (selection.Historical?"（历史）":"")+(selection.Space.FreeBytes is long avail?
                        $"   容器共享空闲 {Display.Size(avail)}":"   容器空闲未确认"));
                if(!opt.Json)
                {
                    if(session.SparseInfo is {} layout)
                        Console.WriteLine($"  {layout.Format}   逻辑大小 {Display.Size(layout.LogicalBytes)}  ·  "+
                            $"已有 {layout.SuppliedBands:N0} / {layout.LogicalBands:N0} 个分片  ·  规则填零 {layout.ZeroBytes:N0} 字节");
                    if(session.ImageInfo is {} dmg)
                        Console.WriteLine($"  {dmg.Format}   {dmg.SegmentCount} 个文件 {Display.Size(dmg.StoredBytes)}   展开 {Display.Size(dmg.LogicalBytes)}   "+
                            string.Join("、",dmg.Encodings)+"   数据内容尚未全面核对");
                    for(int n=0;n<session.Layout.Count;n++)
                        Console.WriteLine(Safe($"  分区 {n+1}   {Display.Size(session.Layout[n].Length)}   {session.Layout[n].Label}"));
                    Console.WriteLine("  可选检查点  "+string.Join("  ",view.Container.Checkpoints.Select(c=>c.Xid)));
                    Console.WriteLine("  分配表核对  "+(selection.Space.Plan.Unavailable??
                        $"最多额外读取 {Display.Size(selection.Space.Plan.MaximumBytes)} 管理数据，另有来源稳定性检查。"));
                    if(selection.Space.Plan.CanTryWithinBudget)
                        Console.WriteLine("  如需按实际位图数量核对，请单独运行 space --within-budget。");
                    foreach(var notice in selection.Log.Notices)Console.WriteLine(Safe($"  {notice.Count} × {notice.Detail}"));
                }
                foreach(var v in volumes)
                {
                    var space=v.Space(view.Container.BlockSize,view.Container.Capacity);
                    Emit(new {type="volume",v.Name,v.Uuid,v.Xid,v.ModifiedUtc,v.FileCount,v.DirectoryCount,v.Snapshots,
                        v.CaseSensitive,v.Unsupported,v.Role,v.RoleName,v.GroupId,space},
                        $"  {v.Name}   {v.Uuid:D}   {v.RoleName}   版本 {v.Xid}   文件 {v.FileCount:N0}   快照 {v.Snapshots:N0}   "+
                        (space.AllocatedBytes is long used?$"卷已分配 {Display.Size(used)}   ":"")+v.Unsupported);
                    if(opt.Has("snapshots") && v.Snapshots>0 && v.Unsupported==null)
                        foreach(var s in selection.GetSnapshots(v,Token))
                            Emit(new { type="snapshot",s.Name,s.Xid,s.CreatedUtc,s.Flags },$"    {s.Xid}   {Display.Stamp(s.CreatedUtc)}   {s.Name}");
                }
                return selection.Log.Partial?3:0;
            }
            if(volumes.Length!=1)throw new ArgumentException("请先用 inspect 检查，并用 --volume 指定一个卷。");
            var volume=volumes.Single();
            Snapshot? snap=null;
            if(opt.Number("snapshot") is ulong sx)
                snap=selection.GetSnapshots(volume,Token).SingleOrDefault(s=>s.Xid==sx)
                    ??throw new ArgumentException("没有对应的快照。");
            var catalog=session.Read(volume,snap,Token,reporter);
            if(opt.Command is "workspace-check" or "workspace-compact")
            {
                bool pack=opt.Command=="workspace-compact";
                string from=opt.Get("workspace")!;
                var maintenance=pack?session.RepackWorkspace(from,opt.Get("to")!,Token,reporter):
                    opt.Has("workspace-digest")?session.ValidateWorkspaceWithDigest(from,Token,reporter):
                    session.ValidateWorkspace(from,Token,reporter);
                string message=$"工作区第 {maintenance.Generation:N0} 次提交，已核对 {maintenance.Blocks:N0} 个数据块。"+
                    $" 原文件 {Display.Size(maintenance.SourceBytes)}。"+
                    (maintenance.TargetBytes is long n?$"已另存并核验 {Display.Size(n)}。保留原镜像，旧工作区未改动。":
                        maintenance.Generation==0?"尚未写入改动。":$"仅保留当前版本预计占用 {Display.Size(maintenance.PackedBytes)}。");
                if(maintenance.WorkspaceSha256 is {} measured)
                    message+=$"\n本次读出的工作区 SHA-256  {measured}\n此值只能标识当前日志。请与独立保存的卸载回执核对，防止误用旧副本。";
                Emit(new {type=opt.Command,result=maintenance,requiresOriginalImage=true},message);
                return 0;
            }
            if(opt.Command=="space" || opt.Has("check-space"))
            {
                var check=selection.Space.Plan;
                bool withinBudget=opt.Has("within-budget");
                if(!(withinBudget?check.CanTryWithinBudget:check.Supported))
                {
                    var reason=check.Unavailable??"本卷可直接核对，请去掉 --within-budget。";
                    if(!withinBudget && check.CanTryWithinBudget)
                        reason+=" 如需按实际位图数量核对，请单独运行 space --within-budget。";
                    Emit(new {type="space",supported=false,withinBudget,plan=check,reason},reason);
                    return 4;
                }
                Status(withinBudget?"先核对分配索引并计算所需位图。管理数据合计上限 512 MiB，另有来源稳定性检查。":
                    $"分配表核对最多读取 {Display.Size(check.MaximumBytes)} 管理数据，另有来源稳定性检查。");
                SpaceReview reviewSpace;
                try
                {
                    reviewSpace=withinBudget?session.CheckSpaceWithinBudget(Token,reporter):session.CheckSpace(Token,reporter);
                }
                catch(SpaceBudgetExceededException e)when(withinBudget)
                {
                    Emit(new {type="space",supported=false,withinBudget,budgetExceeded=true,plan=check,
                        volume=volume.Uuid,xid=catalog.Volume.Xid,catalog.Historical,snapshot=snap?.Xid,
                        e.MetadataBytes,e.RequiredBytes,budgetBytes=SpacePlan.BudgetBytes,reason=e.Message},
                        e.Message+$" 已读 {Display.Size(e.MetadataBytes)}，核对共需 {Display.Size(e.RequiredBytes)}。未得出核对结果。");
                    return 4;
                }
                Emit(new {type="space",supported=true,withinBudget,plan=check,volume=volume.Uuid,xid=catalog.Volume.Xid,
                    catalog.Historical,snapshot=snap?.Xid,result=reviewSpace},Display.SpaceResult(reviewSpace));
                if(!reviewSpace.Complete)return 4;
                if(opt.Command=="space")
                {
                    if(catalog.NeedsAttention)Console.Error.WriteLine(Display.Risk(catalog));
                    return reviewSpace.Consistent?catalog.NeedsAttention?3:0:4;
                }
            }
            Status($"{catalog.Volume.Name}  {catalog.Quality}  {catalog.Stats.VisibleFiles:N0} 个普通文件");
            if(catalog.NeedsAttention)Console.Error.WriteLine(Display.Risk(catalog));
            if(opt.Command=="index")return SaveIndex(session,reporter);
            if(opt.Command=="mount")return await MountSession(session,reporter);
            if(opt.Command=="diff")return DiffVersions(session,catalog,reporter);
            var lookup=PathLookup.For(catalog.Root,opt.LookupMode,Token);
            var items=opt.Paths.Select(p=>lookup(p)??throw new FileNotFoundException("卷内未找到文件。",p)).ToList();
            if(opt.Command=="stat")return Stat(catalog,items.FirstOrDefault()??catalog.Root);
            if(opt.Command=="tags")return ShowFinderTags(catalog,items.Single());
            if(opt.Command=="verify-local")return VerifyLocal(catalog,items.Single(),session.Device?.DiskNumber);
            if(references!=null)return opt.Command=="candidates"?
                CheckCandidates(catalog,items.Single(),references,session.Device?.DiskNumber):
                VerifyFiles(catalog,items.Single(),references,session.Device?.DiskNumber);
            if(opt.Command=="tree")
            {
                var parent=items.FirstOrDefault()??catalog.Root;
                IEnumerable<Entry> entries=parent.IsFolder?
                    opt.Has("recursive")?parent.Descendants():parent.Children:[parent];
                Emit(new {type="catalog",catalog.Quality,catalog.Stats,catalog.Allocations,catalog.DetachedSummary,catalog.Log.Notices,catalog.Volume.Xid},
                    $"{catalog.Quality}   可读布局 {catalog.Stats.ReadableFiles:N0}   不可直接读取 {catalog.Stats.Unavailable:N0}   {catalog.Allocations.Detail}");
                foreach(var e in entries)
                {
                    Token.ThrowIfCancellationRequested();
                    if(opt.Get("find") is string term && !(e.Name.Contains(term,StringComparison.OrdinalIgnoreCase) ||
                        e.OriginalName.Contains(term,StringComparison.OrdinalIgnoreCase)))continue;
                    Emit(new {type="entry",kind=e.Kind.ToString(),e.Path,e.OriginalName,originalPath=opt.Json?e.OriginalPath:null,
                        e.ObjectId,e.Length,e.ModifiedUtc,e.Readable,e.Status,e.IdentityNotice,
                        e.MissingBranches,e.ReportedChildren,e.CreatedUtc,e.ChangedUtc,e.AccessedUtc,
                        linkCount=e.Inode?.LinkCount,e.VisibleNames,e.LinkCountDiffers,
                        allocation=e.Allocation?.ToString(),attributes=e.Attributes.Select(a=>new {a.Name,a.Length,a.Readable,a.Problem,allocation=a.Allocation?.ToString()})},
                        $"{(e.IsFolder?"目录":e.Readable?Display.Size(e.Length):"不可用"),10}   {Display.Stamp(e.ModifiedUtc)}   {e.Path}   {e.Status}"+
                        (e.IdentityNotice==null?"":"  ·  "+e.IdentityNotice)+
                        (e.MissingBranches>0?"  ·  "+Display.Gap(e):"")+
                        (e.VisibleNames>1?$"  ·  同对象 {e.VisibleNames:N0} 条路径":"")+
                        (e.LinkCountDiffers?"  ·  链接数不同":"")+
                        (e.Allocation!=null?"  ·  "+Display.Allocation(e.Allocation):"")+
                        (e.Resource!=null?"  ·  另有资源分支":"")+(e.Attributes.Count>0?$"  ·  扩展属性 {e.Attributes.Count} 项":""));
                }
                return catalog.NeedsAttention?3:0;
            }
            if(opt.Command=="hash")
            {
                var item=items.Single();
                MacAttribute? attr=null;
                if(opt.Get("attribute") is string name)
                    attr=item.Attributes.SingleOrDefault(a=>a.Name==name)??throw new ArgumentException("未找到指定的扩展属性。");
                string first=catalog.ComputeHash(item,Token,attribute:attr),second=catalog.ComputeHash(item,Token,attribute:attr);
                bool same=catalog.ConfirmReads(first,second);
                bool? known=opt.Get("expected") is string h?string.Equals(first,h,StringComparison.OrdinalIgnoreCase):null;
                Emit(new {type="hash",item.Path,item.IdentityNotice,Length=attr?.Length??item.Length,attribute=attr?.Name,first,second,same,expectedMatches=known},
                    $"{item.Path}   {attr?.Name}   SHA-256 {first}   "+(same?"两次读取相同":"两次读取不同")+
                    (known==null?"":known.Value?"   与预期相符":"   与预期不符")+
                    (item.IdentityNotice==null?"":"  ·  "+item.IdentityNotice));
                return !same || known==false?4:catalog.NeedsAttention||item.NeedsNameReview?3:0;
            }
            var plan=session.Plan(items,Token,opt.Has("attributes"));
            if(opt.Batches.Count>0)
            {
                plan=Supplement.ReviewMany(plan,opt.Batches,
                    new Throttle<ScanProgress>(p=>p.Step),Token,
                    issue=>Emit(new {type="difference",issue},$"第 {issue.Batch} 批  {issue.Path}   {issue.Reason}"));
                var review=plan.Comparison!;
                if(!opt.Json)foreach(var batch in review.Batches)
                    Console.WriteLine($"第 {batch.Number} 批  采用 {batch.Files} 个文件、{batch.Attributes} 项附加数据、{batch.Folders} 个文件夹。"+
                        (batch.Completed?"":"旧批次未完整通过。")+(batch.Pinned?"已对照提供的摘要。":"未提供独立摘要。")+
                        (batch.PriorWarningsUnknown?"旧记录未保存补拷前的异常数。":"")+
                        (batch.PriorWarnings>0?$"旧记录列出补拷前异常 {batch.PriorWarnings} 条。":"")+
                        EarlierDigests(batch.PreviousDifferences)+(batch.InheritedHistoryNeedsReview?EarlierHistory:"")+
                        (batch.PriorIdentityWarnings>0?$"先前另有 {batch.PriorIdentityWarnings} 条名称或归属提示。":"")+
                        $"记录 SHA-256 {batch.Receipt}");
                Emit(new {type="comparison",review,remaining=new{plan.Files,plan.ExtraCount,plan.Folders,plan.Bytes,plan.Unavailable}},
                    $"已与旧副本核对一致 {review.AlreadyMatched} 项、{review.MatchedFolders} 个文件夹。"+
                    $"旧副本异常 {review.ArchiveIssues} 项，来源差异 {review.SourceDifferences} 项，没有对应记录 {review.WithoutRecord} 项。"+
                    (review.UnusedDuplicates>0?$"另有 {review.UnusedDuplicates} 条重复记录未复读，其中 {review.ConflictingRecords-review.LengthConflicts} 条摘要有冲突。":"")+
                    (review.LengthConflicts>0?$"另有 {review.LengthConflicts} 条记录与当前同一项目的长度不符。":"")+
                    NameRisk(review.IdentityWarnings,review.PriorIdentityWarnings)+
                    $"剩余 {plan.Files} 个文件、{plan.ExtraCount} 项附加数据、{plan.Folders} 个文件夹，{Display.Size(plan.Bytes)}，不可直接读取 {plan.Unavailable} 项。");
                if(plan.Empty)return review.Warnings>0?4:review.CheckNames||review.HistoryNeedsReview||catalog.NeedsAttention?3:0;
                if(opt.Command=="compare")return review.Warnings>0?4:3;
            }
            var result=VerifiedCopy.Run(plan,Path.GetFullPath(opt.Get("to")!),
                new Throttle<CopyProgress>(CopyStatus),Token,opt.Accept);
            Emit(new {type="copy",result},NameRisk(result.IdentityWarnings,0)+$"核对通过 {result.VerifiedFiles} 个文件、{result.VerifiedAttributes} 项附加数据，跳过 {result.Skipped}，失败 {result.Failed}。{result.Error}  {result.Folder}");
            if(!opt.Json)Console.WriteLine("核对记录 SHA-256  "+result.ManifestSha256);
            if(result.Comparison!=null)Status("请保留当前批次及所有旧批次。本次复制结果仅覆盖新保存的项目。");
            if(result.PreviousDifferences>0)Status(EarlierDigests(result.PreviousDifferences));
            return result.Cancelled?130:result.Complete&&!catalog.NeedsAttention&&result.PreviousDifferences==0&&
                result.IdentityWarnings==0 && result.Comparison is not {CheckNames:true} &&
                result.Comparison is not {Warnings:>0} && result.Comparison is not {HistoryNeedsReview:true}?0:
                result.Failed>0 || result.Error!=null?4:3;
        }
        catch(OperationCanceledException ex)
        {
            exit.ObserveFailure(ex);
            Console.Error.WriteLine(args is ["recover-device" or "index-device",..]?
                "已取消。请保留原件。若本次已生成文件，请勿使用未确认的结果。":
                args is ["workspace-compact" or "workspace-recover",..]?
                "已取消。请保留原镜像和原工作区。若已生成另存文件，请勿使用未核验的副本。":"已取消。");
            return 130;
        }
        catch(Exception ex)
        {
            exit.ObserveFailure(ex);
            var message=Display.Error(ex);
            exit.Report(args is ["tags",..]?DirectoryIndex.Label(message):message);
            return ex is ArgumentException?2:1;
        }
    }
    static int CheckImage(Session session)
    {
        var result=session.CheckImage(Token,new Throttle<ScanProgress>(p=>
            $"{p.Step}   {p.Count/(double)(p.Total??1):P1}"));
        bool? Compare(string key,string value)=>opt.Get(key) is string expected?
            expected.Equals(value,StringComparison.OrdinalIgnoreCase):null;
        bool? storedMatches=Compare("expected",result.StoredSha256);
        bool? logicalMatches=Compare("logical",result.LogicalSha256);
        static string Note(bool? value)=>value switch {true=>"相符",false=>"不符",null=>"未提供参考值"};
        bool bundle=result.Sparse?.Directory==true;
        bool segmented=result.Segments.Count>1;
        string storedScope=bundle?"bundle-components-v1":segmented?"ordered-segments-v1":"file";
        Emit(new {type="image-check",result,storedScope,storedMatches,logicalMatches},
            $"{(bundle?"包成员":segmented?"全部原文件按段号拼接":"镜像文件")} {result.StoredBytes:N0} B   SHA-256  {result.StoredSha256}   {Note(storedMatches)}");
        if(!opt.Json)
        {
            Console.WriteLine($"逻辑镜像 {result.LogicalBytes:N0} B   SHA-256  {result.LogicalSha256}   {Note(logicalMatches)}");
            if(result.Sparse is {} sparse)
                Console.WriteLine($"{sparse.Format}   {sparse.SuppliedBands:N0} / {sparse.LogicalBands:N0} 个分片   "+
                    $"未提供 {sparse.AbsentBytes:N0} B   分片短尾 {sparse.ShortTailBytes:N0} B");
            if(result.Dmg is {} d)
            {
                foreach(var part in result.Segments)
                    Console.WriteLine($"第 {part.Number} 段  {part.StoredBytes:N0} B   SHA-256  {part.StoredSha256}   存储区 CRC32  {part.DataCrc32:x8}");
                Console.WriteLine($"DMG 存储区 CRC32 {(result.StoredCrcVerified?"相符":"未提供")}   "+
                    $"主校验 {(d.MasterVerified?"相符":"未提供")}   表内 CRC32 {result.TablesVerified:N0} / {d.Tables:N0} 组相符   "+
                    $"覆盖 {result.LogicalBytesWithCrc:N0} B");
            }
            Console.WriteLine("摘要仅针对这份镜像，不代表卷内所有文件或目录完整。");
        }
        return storedMatches==false || logicalMatches==false?4:0;
    }
    static Target SelectDevice(string id)
    {
        var partition=Guid.Parse(id);
        var matching=Discovery.Scan(Token).Where(t=>t.PartitionId==partition).ToArray();
        if(matching.Length!=1)throw new IOException("未找到唯一匹配的设备，请重新执行 list。");
        Status($"将请求 Windows 确认只读访问。{matching[0]}");
        return matching[0];
    }
    static async Task<Session> Start()
    {
        if(opt.Get("device") is string id)return await Session.PhysicalAsync(SelectDevice(id),Token);
        if(opt.Has("demo"))return Session.Demo(Token);
        string first=opt.Get("image")!;
        return opt.Segments.Count>0?Session.SegmentedImage([first,..opt.Segments],Token):Session.Image(first,Token);
    }
    static async Task<int> MountSession(Session session,IProgress<ScanProgress> reporter)
    {
        var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Unmounted+=()=>ended.TrySetResult();
        bool resourceStreams=opt.Has("resource-streams");
        MountedVolumes mount;
        if(opt.Get("reference-drive") is string reference)
        {
            char b=DriveLetters.Normalize(reference[0]);
            char a=opt.Get("drive")?[0]??DriveLetters.Choices().FirstOrDefault(x=>x!=b);
            if(a=='\0' || !DriveLetters.Free(a) || !DriveLetters.Free(b))
                throw new IOException("请选择两个不同且空闲的盘符。");
            var pair=session.CompareVersions(opt.Number("from-checkpoint"),opt.Number("from-snapshot"),Token,reporter);
            if(pair.Limited)
            {
                Console.Error.WriteLine($"当前 {pair.Current.Label}，对照 {pair.Reference.Label}。包含历史、受限或不可读记录。"+
                    "历史数据块可能被复用，目录可能不完整。");
                if((pair.Reference.Protection??pair.Current.Protection) is {} guard)
                    Console.Error.WriteLine($"已拦截与较新索引或管理区重叠的 {guard.BlockedStreams:N0} 个数据流。");
                if(!opt.Accept)throw new InvalidOperationException("请确认风险后使用 --allow-partial。");
            }
            Token.ThrowIfCancellationRequested();
            mount=session.AttachBoth(pair,a,b,opt.Accept,resourceStreams);
        }
        else
        {
            Token.ThrowIfCancellationRequested();
            mount=session.Attach(opt.Get("drive")?[0]??DriveLetters.Choose(),opt.Accept,resourceStreams);
        }
        try
        {
            static string State(DriveMount drive)=>drive.ResourceStreams?"资源分支已开启":"资源分支已关闭";
            static object Names(CatalogStats stats)=>new{stats.AmbiguousPaths,stats.IdentityNotices,stats.PathsToReview};
            var primary=session.Catalog!.Stats;
            if(primary.PathsToReview>0)Console.Error.WriteLine("当前版  "+Display.IdentitySummary(primary));
            if(mount.Comparison is {} compared && compared.ReferenceStats.PathsToReview>0)
                Console.Error.WriteLine("对照版  "+Display.IdentitySummary(compared.ReferenceStats));
            string resourceStreamNote=(mount.ResourceStreams?
                "AFP_Resource 仅提供可读普通文件的独立可读分支。压缩文件只提供正文，其他扩展属性不可见。"+
                "复制工具或目标文件系统可能不保留命名流。":"挂载盘只提供正文，不显示 AFP_Resource。")+
                "需要单独保存并核对资源分支时，请使用 apfs copy。";
            if(mount.Comparison is {} pair)
                Emit(new {type="mounted",root=mount.Root,referenceRoot=mount.Reference!.Root,readOnly=true,
                    mount.ResourceStreams,referenceResourceStreams=mount.Reference.ResourceStreams,resourceStreamNote,
                    catalog=session.Catalog!.Quality,pair.VolumeId,pair.Current,pair.Reference,pair.Limited,
                    names=Names(primary),referenceNames=Names(pair.ReferenceStats)},
                    $"当前 {mount.Root}  {pair.Current.Label}  {State(mount.Current)}    "+
                    $"对照 {mount.Reference.Root}  {pair.Reference.Label}  {State(mount.Reference)}"+
                    "    只读。按 Enter 或 Ctrl+C 一起卸载。");
            else Emit(new {type="mounted",root=mount.Root,readOnly=true,mount.ResourceStreams,resourceStreamNote,
                catalog=session.Catalog!.Quality,names=Names(primary)},$"已挂载 {mount.Root}   只读。{State(mount.Current)}。按 Enter 或 Ctrl+C 卸载。");
            if(!opt.Json)Console.WriteLine(resourceStreamNote);
            var done=Task.Run(Console.ReadLine);
            var stop=Task.Delay(Timeout.Infinite,Token);
            var winner=await Task.WhenAny(ended.Task,done,stop);
            bool lost=winner==ended.Task || session.Failed || !mount.Ready;
            session.Unmount();
            lost|=session.Failed;
            if(mount.Reference is {} other)
            {
                var current=mount.Counters;
                var baseline=other.Counters;
                long errors=current.Errors+baseline.Errors;
                long deniedDataRequests=current.DeniedDataRequests+baseline.DeniedDataRequests;
                Emit(new {type="unmounted",reads=current.Reads+baseline.Reads,bytesRead=current.BytesRead+baseline.BytesRead,
                    errors,lost,deniedDataRequests,
                    current=new{current.Reads,current.BytesRead,current.Errors,current.DeniedDataRequests,
                        lastDataDenial=current.LastDataDenial?.ToString()},
                    reference=new{baseline.Reads,baseline.BytesRead,baseline.Errors,baseline.DeniedDataRequests,
                        lastDataDenial=baseline.LastDataDenial?.ToString()}},
                    $"已卸载 {mount.Letters}。当前读取 {Display.Size(current.BytesRead)}，对照读取 {Display.Size(baseline.BytesRead)}，"+
                    $"拒读 {deniedDataRequests:N0} 次，异常 {errors:N0} 次。"+(lost?"盘符或来源意外中断。":""));
                return lost || errors>0?4:0;
            }
            Emit(new {type="unmounted",mount.Counters.Reads,mount.Counters.Errors,mount.Counters.BytesRead,lost,
                    mount.Counters.DeniedDataRequests,lastDataDenial=mount.Counters.LastDataDenial?.ToString()},
                $"已卸载。读取 {Display.Size(mount.Counters.BytesRead)}，拒读 {mount.Counters.DeniedDataRequests:N0} 次，"+
                $"异常 {mount.Counters.Errors:N0} 次。"+(lost?"盘符或来源意外中断。":""));
            return lost||mount.Counters.Errors>0?4:0;
        }
        finally{session.Unmount();}
    }
    static string CopyStatus(CopyProgress p)
    {
        var verified=$"已核对 {p.Verified:N0} / {p.Total:N0} 项  ·  {p.VerifiedBytes:N0} 字节";
        if(p.Skipped+p.Failed!=0)verified+=$"  ·  跳过 {p.Skipped:N0}  ·  失败 {p.Failed:N0}";
        if(p.Stage==CopyStage.Finalizing)return p.Phase+"  "+verified;
        var amount=p.CheckingPrevious || p.Fraction>=0.9995?"":$"  数据处理 {p.Fraction:P1}";
        return $"{p.Phase}{amount}  {verified}  {DirectoryIndex.Label(p.Path)}";
    }

    sealed class Throttle<T>(Func<T,string> text):IProgress<T>
    {
        long last;
        public void Report(T value)
        {
            if(opt.Quiet || Environment.TickCount64-last<300)return;
            last=Environment.TickCount64;Status(text(value));
        }
    }
}
