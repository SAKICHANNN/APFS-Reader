using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void RecentDeviceEditChecks(Target device,DeviceVolume volume,DriveStatus start,DriveStatus end,
        DriveRequest pin)
    {
        int before=count;
        var history=new RecentDeviceEdits();
        string log=pin.Workspace!;
        var request=pin with{PartitionIndex=DeviceWorkspaces.CompanionIndex(volume.VolumeId,log)};
        bool Empty()=>history.Recall(device,volume,out var path)==null && path=="";
        Require(Empty() && !history.Closed(end),"another window cannot supply a path");
        foreach(var bad in new[]{pin,request with{ExpectedContainer=null},request with{Volume=null},
            request with{Device=device with{HardwareToken=null}},request with{Letter='W'},
            request with{ExpectedIndex=new('D',64)},request with{Checkpoint=start.Checkpoint+1},
            request with{ExpectedVolumeXid=start.VolumeXid+1},request with{CheckSpace=false},
            request with{PartitionIndex=null},request with{Workspace=@"D:\synthetic\other.apfswork"},
            request with{Snapshot=9},request with{Demo=true},request with{Images=[log]}})
            Require(!history.Started(bad,start) && !history.Closed(end) && Empty(),"unrelated start");
        foreach(var bad in new[]{start with{Errors=1},start with{WorkspaceGeneration=1},end,
            start with{DeviceWorkspace=null},start with{SessionId=Guid.Empty},start with{ReadOnly=true}})
            Require(!history.Started(request,bad) && !history.Closed(end) && Empty(),"unverified connection");
        foreach(var bad in new[]{end with{Errors=1},end with{ActiveReads=1},end with{OpenReadHandles=1},
            end with{WorkspaceSha256=null},end with{WorkspaceSha256=pin.ExpectedIndex},
            end with{WorkspaceSha256=start.DeviceWorkspace!.OpeningWorkspaceSha256},
            end with{SessionId=Guid.NewGuid()},end with{HostPid=end.HostPid+1},end with{VolumeSerialNumber=22},
            end with{DeviceWorkspace=start.DeviceWorkspace with{IdentitySha256=new('F',64)}},
            end with{WorkspaceName="other.apfswork"},start with{WorkspaceSha256=end.WorkspaceSha256}})
            Require(history.Started(request,start) && !history.Closed(bad) && Empty() &&
                !history.Closed(end),"never retry with a stale close after uncertainty");

        var live=end with{WorkspaceSha256=null};
        foreach(var current in new DriveStatus[][]{[],[live,live],[live with{Errors=1}],
            [live with{Letter='V'}],[live with{SessionId=Guid.NewGuid()}]})
        {
            Require(history.Started(request,start),"start before disconnect");
            history.Observe(current);
            Require(!history.Closed(end) && Empty(),"lost or conflicting connection");
        }
        Require(history.Started(request,start),"capture before observing edits");
        history.Observe([live]);
        Require(!history.Closed(end with{WorkspaceGeneration=1,WorkspaceBytes=12288}) && Empty(),
            "earlier than the last observed revision");
        Require(history.Started(request,start) && Empty(),"no suggestion from a live session");
        history.Observe([live]);
        Require(history.Closed(end),"clean end");
        history.Observe([]);
        var moved=device with{DiskNumber=device.DiskNumber+1,WindowsDriveLetter='Q'};
        var receipt=history.Recall(moved,volume with{Name="Changed label"},out var path);
        Require(path==log && receipt?.Encode()==DeviceWorkspaceReceipt.Capture(end).Encode() &&
            receipt.Reopen(moved,volume.VolumeId,'Z',request.PartitionIndex!,log) is
            {CheckSpace:true,CreateWorkspace:false,Letter:'Z'} next && next.Device==moved &&
            next.ExpectedWorkspace==end.WorkspaceSha256 && next.ExpectedIndex==request.ExpectedIndex,
            "new disk number and letter, same hardware and complete journal pins");
        foreach(var other in new[]{device with{DiskNumber=-1},device with{DiskId=Guid.NewGuid()},
            device with{PartitionNumber=1},device with{PartitionId=Guid.NewGuid()},device with{Sector=4096},
            device with{Offset=device.Offset+4096},device with{Size=device.Size+4096},
            device with{HardwareToken=null},device with{HardwareToken=device.HardwareToken+"0"}})
            Require(history.Recall(other,volume,out var stale)==null && stale=="","wrong disk never exposes a path");
        foreach(var other in new[]{volume with{Checkpoint=21},volume with{VolumeXid=19},
            volume with{VolumeId=Guid.NewGuid()},volume with{ContainerId=Guid.NewGuid()},
            volume with{PartitionId=Guid.NewGuid()}})
            Require(history.Recall(device,other,out var stale)==null && stale=="","wrong volume or version");
        Require(System.Text.Json.JsonSerializer.Serialize(history)=="{}","no history in public status");
        history.Forget(device.PartitionId);
        Require(Empty(),"new attempt clears prior suggestion");
        var previous=receipt!.Reopen(device,volume.VolumeId,start.Letter,request.PartitionIndex!,path);
        var reopened=live with{SessionId=Guid.NewGuid(),
            DeviceWorkspace=live.DeviceWorkspace! with{OpeningWorkspaceSha256=end.WorkspaceSha256!}};
        Require(history.Started(previous,reopened) && history.Closed(reopened with{WorkspaceSha256=end.WorkspaceSha256}) &&
            !Empty(),"unchanged reopened journal still matches");
        history.Observe([live]);
        Require(Empty(),"another session supersedes this window");
        Require(history.Started(request,start) && history.Closed(start with{
            WorkspaceSha256=start.DeviceWorkspace!.OpeningWorkspaceSha256}) && !Empty(),"empty clean workspace");
        string otherIndex=Path.Combine(Path.GetDirectoryName(log)!,"Earlier","Source.apfsidx");
        var branch=previous with{PartitionIndex=otherIndex};
        bool NoPair()=>history.Recall(device,volume,out var w,out var i)==null && w=="" && i=="";
        Require(history.Started(branch,reopened) && NoPair() &&
            history.Closed(reopened with{WorkspaceSha256=end.WorkspaceSha256}) && Empty(),
            "separate index unavailable to a workspace-only caller");
        Require(history.Recall(moved,volume,out var file,out var index)==history.Recall(device,volume,out _,out _) &&
            file==log && index==otherIndex,"same exact pair across a disk number change");
        Require(history.Recall(device with{DiskId=Guid.NewGuid()},volume,out var wrong,out var hidden)==null &&
            wrong=="" && hidden=="","no paths for another disk");
        Require(System.Text.Json.JsonSerializer.Serialize(history)=="{}","do not serialize either path");
        history.Clear();
        Require(Empty() && NoPair(),"no suggestions after closing this manager");
        Console.WriteLine($"PASS  {count-before} same-window device edit checks");
    }
}
