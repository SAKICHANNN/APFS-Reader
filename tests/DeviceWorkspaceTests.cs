using Apfs.Reader;
using Message=Apfs.Reader.DrivePipe.Message;

namespace Apfs.Tests;

internal static partial class Suite
{
    // No device enumeration, processes or drives. Exact wire round trips.
    public static async Task DeviceWorkspaceTests()
    {
        int before=count;
        static async Task<Message> Wire(Message message)
        {
            using var bytes=new MemoryStream();
            await DrivePipe.Send(bytes,message,default);
            bytes.Position=0;
            return await DrivePipe.Receive(bytes,default);
        }
        var device=MockDevice() with{PartitionNumber=7};
        Guid volume=Guid.NewGuid();
        string index=new('A',64),opening=new('B',64),final=new('C',64);
        var create=new DriveRequest
        {
            Device=device,Volume=volume,Workspace=@"D:\synthetic\work.apfswork",CreateWorkspace=true,
            PartitionIndex=@"D:\synthetic\pin.apfsidx",ExpectedIndex=index.ToLowerInvariant(),Letter='T'
        };
        var reopen=create with{CreateWorkspace=false,ExpectedWorkspace=opening.ToLowerInvariant()};
        var proof=new DeviceWorkspaceProof(device.PartitionId,7,device.Size,index,new('D',64),new('E',64),opening);
        var start=new DriveStatus
        {
            Letter='T',HostPid=5151,SessionId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="device",SourceName=device.ToString(),VolumeId=volume,ContainerId=Guid.NewGuid(),
            VolumeName="example",VolumeSerialNumber=17,Partition=1,VolumeXid=18,Checkpoint=20,
            Capacity=device.Size,WorkspaceBytes=4096,WorkspaceFreeBytes=8192,ReadOnly=false,
            WorkspaceName="work.apfswork",DeviceWorkspace=proof
        };
        var item=new DeviceVolume(device.PartitionId,start.ContainerId,20,volume,18,"example");
        var pin=item.Attach(device,'T',create.PartitionIndex!,index,create.Workspace!,true);
        var bound=(await Wire(new("start",Request:pin))).Request!.Validate(true);
        Require(DeviceWorkspace.Ready(bound,start) && !DeviceWorkspace.Ready(bound,start with{Checkpoint=21}) &&
            !DeviceWorkspace.Ready(bound,start with{VolumeXid=19}) &&
            !DeviceWorkspace.Ready(bound,start with{ContainerId=Guid.NewGuid()}),"all selection fields on wire");
        Reject<ArgumentException>(()=>(item with{PartitionId=Guid.NewGuid()}).Attach(device,'T',
            create.PartitionIndex!,index,create.Workspace!,true),"unrelated device");
        var current=start with{WorkspaceGeneration=2,WorkspaceBytes=20480};
        var detached=current with{WorkspaceSha256=final};
        DeviceReceiptChecks(device,item,detached,create);
        RecentDeviceEditChecks(device,item,start,detached,pin);
        foreach(var x in new[]{create,reopen})
        {
            var validated=x.Validate(false);
            var received=(await Wire(new("start",Request:validated))).Request!.Validate(true);
            Require(received is {Device.HasHardwareToken:false,CheckSpace:true} && received.ExpectedIndex==index &&
                received.ExpectedWorkspace==(x.CreateWorkspace?null:opening),"digest and device handoff");
            Require(DeviceWorkspace.Ready(received,start),"bound prepared status");
            Require(DeviceWorkspace.Ready(received,current)==!x.CreateWorkspace,"new logs begin empty");
        }
        Require((await Wire(new("prepared",start.SessionId,Status:start))).Status==start,"proof in prepared status");
        Require((await Wire(new("detached",start.SessionId,Status:detached))).Status==detached,"detached proof");
        var detach=await Wire(DriveController.DetachRequest(detached));
        Require(detach.Text==DriveController.RequestWorkspaceReceipt && detach.Status==current,
            "never echo a previous receipt");
        foreach(var invalid in new[]{
            create with{PartitionIndex=null},create with{ExpectedIndex=null},create with{ExpectedIndex=""},
            create with{ExpectedIndex=new('0',64)},create with{ExpectedIndex=new('X',64)},
            create with{Workspace=null},create with{Workspace=null,CreateWorkspace=false},
            create with{Device=null,Demo=true},create with{Device=null,Images=[@"D:\synthetic\a.apfs"]},
            create with{ExpectedWorkspace=opening},create with{PartitionIndex="pin.apfsidx"},
            create with{PartitionIndex=@"D:\synthetic\..\pin.apfsidx"},
            create with{PartitionIndex=@"D:\synthetic\foo.apfsidx:pin.apfsidx"},
            create with{PartitionIndex=create.Workspace},create with{Volume=null},create with{Volume=Guid.Empty},
            create with{Device=device with{Size=17L<<40}},create with{ResourceStreams=true},
            create with{AllowPartial=true},create with{Snapshot=1},create with{Checkpoint=20},
            pin with{Checkpoint=null},pin with{ExpectedContainer=Guid.Empty},pin with{ExpectedVolumeXid=null},
            pin with{ExpectedVolumeXid=21},pin with{ExpectedVolumeXid=0},
            create with{Partition=7},create with{NativeBaseSha256=opening},create with{NativeTarget=@"D:\other.apfs"},
            create with{PartitionIndex=null,ExpectedIndex=null},
            reopen with{ExpectedWorkspace=null},reopen with{ExpectedWorkspace=new('G',64)},
            reopen with{ExpectedWorkspace=new('0',64)},reopen with{ExpectedWorkspace=index},
            reopen with{Device=null,Demo=true,PartitionIndex=null,ExpectedIndex=null},
            reopen with{PartitionIndex=null,ExpectedIndex=null,Workspace=null}
        })
        foreach(bool incoming in new[]{true,false})
        {
            bool rejected=false;
            try{invalid.Validate(incoming);}
            catch(Exception error) when(error is ArgumentException or IOException or InvalidDataException){rejected=true;}
            Require(rejected,"reject incomplete or mixed device request");
        }
        foreach(var malformed in new[]{
            current with{DeviceWorkspace=null},current with{DeviceWorkspace=proof with{PartitionId=Guid.Empty}},
            current with{DeviceWorkspace=proof with{PartitionNumber=0}},
            current with{DeviceWorkspace=proof with{PartitionBytes=1}},
            current with{DeviceWorkspace=proof with{IndexSha256=null!}},
            current with{DeviceWorkspace=proof with{IdentitySha256="a"}},
            current with{DeviceWorkspace=proof with{BindingSha256=new('0',64)}},
            current with{DeviceWorkspace=proof with{OpeningWorkspaceSha256=new('Z',64)}},
            current with{SourceKind="image"},current with{ReadOnly=true},
            current with{WorkspaceName=null},current with{WorkspaceGeneration=3},
            current with{WorkspaceBytes=4096},current with{WorkspaceFreeBytes=null},
            current with{VolumeId=Guid.Empty},current with{VolumeXid=21},
            current with{RecoveredTailBytes=1},current with{NativeXid=1},
            current with{NeedsAttention=true},current with{ResourceStreams=true},
            current with{Snapshot=1},current with{WorkspaceSha256=opening}
        })
        {
            Require(!DriveController.ValidReceipt(malformed,false),"no incomplete status");
            var list=await DriveController.InspectDrivesCoreAsync((c,_)=>Task.FromResult(c=='T'?malformed:null));
            Require(list.Count==0 && list.Issues.Count==1,"no query fallback");
        }
        foreach(var altered in new[]{
            current with{DeviceWorkspace=proof with{IndexSha256=final}},
            current with{DeviceWorkspace=proof with{IdentitySha256=final}},
            current with{DeviceWorkspace=proof with{BindingSha256=final}},
            current with{DeviceWorkspace=proof with{OpeningWorkspaceSha256=final}},
            current with{DeviceWorkspace=proof with{PartitionNumber=8}},
            current with{DeviceWorkspace=proof with{PartitionId=Guid.NewGuid()}},
            current with{SourceName="changed"},current with{Partition=7},
            current with{WorkspaceBytes=24576},current with{WorkspaceBytes=24576,WorkspaceGeneration=3},
            current with{StartedUtc=start.StartedUtc.AddSeconds(1)},start
        })Require(!DriveController.SameDrive(current,altered),"no replacement or rollback during detach");
        Require(!DeviceWorkspace.Ready(reopen.Validate(false),current with{DeviceWorkspace=proof with{PartitionNumber=1}}) &&
            !DeviceWorkspace.Ready(reopen.Validate(false),current with{DeviceWorkspace=proof with{IndexSha256=final}}) &&
            !DeviceWorkspace.Ready(reopen.Validate(false),current with{DeviceWorkspace=proof with{OpeningWorkspaceSha256=final}}),
            "prepared must match expected pins and GPT number");
        Require(DriveController.SameDrive(start,detached) && DriveController.ValidReceipt(start,false) &&
            DriveController.ValidReceipt(detached,true),"monotonic complete receipt");
        foreach(var bad in new[]{current,detached with{Errors=1},detached with{WorkspaceSha256=new('0',64)},
            detached with{ActiveReads=1},detached with{OpenReadHandles=1},start with{WorkspaceSha256=final}})
            Require(!DriveController.ValidReceipt(bad,true),"nothing missing or in flight on detach");
        var prepared=await Wire(new("ready",start.SessionId,Status:current));
        Require(DriveController.ActivationResult(start,prepared)==current,"refresh after activation");
        foreach(var invalid in new[]{prepared with{Status=null},prepared with{Id=Guid.NewGuid()},
            prepared with{Status=current with{Errors=1}},prepared with{Status=current with{DeviceWorkspace=null}},
            prepared with{Status=current with{WorkspaceGeneration=0}}})
            Reject<InvalidDataException>(()=>DriveController.ActivationResult(start,invalid),"no stale activation");

        var request=DriveController.DetachRequest(start);
        var offer=await Wire(DriveController.DeviceReleaseOffer(request,current));
        var answer=await Wire(DriveController.AcceptDeviceRelease(start,offer));
        DriveController.ConfirmDeviceRelease(offer,answer,default);
        Require(offer.Status==current && offer.Id!=current.SessionId && offer.Id!=Guid.Empty,
            "fresh release challenge and latest state");
        foreach(var bad in new[]{request with{Id=Guid.Empty},request with{Text=null},request with{Selected=0},
            request with{Status=start with{DeviceWorkspace=null}},request with{Kind="query"}})
            Reject<IOException>(()=>DriveController.DeviceReleaseOffer(bad,current),"strict release request");
        foreach(var bad in new[]{offer with{Status=start with{DeviceWorkspace=null}},offer with{Id=current.SessionId},
            offer with{Kind="detached"},offer with{Status=null},offer with{Selected=1},offer with{Text="unexpected"}})
            Reject<IOException>(()=>DriveController.AcceptDeviceRelease(start,bad),"require matching offer");
        foreach(var bad in new[]{answer with{Status=null},answer with{Status=start},answer with{Id=Guid.NewGuid()},
            answer with{Text="unexpected"},answer with{Kind="ack"}})
            Reject<IOException>(()=>DriveController.ConfirmDeviceRelease(offer,bad,default),"no omitted or stale acknowledgement");
        Reject<OperationCanceledException>(()=>DriveController.ConfirmDeviceRelease(offer,answer,new(true)),
            "expired release offer cannot drain");
        Require(DriveController.DetachCommand(start,true)==request &&
            DriveController.FinalWait(start)==TimeSpan.FromMinutes(15),"same confirmation protocol and deadline");
        DriveStatus Confirm(Stream pipe,Message offered,NativeSteps? progress,CancellationToken token=default)=>
            DriveController.SendDeviceConfirmationAsync(pipe,start,offered,progress,token).GetAwaiter().GetResult();
        foreach(var listener in new NativeSteps?[]{null,new(true)})
        {
            using var channel=new MemoryStream();
            var accepted=Confirm(channel,offer,listener);
            channel.Position=0;
            Require(accepted==current && !DriveController.ValidReceipt(accepted,true) &&
                await DrivePipe.Receive(channel,default)==answer && channel.Position==channel.Length,
                "a confirmation never substitutes for the final receipt");
        }
        var steps=new NativeSteps();
        using(var channel=new MemoryStream())
        {
            Reject<OperationCanceledException>(()=>Confirm(channel,offer,steps,new(true)),"expired before confirm");
            Reject<IOException>(()=>Confirm(channel,offer with{Selected=0},steps),"mixed release and choice");
            Reject<IOException>(()=>Confirm(channel,offer with{Status=detached},steps),"cannot confirm a closed drive");
            Require(channel.Length==0 && steps.Items.Count==0,"no traffic or wait on a refused offer");
            Require(Confirm(channel,offer,steps)==current && steps.Items is [NativeSaveStep.WaitingForDeviceEdits],
                "wait only after sending the accepted state");
        }
        foreach(int part in new[]{1,2})
        {
            using var lost=new DropNotice(part);
            var stopped=new NativeSteps();
            Reject<IOException>(()=>Confirm(lost,offer,stopped),"failed confirmation");
            Require(stopped.Items.Count==0,"no journal wait on a partial write");
        }
        var readOnly=new DriveRequest{Device=device,Volume=volume}.Validate(false);
        Require(DeviceWorkspace.Ready(readOnly,start with{ReadOnly=true,DeviceWorkspace=null,WorkspaceName=null}),
            "legacy device path stays read-only");
        Console.WriteLine($"PASS  {count-before} device workspace request, proof, inventory and receipt checks");
    }
}
