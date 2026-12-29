using Apfs.Core;
using Apfs.Device;

namespace Apfs.Reader;

/// <summary>The two closed files and the separately saved receipt from a
/// verified disconnect. Only the current volume and a complete log qualify.</summary>
public sealed record DeviceHistoryRequest(DeviceVolume Volume,DeviceWorkspaceReceipt Receipt,
    string PartitionIndex,string Workspace)
{
    internal void Validate(Target target)
    {
        ArgumentNullException.ThrowIfNull(Volume);
        ArgumentNullException.ThrowIfNull(Receipt);
        Volume.Check(target,Volume.VolumeId);
        if(!Receipt.Matches(target,Volume))
            throw new ArgumentException("Choose the volume and device receipt from the same session.");
        DriveRequest.ValidateDeviceWorkspace(Volume.VolumeId,PartitionIndex,Receipt.IndexSha256,
            Workspace,false,Receipt.WorkspaceSha256);
    }
}

public sealed partial class DeviceWorkspaces
{
    /// <summary>Read one earlier state of the local edits. The physical source
    /// stays read-only. Omit generation for the most recent earlier step.</summary>
    public Task<WorkspaceVersion> PreviewEarlierAsync(DeviceHistoryRequest request,long? generation=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        InspectEarlierAsync(request,generation,null,null,cancel,progress);

    /// <summary>Copy the selected step to a new local file, never over the
    /// current journal. Use the returned target digest with the original index.
    /// The old device receipt always refers to the original journal.</summary>
    public Task<WorkspaceVersion> SaveEarlierAsync(DeviceHistoryRequest request,string destination,
        WorkspaceVersion expected,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        return InspectEarlierAsync(request,expected.Generation,destination,expected,cancel,progress);
    }

    async Task<WorkspaceVersion> InspectEarlierAsync(DeviceHistoryRequest request,long? generation,
        string? destination,WorkspaceVersion? expected,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate(target);
        if(generation is <1)throw new ArgumentOutOfRangeException(nameof(generation));
        cancel.ThrowIfCancellationRequested();
        if(expected!=null)
        {
            if(expected.SourceSha256!=request.Receipt.WorkspaceSha256 || expected.Generation>=expected.CurrentGeneration ||
                expected.TargetBytes<3*4096 || expected.TargetBytes%4096!=0 || expected.TargetBytes>=expected.SourceBytes ||
                expected.Changes==null)throw new InvalidDataException("Review this workspace and step again.");
            DeviceRecovery.CheckRequest(request.Workspace,destination,expected.SourceSha256,true);
            // Avoid another device session for a known name collision. The
            // publisher checks again with the actual device exclusion in hand.
            await Task.Run(()=>WorkspaceFileGuard.PreviewWorkspace(destination!,expected.TargetBytes),cancel)
                .ConfigureAwait(false);
        }
        return await ReviewIndexAsync(request.Volume.VolumeId,request.PartitionIndex,request.Receipt.IndexSha256,
            request.Volume,(session,lease)=>session.InspectDeviceHistory(lease,request,generation,destination,expected,
                cancel,progress),expected!=null,cancel,progress).ConfigureAwait(false);
    }
}

public sealed partial class Session
{
    internal WorkspaceVersion InspectDeviceHistory(IndexedPartition lease,DeviceHistoryRequest request,
        long? generation,string? destination,WorkspaceVersion? expected,CancellationToken cancel,
        IProgress<ScanProgress>? progress)
    {
        request.Validate(lease.Binding.Selected);
        request.Volume.Check(lease.Binding);
        if(request.Receipt.IndexSha256!=lease.Source.IndexSha256)
            throw new InvalidDataException("The selected index differs from the device receipt.");
        string digest=request.Receipt.WorkspaceSha256;
        if((destination==null)!=(expected==null) ||
            expected!=null && (generation!=expected.Generation || digest!=expected.SourceSha256))
            throw new InvalidDataException("The selected step no longer matches the device receipt.");
        if(expected!=null)DeviceRecovery.CheckRequest(request.Workspace,destination,digest,true);
        return InspectClosedJournal(lease,request.Workspace,cancel,progress,read=>
        {
            var version=WorkspaceHistory.ReviewEarlier(read.Tree,read.Pin.Stream,read.Log,read.Earlier!,
                digest,expected,cancel,read.Progress);
            if(destination==null)
                WorkspaceReceipt.Capture(read.Log,read.Pin.Stream,version.SourceId,digest,cancel,read.Progress);
            else WorkspaceFileGuard.PreviewRecoveryAwayFrom(destination,version.TargetBytes,lease.Exclusion);
            return version;
        },expected==null?null:Publish,
            (stream,log,relay)=>WorkspaceHistory.OpenEarlier(stream,log,generation,digest,expected,cancel,relay));

        void Publish(IndexedReview read,WorkspaceVersion version)=>
            FreshImageFile.PublishEarlier(destination!,version,this,read.Pin,read.Log,read.Earlier!,cancel,read.Progress,lease);
    }
}
