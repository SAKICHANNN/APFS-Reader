using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Message=Apfs.Reader.DrivePipe.Message;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void CheckLocalConnection(CreatedLocalDrive created)
    {
        const long cap=32L<<30,wide=11_318_484_975;
        string workspace=created.Workspace,starter=created.Starter.Path,initial=created.InitialWorkspaceSha256;
        var request=LocalDrives.Connection(workspace,'R').Validate(false);
        var ordinary=request with{LocalDrive=false};
        static Message Wire(Message value)
        {
            using var buffer=new MemoryStream();
            DrivePipe.Send(buffer,value,default).GetAwaiter().GetResult();
            buffer.Position=0;
            return DrivePipe.Receive(buffer,default).GetAwaiter().GetResult();
        }
        Guid nonce=Guid.NewGuid();
        var hello=Wire(ImageWorkspaceOpen.Begin(nonce,request,false,initial));
        Require(hello.Kind=="open-local-drive-v2","capacity-aware startup");
        var decoded=ImageWorkspaceOpen.Parse(hello,nonce,out var opening);
        Require(opening==initial && decoded.LocalDrive && decoded.Letter=='R' && decoded.Images.Single()==starter &&
            decoded.Workspace==workspace && decoded.Partition==1 && decoded.CheckSpace &&
            !decoded.CreateWorkspace && !decoded.AllowPartial,"bounded local drive handshake");
        Reject<ArgumentException>(()=>ImageWorkspaceOpen.Begin(nonce,request,false,null),"never unchecked");
        Reject<ArgumentException>(()=>ImageWorkspaceOpen.Begin(nonce,request,true,initial),"never read-only choice");
        foreach(var invalid in new[]{hello with{Kind=ImageWorkspaceOpen.Kind},hello with{Text=null},
            hello with{Request=ordinary},hello with{Kind="start",Text=null},hello with{Kind="open-local-drive"}})
            Reject<InvalidDataException>(()=>ImageWorkspaceOpen.Parse(invalid,nonce,out _),"mode downgrade");
        foreach(var invalid in new[]{request with{Images=[starter+".apfs"]},request with{CheckSpace=false},
            request with{Partition=2},request with{Checkpoint=3},request with{Snapshot=2},
            request with{CreateWorkspace=true},request with{ResourceStreams=true},request with{AllowPartial=true},
            request with{NativeTarget=starter},request with{ExpectedIndex=initial},request with{Volume=Guid.NewGuid()}})
            Reject<ArgumentException>(()=>invalid.Validate(true),"reject a conflicting local selection");

        var status=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=11,StartedUtc=DateTimeOffset.UtcNow,Letter='R',LocalDrive=true,
            SourceKind="image",SourceName=Path.GetFileName(starter),VolumeName=created.Starter.Label,
            VolumeSerialNumber=12,ContainerId=created.Starter.ContainerId,VolumeId=created.Starter.VolumeId,
            VolumeXid=1,Partition=1,Checkpoint=1,ReadOnly=false,WorkspaceName=Path.GetFileName(workspace),
            Capacity=4<<20,WorkspaceBytes=4096,WorkspaceFreeBytes=cap
        };
        PreviewHandshake(workspace,status,initial,Wire);
        var ack=Wire(new("prepared",status.SessionId,Status:status,Text:initial));
        Require(ImageWorkspaceOpen.Confirmed(ack,initial) && LocalDrives.Ready(request,ack.Status!) &&
            DriveController.ValidReceipt(status,false) && !LocalDrives.Ready(ordinary,status) &&
            !LocalDrives.Ready(request,status with{LocalDrive=false}) &&
            !DriveController.SameConnection(status,status with{LocalDrive=false}),"positive mode acknowledgement");
        foreach(var bad in new[]{status with{Capacity=cap},status with{Checkpoint=2},status with{ReadOnly=true},
            status with{WorkspaceFreeBytes=cap+1},status with{SourceName="different.apfs"},
            status with{WorkspaceGeneration=1},status with{RecoveredTailBytes=4096},status with{PublishedWorkspace=true}})
            Require(!LocalDrives.Ready(request,bad) && !DriveController.ValidReceipt(bad,false),"invalid local status");

        using var session=Session.Image(starter);
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        session.CheckSpace();
        string id=session.WorkspaceIdentity();
        long room=64L<<30;
        WorkspaceTree Prepare(WorkspaceLog log,string digest)
        {
            var tree=new WorkspaceTree(catalog,log,()=>room);
            string? observed=ImageWorkspaceOpen.Observe(log,digest,default);
            LocalDrives.Bind(request,session,tree,observed,default);
            return tree;
        }
        var profile=new LocalDriveChecks(Path.GetDirectoryName(workspace)!);
        string next;
        DriveStatus firstEnd;
        using(var pin=WorkspaceFileGuard.Open(workspace,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        {
            var tree=Prepare(log,initial);
            var fs=new WorkspaceFileSystem(tree,42,new MountCounters(),error=>throw new Exception(error));
            void Space(long expected)
            {
                Require(fs.GetVolumeInfo(out var info)==0 && LocalDrives.Remaining(tree)==expected &&
                    info.TotalSize==cap && info.FreeSize==(ulong)expected,"one capacity for the manager and Windows");
                Require(DecodeVolumeLabel(info)==MountLabel.Editable(created.Starter.Label,false,MountRuntime.EnglishLabels),
                    "a quota alone is not live publication");
            }
            SparseExport Estimate(long image)
            {
                long generation=tree.Generation,bytes=tree.StoredBytes;
                string? digest=log.Fingerprint;
                var size=FreshWorkspace.MeasureLocal(tree,generation,bytes,default);
                Require(size.Length==image && size.Prefix>0 && size.Prefix<=image &&
                    size.Prefix%(4L<<20)==0 && tree.Generation==generation && tree.StoredBytes==bytes &&
                    log.Fingerprint==digest,"exact layout estimate without changing the journal");
                return size;
            }
            DriveStatus Inventory(int items)
            {
                var sampled=LocalDrives.Sample(status,new MountCounters(),log,tree);
                var reply=Wire(new("state",sampled.SessionId,Status:sampled,Text:LocalDrives.Inventory(sampled)));
                var received=LocalDrives.ReadInventory(reply.Status!,reply.Text);
                Require(sampled.LocalCapacityBytes==cap && reply.Status!.LocalCapacityBytes==null &&
                    sampled.LocalItemCount==items && received==sampled && reply.Status!.LocalItemCount==null &&
                    LocalDrives.ReadInventory(received,null).LocalItemCount==null && received.WorkspaceGeneration==log.Generation &&
                    received.WorkspaceFreeBytes==LocalDrives.Remaining(tree),"inventory round trip without a new status field");
                Require(DriveController.SameConnection(received,status) &&
                    sampled.SampleWorkspace(new MountCounters(),log,0,true) is {LocalItemCount:null,LocalCapacityBytes:null},
                    "count is neither identity nor receipt");
                return received;
            }
            Space(cap);
            var empty=Inventory(0);
            Require(LocalDrives.Inventory(empty with{LocalDrive=false})==null &&
                LocalDrives.ReadInventory(status with{LocalDrive=false},"local-items-v1/0").LocalItemCount==null,
                "no local counts for other drives");
            var old=status with{WorkspaceFreeBytes=16L<<30};
            var small=LocalDrives.ReadInventory(old,"local-items-v1/0");
            Require(small is {LocalItemCount:0,LocalCapacityBytes:16L<<30} &&
                LocalDrives.ReadInventory(small,null) is {LocalItemCount:null,LocalCapacityBytes:null} &&
                DriveController.SameConnection(status,small) && LocalDrives.Valid(small) &&
                !LocalDrives.Valid(small with{WorkspaceFreeBytes=cap}) &&
                !LocalDrives.Valid(small with{LocalCapacityBytes=24L<<30}),
                "old host retains its capacity without changing identity");
            Reject<InvalidDataException>(()=>LocalDrives.ReadInventory(status,"local-items-v1/0"),"old host over budget");
            Reject<InvalidDataException>(()=>LocalDrives.ReadInventory(small,"local-items-v2/0"),"conflicting inventory");
            foreach(var invalid in new[]{"","1","local-items-v2/1","local-items-v2/01","local-items-v2/-1",
                "local-items-v2/ 0","local-items-v2/0\0","local-items-v2/32769","local-items-v2/999999","local-items-v3/0"})
                Reject<InvalidDataException>(()=>LocalDrives.ReadInventory(empty,invalid),"unavailable or invalid count");
            Require(Estimate(4L<<20).Prefix==4L<<20,"empty drive estimate");
            Reject<OperationCanceledException>(()=>FreshWorkspace.MeasureLocal(tree,0,4096,new(true)),"canceled estimate");
            var live=new WorkspaceFileSystem(tree,43,new MountCounters(),error=>throw new Exception(error),publish:_=>{});
            Require(live.GetVolumeInfo(out var native)==0 &&
                DecodeVolumeLabel(native)==MountLabel.Editable(created.Starter.Label,true,MountRuntime.EnglishLabels),
                "publishing drives retain their distinct label");
            room=200L<<20;
            Require(tree.ReportedFreeBytes is >0 and <(54L<<20),"journal limit before drive quota");
            Space(tree.ReportedFreeBytes);
            room=64L<<30;
            var node=tree.Create(@"\Movie.bin",false,0);
            Space(cap-4096);
            var withFile=Inventory(1);
            Require(LocalDrives.ReadInventory(withFile,"local-items-v2/32768").LocalItemCount==LocalDrives.MaxEntries,
                "item cap included");
            Reject<InvalidDataException>(()=>LocalDrives.ReadInventory(withFile,"local-items-v2/32769"),"over item cap");
            Reject<IOException>(()=>FreshWorkspace.MeasureLocal(tree,0,4096,default),"stale empty estimate");
            Reject<IOException>(()=>FreshWorkspace.MeasureLocal(tree,tree.Generation,4096,default),"wrong journal size");
            long before=tree.StoredBytes;
            Reject<WorkspaceRefused>(()=>tree.Resize(node,LocalDrives.MaxFileBytes+1),"one byte above the file budget");
            Require(!tree.Failed && tree.StoredBytes==before && node.Length==0,"no append after refusal");
            tree.Resize(node,LocalDrives.MaxFileBytes);
            Space(0);
            Require(Estimate(64L<<30).Prefix>cap,"largest file requires the larger standalone layout");
            before=tree.StoredBytes;
            long generation=tree.Generation;
            Reject<WorkspaceRefused>(()=>tree.Write(node,node.Length,[1]),"append one byte to full drive");
            Require(tree.StoredBytes==before && tree.Generation==generation && !tree.Failed &&
                node.Length==LocalDrives.MaxFileBytes,"full-drive append refused without mutation");
            tree.Resize(node,wide);
            tree.Write(node,wide-3,[7,8,9]);
            Space(cap-4096-wide-17);
            long budget=Estimate(16L<<30).Prefix;
            Require(budget>wide && budget<wide+(128L<<20),"full sparse length including holes, bounded overhead");
            long stale=tree.Generation;
            tree.Write(node,wide-3,[7,8,9]);
            Require(!fs.DrainRevision(default,stale) && fs.GetVolumeInfo(out _)==0,
                "a late write leaves the drive active");
            Reject<OperationCanceledException>(()=>fs.DrainRevision(new(true),tree.Generation),"cancel before drain");
            Require(fs.GetVolumeInfo(out _)==0,"still active after canceled drain");
            next=log.Fingerprint!;
            firstEnd=status with{WorkspaceGeneration=tree.Generation,WorkspaceBytes=tree.StoredBytes,
                WorkspaceFreeBytes=LocalDrives.Remaining(tree),WorkspaceSha256=next};
            Require(next!=initial && next.Length==64 && tree.StoredBytes<1<<20,"sparse test stayed bounded");
        }
        using(var pin=WorkspaceFileGuard.Open(workspace,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
            Reject<InvalidDataException>(()=>Prepare(log,initial),"initial check expires after an edit");

        profile.Remember(workspace,initial,status,firstEnd);
        var firstCheck=profile.Recall(workspace)!;
        Require(firstCheck.WorkspaceSha256==next,"saved check for a real sparse workspace");
        const int end=5<<20;
        string final;
        DriveStatus measured;
        SparseExport plan;
        using(var pin=WorkspaceFileGuard.Open(workspace,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        {
            var tree=Prepare(log,firstCheck.WorkspaceSha256);
            var node=tree.Find(@"\Movie.bin")!;
            var tail=new byte[4];
            Require(node.Length==wide && tree.Read(node,wide-4,tail)==4 &&
                tail.AsSpan().SequenceEqual(new byte[]{0,7,8,9}),"reconnect with a wide sparse tail");
            tree.Resize(node,end+3);
            tree.Write(node,end,[10,11,12]);
            measured=status with{WorkspaceGeneration=tree.Generation,WorkspaceBytes=tree.StoredBytes,
                WorkspaceFreeBytes=LocalDrives.Remaining(tree)};
            plan=FreshWorkspace.MeasureLocal(tree,tree.Generation,tree.StoredBytes,default);
            var fs=new WorkspaceFileSystem(tree,42,new MountCounters(),error=>throw new Exception(error));
            Require(fs.DrainRevision(default,measured.WorkspaceGeneration) && fs.GetVolumeInfo(out _)!=0 &&
                tree.Generation==measured.WorkspaceGeneration && tree.StoredBytes==measured.WorkspaceBytes,
                "the matching revision drains exactly once");
            final=log.Fingerprint!;
        }
        var restart=firstEnd with{SessionId=Guid.NewGuid(),WorkspaceSha256=null};
        profile.Remember(workspace,next,restart,measured with{SessionId=restart.SessionId,WorkspaceSha256=final});
        using(var pin=WorkspaceFileGuard.Open(workspace,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        {
            var retained=profile.Recall(workspace)!;
            var verified=Prepare(log,retained.WorkspaceSha256);
            var last=new byte[3];
            Require(retained.WorkspaceSha256==final && verified.Generation==measured.WorkspaceGeneration &&
                verified.Read(verified.Find(@"\Movie.bin")!,end,last)==3 && last.AsSpan().SequenceEqual(new byte[]{10,11,12}),
                "reconnect from latest saved check after another session");
        }
        string output=Path.Combine(Path.GetDirectoryName(workspace)!,"Saved.apfs");
        Reject<InvalidDataException>(()=>NativeImages.SaveFitted(starter,workspace,output,true,next),"stale export");
        Require(!File.Exists(output),"no output on stale export");
        var receipt=LocalHandoff(status,measured,plan,starter,workspace,final,output);
        Reject<ArgumentException>(()=>NativeImages.SaveDetached(receipt,output,4),"no forced size on retry");
        var saved=NativeImages.SaveDetached(receipt,output);
        Require(saved.Files==1 && saved.DataBytes==end+3 && saved.WorkspaceSha256==final &&
            saved.Bytes==plan.Length && saved.VolumeId!=created.Starter.VolumeId &&
            File.GetAttributes(output).HasFlag(FileAttributes.SparseFile),"fitted sparse standalone export");
        using var other=Session.Image(output);
        var open=other.Inspect(other.Layout.Single());
        var result=other.Read(open.Selection.Volumes.Single());
        var bytes=new byte[end+3];
        result.Read(result.Root.Children.Single(),0,bytes);
        Require(!bytes.AsSpan(0,end).ContainsAnyExcept((byte)0) &&
            bytes.AsSpan(end).SequenceEqual(new byte[]{10,11,12}),"standalone exact payload");
        DetachedLocalCopies(created,next,final,measured.WorkspaceGeneration,bytes);
        WorkspaceCalls.LocalNames(session,request,id,final);
    }
}
