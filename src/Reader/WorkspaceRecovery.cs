using System.Buffers;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader;

/// <summary>原件摘要包括未提交尾部。副本保留原提交编号、历史记录和底本绑定。</summary>
public sealed record WorkspaceRecoveryResult(string SourceId,long Generation,long SourceBytes,long TargetBytes,
    long RecoveredTailBytes,string SourceSha256,string TargetSha256,int Blocks,long PayloadBytes,string Warning);

/// <summary>显式恢复当前卷的已提交前缀。不会修改、截短或重新挂载原件。</summary>
public static class WorkspaceRecovery
{
    const int Page=4096,Body=Page-24;
    const string Unknown="不能明确识别工作区的提交边界或尾部记录。请保留原件，不要尝试截短文件。";

    /// <summary>只读核验恢复范围和目标位置。TargetSha256 是拟保留的前缀摘要，尚未生成副本。</summary>
    public static WorkspaceRecoveryResult Preview(DriveRequest request,string workspace,string destination,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Inspect(request,workspace,destination,null,false,cancel,progress);

    public static WorkspaceRecoveryResult Recover(DriveRequest request,string workspace,string destination,
        string? expectedWorkspace=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Inspect(request,workspace,destination,expectedWorkspace,true,cancel,progress);

    static WorkspaceRecoveryResult Inspect(DriveRequest request,string workspace,string destination,
        string? expectedWorkspace,bool publish,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        var choice=Offline(request,workspace,cancel);
        WorkspaceFileGuard.CheckPath(destination);
        if(destination.Equals(workspace,StringComparison.OrdinalIgnoreCase) ||
            choice.Images.Contains(destination,StringComparer.OrdinalIgnoreCase))
            throw new IOException("请为恢复副本选择与原镜像、工作区不同的新文件名。");
        if(expectedWorkspace!=null && (expectedWorkspace.Length!=64 || !expectedWorkspace.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("请提供包含尾部在内的原工作区完整 SHA-256。");

        using var pin=WorkspaceFileGuard.Examine(workspace);
        if(pin.Stream.CanWrite)throw new IOException("原工作区必须只读打开。");
        using var session=choice.Demo?Session.Demo(cancel):Session.Image(choice.Images.Single(),cancel);
        var catalog=CheckSource(choice,session,cancel,progress);
        string identity=session.WorkspaceIdentity(cancel,progress);
        using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
        if(log.Generation==0)throw new InvalidDataException("工作区尚无完整的目录提交，不能恢复。");
        if(log.RecoveredTailBytes==0)throw new InvalidDataException("没有未提交的尾部，请直接校验原工作区。");
        long keep=log.FileBytes-log.RecoveredTailBytes;
        progress?.Report(new("核对工作区提交链和未提交尾部",0));
        var (original,prefix)=Scan(pin.Stream,log,keep,cancel,progress);
        if(expectedWorkspace!=null && !original.Equals(expectedWorkspace,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原工作区的完整 SHA-256 与预期不符，请确认所选文件。");
        var (blocks,payload)=Review(catalog,log,keep,cancel,progress);
        var result=new WorkspaceRecoveryResult(identity,log.Generation,log.FileBytes,keep,log.RecoveredTailBytes,
            original,prefix,blocks,payload,
            $"副本只保留到第 {log.Generation} 次完整提交，舍去末尾 {log.RecoveredTailBytes} 字节未提交记录。"+
            "最近编辑可能缺失。副本仍需原镜像，可能含历史内容。请保留原件并逐项核对。仅凭日志不能排除整段回滚。");
        cancel.ThrowIfCancellationRequested();
        if(publish)FreshImageFile.PublishRecovery(destination,result,session,pin.Stream,log,cancel,progress);
        else
        {
            WorkspaceFileGuard.PreviewWorkspace(destination,keep);
            cancel.ThrowIfCancellationRequested();
        }
        return result;
    }

    internal static DriveRequest Offline(DriveRequest request,string workspace,CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancel.ThrowIfCancellationRequested();
        if(request.Device!=null || request.CreateWorkspace || request.Workspace!=null && request.Workspace!=workspace ||
            request.Letter!=null || request.Images==null || request.Images.Length>1)
            throw new ArgumentException("恢复副本只接受当前卷的单个本地平面镜像或内置示例及已卸载的工作区。");
        var choice=(request with{Workspace=workspace}).Validate(true);
        WorkspaceFileGuard.CheckPath(workspace);
        return choice;
    }

    internal static Catalog CheckSource(DriveRequest choice,Session session,CancellationToken cancel,
        IProgress<ScanProgress>? progress)
    {
        var (_,_,volume)=choice.SelectVolume(session,cancel);
        var catalog=session.Read(volume,null,cancel,progress);
        if(choice.ExpectedVolumeXid is {} xid && xid!=catalog.Volume.Xid)
            throw new IOException("所选卷的版本已变化，请重新选择。");
        if(session.CheckSpace(cancel,progress) is not {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} ||
            catalog.NeedsAttention || catalog.Allocations is not {Complete:true,Conflicts:0,Unchecked:0})
            throw new InvalidDataException("无法确认完整的来源目录和空间分配，未恢复工作区。");
        return catalog;
    }

    // Reuse the mount's directory, link and range checks. An active reference
    // must be readable entirely from the retained bytes, never from the tail.
    internal static (int Blocks,long Payload) Review(Catalog catalog,WorkspaceLog log,long keep,
        CancellationToken cancel,IProgress<ScanProgress>? progress,Action<WorkspaceTree,WorkspaceManifest>? inspect=null)
    {
        var manifest=WorkspaceTree.RepackSnapshot(catalog,log,cancel,inspect);
        if(log.Metadata is not {} bytes || !manifest.Encode().AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("重放目录与已提交的工作区清单不一致。");
        int blocks=0;
        long payload=0;
        var buffer=new byte[65536];
        try
        {
            progress?.Report(new("核对恢复目录和引用的数据块",0));
            foreach(var entry in manifest.Contents)
            {
                cancel.ThrowIfCancellationRequested();
                if(entry.Data==null)continue;
                foreach(var (_,block) in entry.Data.PageIndex)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(block.Offset>keep-Page-WorkspaceData.LogPages(block.Length)*Page)
                        throw new InvalidDataException("目录引用了未提交的数据块，不能恢复。");
                    log.Read(block,buffer.AsSpan(0,block.Length));
                    payload+=block.Length;
                    blocks++;
                }
            }
            log.VerifyCommitted(cancel);
            return (blocks,payload);
        }
        finally{Array.Clear(buffer);}
    }

    // WorkspaceLog verifies the complete seal chain and the current manifest.
    // In recovery mode also demand a gap-free sequence of known records. Check
    // superseded block and metadata bytes, which normal replay need not read.
    // Never guess at a partial seal, a resumed gap or an unidentified fragment.
    internal static (string Original,string Prefix) Scan(FileStream file,WorkspaceLog log,long keep,CancellationToken cancel,
        IProgress<ScanProgress>? progress,WorkspaceLog? earlier=null)
    {
        if(!log.Owns(file) || file.CanWrite || log.Faulted || log.FileBytes!=file.Length ||
            keep!=log.FileBytes-log.RecoveredTailBytes || earlier!=null &&
            (!earlier.IsEarlierViewOf(log) || earlier.Faulted || earlier.RecoveredTailBytes!=0 || keep!=file.Length))
            throw new InvalidDataException(Unknown);
        return ScanRecords(file,log.Generation,keep,cancel,progress,earlier);
    }

    // Structural scan only. The caller must first authenticate the header,
    // seal chain and retained boundary on this same handle with WorkspaceLog.
    internal static (string Original,string Prefix) ScanRecords(Stream file,long expectedGeneration,long keep,
        CancellationToken cancel,IProgress<ScanProgress>? progress,WorkspaceLog? earlier=null)
    {
        static void Need(bool ok)
        {
            if(!ok)throw new InvalidDataException(Unknown);
        }
        long total=file.Length;
        Need(keep>=3*Page && keep%Page==0 && keep<=total && expectedGeneration>0);
        // Also hash the requested earlier prefix during this same sequential
        // pass. Continue through the newest commit and require both boundaries.
        long selected=earlier?.FileBytes??keep;
        long selectedNumber=earlier?.Generation??expectedGeneration;
        if(earlier!=null)Need(selected>=3*Page && selected<keep && selectedNumber>0 && selectedNumber<expectedGeneration);
        using var all=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var data=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int group=1<<20;
        int capacity=(int)Math.Min(group,total);
        byte[] pending=new byte[Body];
        long previous=0,generation=0;
        int left=0,metadata=0,ceiling=0;
        Span<byte> checksum=stackalloc byte[32],actual=stackalloc byte[32];
        bool delta=false;
        string prefix="";
        file.Position=0;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            for(long at=0;at<total;)
            {
                cancel.ThrowIfCancellationRequested();
                // Batch the input only. Parse and authenticate each page at
                // its original offset, even when a seal splits a window.
                int within=(int)(at%group);
                if(within==0)
                {
                    var rest=buffer.AsSpan(0,(int)Math.Min(group,total-at));
                    while(!rest.IsEmpty)
                    {
                        int used=file.Read(rest);
                        if(used==0)throw new EndOfStreamException(Unknown);
                        cancel.ThrowIfCancellationRequested();
                        rest=rest[used..];
                    }
                }
                int n=(int)Math.Min(Page,total-at);
                var bytes=buffer.AsSpan(within,n);
                all.AppendData(bytes);
                if(at==0){at+=Page;continue;}
                Need(n>=16 && ReadInt64LittleEndian(bytes[8..])==at);
                var tag=bytes[..8];
                int footer=Math.Max(0,n-(Page-8));
                Need(bytes[(n-footer)..].SequenceEqual(tag[..footer]));
                var body=bytes[16..(n-footer)];
                bool full=n==Page;
                bool deltaSeal=tag.SequenceEqual("COMMIT02"u8) || tag.SequenceEqual("COMMIT03"u8) ||
                    tag.SequenceEqual("COMMIT04"u8);
                if(tag.SequenceEqual("COMMIT01"u8) || deltaSeal)
                {
                    Need(full && at<keep && metadata>0 && left==0 && delta==deltaSeal &&
                        ReadInt64LittleEndian(bytes[16..])==++generation && ReadInt64LittleEndian(bytes[24..])==previous);
                    int size=ReadInt32LittleEndian(bytes[64..]);
                    int final=size-(metadata-1)*Body;
                    Need(size>0 && size<=ceiling &&
                        final is >0 and <=Body && !pending.AsSpan(final).ContainsAnyExcept((byte)0));
                    data.AppendData(pending,0,final);
                    Need(data.GetHashAndReset(actual)==32 && actual.SequenceEqual(bytes[68..100]));
                    previous=at;
                    metadata=0;
                }
                else if(left!=0 || tag.SequenceEqual("BLOCK001"u8))
                {
                    Need(metadata==0);
                    if(left==0)
                    {
                        Need(body.Length>=36);
                        left=ReadInt32LittleEndian(body);
                        Need(left is >0 and <=65536);
                        body[4..36].CopyTo(checksum);
                        body=body[36..];
                    }
                    else Need(tag.SequenceEqual("MORE0001"u8));
                    int take=Math.Min(left,body.Length);
                    data.AppendData(body[..take]);
                    Need(!body[take..].ContainsAnyExcept((byte)0));
                    left-=take;
                    if(left==0)Need(data.GetHashAndReset(actual)==32 && actual.SequenceEqual(checksum));
                }
                else
                {
                    if(metadata==0)
                    {
                        delta=tag.SequenceEqual("DELTA001"u8);
                        Need(delta?generation>0 && body.Length>=3:
                            tag.SequenceEqual("SNAP0001"u8) && WorkspaceManifest.HasSignature(body));
                        ceiling=delta?WorkspaceDelta.MaxBytes:
                            WorkspaceManifest.IsWide(body)?WorkspaceManifest.WideLimit:WorkspaceManifest.Limit;
                    }
                    else
                    {
                        Need(tag.SequenceEqual("MORE0001"u8));
                        data.AppendData(pending);
                    }
                    Need(metadata*Body<ceiling);
                    body.CopyTo(pending);
                    metadata++;
                }
                at+=n;
                if(at%(16<<20)==0 || at==total)progress?.Report(new("核对工作区提交链和未提交尾部",at,total));
                if(at==selected)
                {
                    Need(previous==selected-Page && generation==selectedNumber && left==0 && metadata==0);
                    prefix=Convert.ToHexString(all.GetCurrentHash());
                }
                if(at==keep)Need(previous==keep-Page && generation==expectedGeneration && left==0 && metadata==0);
            }
            Need(prefix.Length==64 && previous==keep-Page && file.Length==total);
            cancel.ThrowIfCancellationRequested();
            return (Convert.ToHexString(all.GetHashAndReset()),prefix);
        }
        finally
        {
            buffer.AsSpan(0,capacity).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
            Array.Clear(pending);
        }
    }
}

internal sealed partial class FreshImageFile
{
    sealed class RecoveryProgress(IProgress<ScanProgress> progress):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>progress.Report(value with{Step="回读工作区恢复副本并核对 SHA-256"});
    }

    // This constructor can only create an exclusive, non-revisable .partial
    // for the workspace suffix. The image constructors retain their own guard.
    FreshImageFile(string target,CopyPlan plan,WorkspaceFileGuard.SourceExclusion? exclusion)
    {
        length=plan.TargetBytes;
        try{guard=exclusion==null?WorkspaceFileGuard.StageRecovery(target,length):
            WorkspaceFileGuard.StageRecoveryAwayFrom(target,length,exclusion);}
        catch{digest.Dispose();throw;}
    }

    sealed record CopyPlan(string SourceId,long Generation,long SourceBytes,long TargetBytes,
        string SourceSha256,string TargetSha256,int Blocks,long PayloadBytes);

    internal static void PublishRecovery(string destination,WorkspaceRecoveryResult plan,Session session,
        FileStream source,WorkspaceLog log,CancellationToken cancel,IProgress<ScanProgress>? progress,
        IndexedPartition? lease=null,WorkspaceFileGuard? original=null)
    {
        cancel.ThrowIfCancellationRequested();
        if((lease==null)!=(original==null) || (session.Device==null)!=(lease==null) ||
            original!=null && !ReferenceEquals(original.Stream,source) ||
            !log.Owns(source) || source.CanWrite || source.Length!=plan.SourceBytes ||
            log.SourceIdentity!=plan.SourceId || log.Generation!=plan.Generation || log.Generation<=0 ||
            lease==null && log.RecoveredTailBytes<=0 || log.RecoveredTailBytes!=plan.RecoveredTailBytes ||
            plan.TargetBytes!=source.Length-log.RecoveredTailBytes)
            throw new IOException("原工作区状态或恢复边界异常。");
        PublishChecked(destination,new(plan.SourceId,plan.Generation,plan.SourceBytes,plan.TargetBytes,
            plan.SourceSha256,plan.TargetSha256,plan.Blocks,plan.PayloadBytes),session,source,log,cancel,progress,
            lease,original,null);
    }

    internal static void PublishEarlier(string destination,WorkspaceVersion version,Session session,
        WorkspaceFileGuard original,WorkspaceLog log,WorkspaceLog earlier,CancellationToken cancel,
        IProgress<ScanProgress>? progress,IndexedPartition? lease=null)
    {
        cancel.ThrowIfCancellationRequested();
        var source=original.Stream;
        if((session.Device==null)!=(lease==null) || source.CanWrite || !log.Owns(source) || source.Length!=version.SourceBytes ||
            log.Faulted || log.RecoveredTailBytes!=0 || log.SourceIdentity!=version.SourceId ||
            log.Generation!=version.CurrentGeneration || !earlier.IsEarlierViewOf(log) || earlier.Faulted ||
            earlier.SourceIdentity!=version.SourceId || earlier.Generation!=version.Generation ||
            earlier.Generation<=0 || earlier.Generation>=log.Generation || earlier.RecoveredTailBytes!=0 ||
            earlier.FileBytes!=version.TargetBytes || earlier.FileBytes>=source.Length)
            throw new IOException("The selected workspace version no longer matches its source.");
        PublishChecked(destination,new(version.SourceId,version.Generation,version.SourceBytes,version.TargetBytes,
            version.SourceSha256,version.TargetSha256,version.Blocks,version.PayloadBytes),session,source,log,cancel,progress,
            lease,original,earlier);
    }

    static void PublishChecked(string destination,CopyPlan plan,Session session,FileStream source,
        WorkspaceLog log,CancellationToken cancel,IProgress<ScanProgress>? progress,IndexedPartition? lease,
        WorkspaceFileGuard? original,WorkspaceLog? earlier)
    {
        if(earlier!=null && lease==null)original!.VerifyLocalHistory();
        LocalStamp? stamp=lease==null?null:original!.RecoveryStamp();
        using var stage=new FreshImageFile(destination,plan,lease?.Exclusion);
        var buffer=new byte[1<<20];
        const string warning="请保留原件。不要使用未通过核对的 .partial 文件。";
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            source.Position=0;
            for(long at=0;at<plan.SourceBytes;)
            {
                cancel.ThrowIfCancellationRequested();
                var bytes=buffer.AsSpan(0,(int)Math.Min(buffer.Length,plan.SourceBytes-at));
                source.ReadExactly(bytes);
                hash.AppendData(bytes);
                if(at<plan.TargetBytes)
                {
                    if(lease!=null)stage.guard.VerifyPinnedDestination();
                    stage.Append(bytes[..(int)Math.Min(bytes.Length,plan.TargetBytes-at)]);
                }
                at+=bytes.Length;
                progress?.Report(new("复读原件并写入恢复副本",at,plan.SourceBytes));
            }
            if(Convert.ToHexString(hash.GetHashAndReset())!=plan.SourceSha256 || source.Length!=plan.SourceBytes)
                throw new IOException("原工作区在恢复期间发生变化。");
            using var reader=stage.Seal(cancel,progress==null?null:new RecoveryProgress(progress));
            if(stage.Sha256!=plan.TargetSha256)throw new IOException("恢复副本与已提交前缀不同。");
            source.Position=0;
            source.ReadExactly(buffer.AsSpan(0,4096));
            reader.Read(0,buffer.AsSpan(4096,4096));
            if(!buffer.AsSpan(0,4096).SequenceEqual(buffer.AsSpan(4096,4096)))
                throw new IOException("恢复副本的来源标识页与原件不同。");
            // Reopen logically over the *same* exclusive handle, not the path.
            // WorkspaceLog will dispose the stream only after the final rename.
            using var copy=new WorkspaceLog(stage.guard.Stream,plan.SourceId,false,cancel);
            var receipt=WorkspaceReceipt.Capture(copy,stage.guard.Stream,plan.SourceId,plan.TargetSha256,cancel);
            if(receipt.Generation!=plan.Generation || receipt.Bytes!=plan.TargetBytes ||
                WorkspaceRecovery.Review(session.Catalog!,copy,receipt.Bytes,cancel,progress)!=(plan.Blocks,plan.PayloadBytes))
                throw new IOException("恢复副本中的提交编号、目录或数据块不一致。");
            earlier?.VerifyCommitted(cancel);
            log.VerifyCommitted(cancel);
            if(lease==null && session.WorkspaceIdentity(cancel,progress)!=plan.SourceId)
                throw new IOException("来源镜像或目录映射发生变化。");
            progress?.Report(new("准备发布已核对的恢复副本",plan.TargetBytes,plan.TargetBytes));
            if(lease!=null && (session.IndexedWorkspaceIdentity(lease,cancel)!=plan.SourceId ||
                original!.RecoveryStamp()!=stamp))
                throw new IOException("分区索引、目录或工作区原件已变化。");
            if(earlier!=null && lease==null)original!.VerifyLocalHistory();
            stage.Commit(cancel);
        }
        catch(OperationCanceledException e) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException("已取消工作区恢复。"+warning,e,cancel);
        }
        catch(Exception e){throw new IOException("无法确认工作区恢复副本。"+warning+e.Message,e);}
        finally{Array.Clear(buffer);}
    }
}
