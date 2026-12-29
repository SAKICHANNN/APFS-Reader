using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

// Neither entry point authorizes a mount. A preview measures the file that is
// present now. It cannot reconstruct a missing previous detach receipt.
internal static class DeviceRecovery
{
    internal static WorkspaceRecoveryResult Preview(Session session,IndexedPartition lease,string workspace,
        string? destination=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        session.InspectDeviceRecovery(lease,workspace,destination,null,false,cancel,progress);

    internal static WorkspaceRecoveryResult Recover(Session session,IndexedPartition lease,string workspace,
        string destination,string expectedWorkspace,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        session.InspectDeviceRecovery(lease,workspace,destination,expectedWorkspace,true,cancel,progress);

    internal static void CheckRequest(string workspace,string? destination,string? expected,bool publish)
    {
        WorkspaceFileGuard.CheckPath(workspace);
        if(destination!=null)
        {
            WorkspaceFileGuard.CheckPath(destination);
            if(destination.Equals(workspace,StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择与原工作区不同的新文件名，不能原位恢复。");
        }
        if(publish)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if(expected is not {Length:64} || !expected.All(char.IsAsciiHexDigit) || expected.All(c=>c=='0'))
                throw new ArgumentException("请提供预览时取得的原工作区完整 SHA-256，含全部未提交尾部。");
        }
        else if(expected!=null)throw new ArgumentException("预览只核对当前文件，不接受恢复指令。");
    }

    internal static string Warning(long generation,long tail)
    {
        string status=generation==0?"仅有工作区文件头，尚无完整提交，不能另存恢复副本。":
            tail==0?$"当前文件有 {generation} 次完整提交，无未提交尾部。":
            $"恢复范围止于第 {generation} 次完整提交，不含最后 {tail} 字节未提交记录，最近编辑可能缺失。";
        return status+"摘要仅反映当前文件，无法证明工作区未回退。请保留原件、分区索引和原盘，逐项核对。";
    }
}

public sealed partial class Session
{
    internal WorkspaceRecoveryResult InspectDeviceRecovery(IndexedPartition lease,string workspace,string? destination,
        string? expected,bool publish,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lease);
        DeviceRecovery.CheckRequest(workspace,destination,expected,publish);
        return InspectClosedJournal(lease,workspace,cancel,progress,Review,publish?Publish:null);

        WorkspaceRecoveryResult Review(IndexedReview read)
        {
            var (tree,pin,log,relay,_)=read;
            string identity=log.SourceIdentity;
            long generation=log.Generation,tail=log.RecoveredTailBytes,keep=log.FileBytes-tail;
            string original,prefix;
            int blocks=0;
            long payload=0;
            if(generation==0)
            {
                if(tail!=0 || keep!=4096 || log.Metadata!=null)
                    throw new InvalidDataException("首个提交尚未完成，不能确认恢复范围。请保留原件。");
                if(publish)throw new InvalidDataException("工作区只有文件头，尚无完整提交，不能另存恢复副本。");
                original=prefix=WorkspaceReceipt.Capture(log,pin.Stream,identity,null,cancel,relay).Sha256;
            }
            else
            {
                (original,prefix)=WorkspaceRecovery.Scan(pin.Stream,log,keep,cancel,relay);
                if(publish && !original.Equals(expected,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("原工作区完整 SHA-256 与预览不符，请保留原件并重新核对。");
                (blocks,payload)=WorkspaceRecovery.Review(tree,log,keep,cancel,relay);
            }
            var result=new WorkspaceRecoveryResult(identity,generation,log.FileBytes,keep,tail,
                original,prefix,blocks,payload,DeviceRecovery.Warning(generation,tail));
            if(!publish && destination!=null && generation>0)
                WorkspaceFileGuard.PreviewRecoveryAwayFrom(destination,keep,lease.Exclusion);
            // PublishRecovery hashes all bytes again during copying. Do
            // the same for previews: WorkspaceLog.Fingerprint deliberately
            // stays unavailable when there is an uncommitted tail.
            if(!publish)
            {
                string reread=tail==0?WorkspaceReceipt.Capture(log,pin.Stream,identity,original,cancel).Sha256:
                    WorkspaceRecovery.Scan(pin.Stream,log,keep,cancel,null).Original;
                if(reread!=original)throw new IOException("原工作区完整复读摘要不符。");
            }
            return result;
        }

        void Publish(IndexedReview read,WorkspaceRecoveryResult result)=>
            FreshImageFile.PublishRecovery(destination!,result,this,read.Pin.Stream,read.Log,cancel,read.Progress,lease,read.Pin);
    }

    sealed record IndexedReview(Catalog Tree,WorkspaceFileGuard Pin,WorkspaceLog Log,
        IProgress<ScanProgress> Progress,WorkspaceLog? Earlier);

    // Hold the session, verified lease and exclusive read-only source until
    // the review (and any separate publication) has completely finished.
    T InspectClosedJournal<T>(IndexedPartition lease,string workspace,CancellationToken cancel,
        IProgress<ScanProgress>? progress,Func<IndexedReview,T> reviewJournal,Action<IndexedReview,T>? publish,
        Func<FileStream,WorkspaceLog,IProgress<ScanProgress>,WorkspaceLog>? previous=null)
    {
        cancel.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lease);
        lock(gate)
        {
            EnsureCanChange();
            if(maintainingWorkspace || !ReferenceEquals(indexed,lease) || Active is not {} view || Catalog is not {} tree ||
                tree.NeedsAttention || tree.Allocations is not {Complete:true,Conflicts:0,Unchecked:0} ||
                tree.SpaceReview is not {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} review)
                throw new InvalidOperationException("请先用当前会话核对分区索引，选择最新卷并完成空间分配核对。");
            ulong before=revision;
            var state=tree.Access.State;
            void Current(bool cancelable=true)
            {
                if(cancelable)cancel.ThrowIfCancellationRequested();
                EnsureCanChange();
                if(before!=revision || !ReferenceEquals(indexed,lease) || !ReferenceEquals(Active,view) ||
                    !ReferenceEquals(Catalog,tree) || !ReferenceEquals(review,tree.SpaceReview) ||
                    !ReferenceEquals(state,tree.Access.State))
                    throw new InvalidOperationException("核对期间分区、卷或目录状态已改变。");
            }
            maintainingWorkspace=true;
            try
            {
                var relay=new MaintenanceProgress(p=>{Current();progress?.Report(p);Current();});
                string identity=IndexedWorkspaceIdentity(lease,cancel,relay);
                Current();
                using var pin=WorkspaceFileGuard.ExamineAwayFrom(workspace,lease.Exclusion);
                var stamp=pin.RecoveryStamp();
                using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
                using var earlier=previous?.Invoke(pin.Stream,log,relay);
                var read=new IndexedReview(tree,pin,log,relay,earlier);
                var result=reviewJournal(read);
                earlier?.VerifyCommitted(cancel);
                log.VerifyCommitted(cancel);
                if(IndexedWorkspaceIdentity(lease,cancel,relay)!=identity || pin.RecoveryStamp()!=stamp)
                    throw new IOException("原工作区、分区索引或卷目录在核对期间已变化。");
                Current();
                publish?.Invoke(read,result);
                Current(cancelable:publish==null);
                return result;
            }
            finally{maintainingWorkspace=false;}
        }
    }
}
