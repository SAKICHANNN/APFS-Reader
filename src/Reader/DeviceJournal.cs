using Apfs.Device;
using Apfs.Mount;

namespace Apfs.Reader;

// Owned by the same host that holds the helper, index and log. Full inventory
// checks run on lifecycle transitions, never under a WinFsp callback lock.
internal sealed class DeviceJournal(IndexedPartition lease,WorkspaceFileGuard pin,
    WorkspaceLog journal,DeviceWorkspaceProof proof)
{
    internal WorkspaceFileGuard Pin=>pin;
    internal WorkspaceLog Log=>journal;
    internal DeviceWorkspaceProof Proof=>proof;

    // A failed report may arrive after the last read, while ownership is
    // still here. Join the producer before releasing either exclusive handle.
    internal static async Task<DeviceJournal> OpenAsync(Session session,IndexedPartition lease,DriveRequest request,
        Func<string,Task> report,CancellationToken cancel)
    {
        DeviceJournal? result=null;
        try
        {
            await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                result=Open(session,lease,request,token,meter)).ConfigureAwait(false);
            return result!;
        }
        catch
        {
            if(result!=null)
            {
                try{result.Log.Dispose();}
                finally{result.Pin.Dispose();}
            }
            throw;
        }
    }

    internal static DeviceJournal Open(Session session,IndexedPartition lease,DriveRequest request,
        CancellationToken cancel=default,NativeVolumes.PreparationMeter? meter=null)
    {
        var r=request.Validate(true);
        var selected=lease.Binding.Selected;
        if(r.Device==null || !Matches(r.Device,selected) || r.PartitionIndex==null ||
            r.ExpectedIndex!=lease.Source.IndexSha256 || r.Volume!=lease.Binding.VolumeId ||
            r.Checkpoint!=null && (r.Checkpoint!=lease.Binding.CheckpointXid ||
                r.ExpectedContainer!=lease.Binding.ContainerId || r.ExpectedVolumeXid!=lease.Binding.VolumeXid) ||
            !r.CheckSpace || r.Workspace==null)
            throw new InvalidDataException("设备、卷与已核对的索引不匹配。");
        string identity=session.IndexedWorkspaceIdentity(lease,cancel);
        cancel.ThrowIfCancellationRequested();
        var held=WorkspaceFileGuard.OpenAwayFrom(r.Workspace,r.CreateWorkspace,lease.Exclusion);
        try
        {
            void VerifyWrite()
            {
                held.VerifyPinnedDestination();
                if(lease.Source.InterruptionReason is {} reason)throw new IOException(reason);
            }
            var log=new WorkspaceLog(held.Stream,identity,r.CreateWorkspace,cancel,VerifyWrite);
            try
            {
                if(log.RecoveredTailBytes!=0)
                    throw new InvalidDataException("本地工作区有未完成的尾部。请保留原件，不能直接在其后追加。");
                log.StartFingerprint(cancel,r.CreateWorkspace?null:meter?.Track(NativePreparationStep.CheckingEdits));
                if(log.Fingerprint is not {} opening ||
                    (r.CreateWorkspace?log.Generation!=0 || log.FileBytes!=4096:opening!=r.ExpectedWorkspace))
                    throw new InvalidDataException("工作区摘要与预存的卸载回执不符。请检查是否打开了较旧的副本。");
                var proof=new DeviceWorkspaceProof(selected.PartitionId,selected.PartitionNumber,selected.Size,
                    r.ExpectedIndex!,lease.Binding.Fingerprint,identity,opening);
                var bound=new DeviceJournal(lease,held,log,proof);
                bound.Revalidate(cancel);
                return bound;
            }
            catch{log.Dispose();throw;}
        }
        catch{held.Dispose();throw;}
    }

    // A request received over the authenticated pipe has no process-local
    // token. ProveDevice already matched its hardware proof on both peers.
    internal static bool Matches(Target requested,Target live)=>live.HasHardwareToken &&
        requested.Matches(requested.HasHardwareToken?live:live with{HardwareToken=null});

    internal void Revalidate(CancellationToken cancel=default)
    {
        lease.Revalidate(cancel);
        pin.VerifyPinnedDestination();
        if(lease.Source.InterruptionReason is {} reason)throw new IOException(reason);
        if(!journal.Owns(pin.Stream) || journal.Faulted || journal.SourceIdentity!=proof.IdentitySha256)
            throw new IOException("分区和本地工作区的绑定已失效。");
        cancel.ThrowIfCancellationRequested();
    }

    internal void VerifyFinal(DriveStatus prepared,DriveStatus end)
    {
        if(end.DeviceWorkspace!=proof || !DriveController.ValidReceipt(end,true) ||
            !DriveController.SameDrive(prepared,end) || end.WorkspaceSha256 is not {} digest ||
            end.WorkspaceGeneration!=journal.Generation || end.WorkspaceBytes!=journal.FileBytes)
            throw new IOException("本次设备工作区的卸载信息不完整。请保留工作区。");
        Revalidate();
        journal.FlushCommitted();
        journal.VerifyCommitted(expectedFingerprint:digest);
        Revalidate();
    }
}
