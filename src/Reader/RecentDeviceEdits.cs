using Apfs.Device;

namespace Apfs.Reader;

/// <summary>Shortcuts for one foreground manager. Only the initiating window
/// can associate a confirmed connect and disconnect with a local file path.
/// Never persist these associations or search the disk for a matching name.</summary>
public sealed class RecentDeviceEdits
{
    sealed record Opening(Target Device,string Path,string Index,long Generation,DriveStatus Latest);
    sealed record Saved(Target Device,string Path,string Index,DeviceWorkspaceReceipt Receipt);
    readonly Dictionary<Guid,Opening> pending=[];
    readonly Dictionary<Guid,Saved> saved=[];

    public void Clear()
    {
        saved.Clear();
        pending.Clear();
    }

    // Invalidate the old suggestion even if a later connection is canceled
    // or its status cannot be verified. Do not fall back to an earlier edit.
    public void Forget(Guid partition)
    {
        saved.Remove(partition);
        pending.Remove(partition);
    }

    /// <summary>Call with the exact request and reply after StartAsync.</summary>
    public bool Started(DriveRequest request,DriveStatus started)
    {
        if(request.Device is not {} device)return false;
        Forget(device.PartitionId);
        if(!device.HasHardwareToken || request.Volume is not {} id || request.Workspace is not {} path ||
            request.Checkpoint==null || request.ExpectedContainer==null || request.ExpectedVolumeXid==null ||
            request.Letter!=started.Letter || !request.CheckSpace || !DeviceWorkspace.Ready(request,started) ||
            !DriveController.ValidReceipt(started,false))
            return false;
        try
        {
            _=request.Validate(false);
            // A fresh guided workspace always has its companion. A verified
            // reopen may use a different index path after a move or Save As.
            string companion=DeviceWorkspaces.CompanionIndex(id,path);
            if(request.PartitionIndex==null || request.CreateWorkspace && companion!=request.PartitionIndex)return false;
        }
        catch(Exception e) when(e is IOException or ArgumentException or InvalidDataException){return false;}
        pending.Add(device.PartitionId,new(device,path,request.PartitionIndex,started.WorkspaceGeneration,started));
        return true;
    }

    /// <summary>Forget edits superseded by another session. Absence of a
    /// drive is never treated as evidence that it was closed successfully.</summary>
    public void Observe(IReadOnlyList<DriveStatus> current)
    {
        foreach(var drive in current)
            if(drive.DeviceWorkspace is {} proof)saved.Remove(proof.PartitionId);
        foreach(var (id,opening) in pending.ToArray())
        {
            var live=current.Where(d=>d.DeviceWorkspace?.PartitionId==id).ToArray();
            if(live.Length!=1 || !DriveController.SameConnection(opening.Latest,live[0]) ||
                live[0].Errors!=0 || !DriveController.ValidReceipt(live[0],false))
                pending.Remove(id);
            else pending[id]=opening with{Latest=live[0]};
        }
    }

    /// <summary>Only an acknowledged disconnect can supply a new receipt.</summary>
    public bool Closed(DriveStatus ended)
    {
        if(ended.DeviceWorkspace is not {} proof)return false;
        saved.Remove(proof.PartitionId);
        if(!pending.Remove(proof.PartitionId,out var open) ||
            !DriveController.SameConnection(open.Latest,ended) || !DriveController.ValidReceipt(ended,true) ||
            proof.IndexSha256==ended.WorkspaceSha256 ||
            (ended.WorkspaceGeneration==open.Generation)!=
                (ended.WorkspaceSha256==proof.OpeningWorkspaceSha256))
            return false;
        saved.Add(proof.PartitionId,new(open.Device,open.Path,open.Index,DeviceWorkspaceReceipt.Capture(ended)));
        return true;
    }

    /// <summary>Look up a selection after reading the current volume list.
    /// The worker still verifies the complete source, index and journal.</summary>
    public DeviceWorkspaceReceipt? Recall(Target device,DeviceVolume selected,out string workspace)
    {
        var value=Recall(device,selected,out workspace,out var index);
        // A caller that only knows the changes path must never guess a
        // matching companion for a pair that was opened separately.
        if(value==null || Path.ChangeExtension(workspace,".apfsidx")==index)return value;
        workspace="";
        return null;
    }

    /// <summary>Both paths come from the same verified connection and stay in
    /// this window. A failed identity check releases neither path.</summary>
    public DeviceWorkspaceReceipt? Recall(Target device,DeviceVolume selected,out string workspace,out string index)
    {
        workspace=index="";
        if(!saved.TryGetValue(device.PartitionId,out var last) ||
            device.DiskNumber is <0 or >65535 || !device.HasHardwareToken ||
            !last.Device.Matches(device with{DiskNumber=last.Device.DiskNumber}) ||
            !last.Receipt.Matches(device,selected))return null;
        workspace=last.Path;
        index=last.Index;
        return last.Receipt;
    }
}
