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
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate(target);
        if(generation is <1)throw new ArgumentOutOfRangeException(nameof(generation));
        return ReviewIndexAsync(request.Volume.VolumeId,request.PartitionIndex,request.Receipt.IndexSha256,
            request.Volume,(session,lease)=>session.PreviewDeviceHistory(lease,request,generation,cancel,progress),
            false,cancel,progress);
    }
}

public sealed partial class Session
{
    internal WorkspaceVersion PreviewDeviceHistory(IndexedPartition lease,DeviceHistoryRequest request,
        long? generation,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        request.Validate(lease.Binding.Selected);
        request.Volume.Check(lease.Binding);
        if(request.Receipt.IndexSha256!=lease.Source.IndexSha256)
            throw new InvalidDataException("The selected index differs from the device receipt.");
        string digest=request.Receipt.WorkspaceSha256;
        return InspectClosedJournal(lease,request.Workspace,cancel,progress,read=>
        {
            var version=WorkspaceHistory.ReviewEarlier(read.Tree,read.Pin.Stream,read.Log,read.Earlier!,
                digest,null,cancel,read.Progress);
            WorkspaceReceipt.Capture(read.Log,read.Pin.Stream,version.SourceId,digest,cancel,read.Progress);
            return version;
        },null,(stream,log,relay)=>WorkspaceHistory.OpenEarlier(stream,log,generation,digest,null,cancel,relay));
    }
}
