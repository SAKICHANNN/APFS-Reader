using Apfs.Reader;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;
internal static partial class Suite
{
    sealed class DropNotice(int failureAt):MemoryStream
    {
        int writes;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data,CancellationToken token=default)
        {
            if(++writes==failureAt)throw new IOException("synthetic launch manager closed");
            return base.WriteAsync(data,token);
        }
    }

    public static void NativePreparationTests()
    {
        int before=count;
        string root=PrivatePartitionFolder();
        const long bytes=4L<<20;
        foreach(int sector in new[]{0,512,4096})
        {
            var disk=sector==0?null:NativeDiskLayout.New(sector,bytes);
            string path=Path.Combine(root,"work-"+sector+(disk==null?".apfs":".img"));
            string workspace=NativeVolumes.WorkspacePath(path);
            void Prepare()=>NativeVolumes.PreviewPreparation(path,workspace,bytes,disk);
            Prepare();
            Require(!File.Exists(path) && !File.Exists(workspace),"no files on successful preview");
            using(var f=new FileStream(workspace,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.WriteByte(72);
            Reject<IOException>(Prepare,"late journal conflict");
            Require(!File.Exists(path) && File.ReadAllBytes(workspace) is [72],"journal byte preserved");
            string taken=Path.Combine(root,"other-"+Path.GetFileName(path));
            using(var f=new FileStream(taken,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.WriteByte(73);
            Reject<IOException>(()=>NativeVolumes.PreviewPreparation(taken,NativeVolumes.WorkspacePath(taken),bytes,disk),
                "late output conflict");
            Require(!File.Exists(NativeVolumes.WorkspacePath(taken)) && File.ReadAllBytes(taken) is [73],
                "existing output preserved");
        }
        const long wide=64L<<30;
        const long needed=81_032_683_520;
        string selected=Path.Combine(root,"recordings.apfs");
        Require(NativeVolumes.MinimumFreeBytes(65536)==needed &&
            NativeVolumes.MinimumPreparationBytes(wide)==needed-(128L<<20),
            "starter allowance is not reused for the working image");
        Require(FreshImageFile.SparseStage(wide) && FreshImageFile.SparseStage(16L<<30) &&
            !FreshImageFile.SparseStage(4L<<30),"qualified sparse stage sizes");
        Reject<ArgumentException>(()=>NativeVolumes.MinimumDiskFreeBytes(65536),"no 64 GiB GPT drive");
        long free=new DriveInfo(root[..3]).AvailableFreeSpace;
        if(free<needed-4096)
            Reject<IOException>(()=>NativeVolumes.Preview(selected,65536),"no large drive without full host space");
        else if(free>=needed+(128L<<20))NativeVolumes.Preview(selected,65536);
        Require(Directory.GetFileSystemEntries(root).Length==6,"no partial or unexpected output");
        Console.WriteLine($"PASS  {count-before} worker preflight checks");
    }

    public static void NativeVolumeTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory;
        string target=Path.Combine(project,root,"scratch","native-"+Guid.NewGuid().ToString("N")+".apfs");
        var id=Guid.NewGuid();
        // A lost immediate reply or final ACK cannot terminate an activated drive.
        foreach(var stage in new[]{1,2,3})
        {
            using var notify=new DropNotice(stage);
            DriveController.NotifyActivated(notify,id,default).GetAwaiter().GetResult();
            Require(stage switch{1=>notify.Length==0,2=>notify.Length==4,_=>notify.Length>4},
                "startup loss after activation");
            if(stage==3)
            {
                notify.Position=0;
                Require(Receive(notify,default).GetAwaiter().GetResult()==new Message("ready",id),
                    "confirmed session on complete reply");
            }
        }
        using(var cancelled=new MemoryStream())
        {
            DriveController.NotifyActivated(cancelled,id,new CancellationToken(true)).GetAwaiter().GetResult();
            Require(cancelled.Length==0,"late confirmation timeout is non-destructive");
        }
        string seed=NativeVolumes.BasePath(target),log=NativeVolumes.WorkspacePath(target);
        var r=new DriveRequest
        {
            Images=[seed],Workspace=log,CreateWorkspace=true,Letter='T',Volume=Guid.NewGuid(),
            ExpectedContainer=Guid.NewGuid(),ExpectedVolumeXid=1,Partition=1,Checkpoint=1,
            CheckSpace=true,NativeTarget=target,NativeBaseSha256=new string('1',64)
        };
        foreach(bool incoming in new[]{false,true})
        {
            var validated=r.Validate(incoming);
            Require(validated.Images.Single()==seed && validated.NativeTarget==target && validated.Workspace==log,
                "drive request preserved paths");
            foreach(var bad in new DriveRequest[]{
                r with{CreateWorkspace=false},r with{NativeTarget=null},r with{Workspace=null},
                r with{NativeBaseSha256=null},r with{NativeBaseSha256=new string('G',64)},
                r with{AllowPartial=true},r with{CheckSpace=false},r with{Partition=null},
                r with{Demo=true,Images=[]},r with{Images=[target]},r with{Images=[seed,target]},
                r with{NativeTarget=seed},r with{Workspace=target+".different.apfswork"},
                r with{Letter=null},r with{Volume=null},r with{ExpectedContainer=null},
                r with{ExpectedContainer=r.Volume},r with{ExpectedVolumeXid=null},r with{Snapshot=1},
                r with{Checkpoint=null},r with{ResourceStreams=true}})
            {
                bool refused=false;
                try{bad.Validate(incoming);}
                catch(Exception error) when(error is ArgumentException or IOException){refused=true;}
                Require(refused,"native request must be narrow");
            }
        }
        foreach(int mib in new[]{-1,0,1,3,5,15,32,191,193,256,513,1025,4095,4097,16383,16385,65535,65537,131072})
        {
            bool refused=false;
            try{NativeVolumes.CapacityBytes(mib);}catch(ArgumentException){refused=true;}
            Require(refused,"unsupported capacity never enters native mode");
        }
        foreach(var (mib,pages) in new[]{(4,136),(16,644),(64,2654),(128,5333),(192,8034),(512,21537),(1024,43060),(4096,172287),(16384,690249),(65536,2763303)})
        {
            long capacity=NativeVolumes.CapacityBytes(mib);
            long stage=((mib+146L)<<20)+4096+capacity+pages/16*4096L;
            long bytes=(long)mib<<20;
            long start=NativeVolumes.MinimumPreparationBytes(bytes);
            Require(start==stage,"startup still covers the entire output, journal and reserve");
            FreshImageFile.RequireRoom(start,start-(128L<<20));
            Reject<IOException>(()=>FreshImageFile.RequireRoom(start-1,start-(128L<<20)),
                "one byte short at worker startup");
            foreach(long wrong in new[]{bytes-1,bytes+1,bytes+(1L<<52)})
                Reject<InvalidDataException>(()=>NativeVolumes.MinimumPreparationBytes(wrong),
                    "do not round or truncate a capacity");
            if(NativeVolumes.DiskSizesMiB.Contains(mib))
            {
                foreach(int sector in new[]{512,4096})
                {
                    var disk=NativeDiskLayout.New(sector,bytes);
                    Require(NativeVolumes.MinimumPreparationBytes(bytes,disk)==stage+(2L<<20),
                        "include both GPT padding regions");
                    Reject<InvalidDataException>(()=>NativeVolumes.MinimumPreparationBytes(
                        mib==4?16L<<20:4L<<20,disk),"unrelated partition budget");
                }
            }
            Require(NativeVolumes.MinimumFreeBytes(mib)==stage+((mib==65536?128L:mib==16384?64L:mib==4096?32L:mib)<<20) &&
                NativeVolumes.MinimumFreeBytes(mib,true)==stage && NativeVolumes.MinimumFreeBytes(mib,false)==
                NativeVolumes.MinimumFreeBytes(mib),"always include the full stage, optional seed, journal and reserve");
            var s=new DriveStatus
            {
                Letter='T',HostPid=1234,VolumeSerialNumber=1876,StartedUtc=DateTimeOffset.UtcNow,
                SessionId=id,SourceKind="image",SourceName=Path.GetFileName(seed),VolumeId=r.Volume!.Value,
                ContainerId=r.ExpectedContainer!.Value,VolumeName="卷",VolumeXid=1,Partition=1,Checkpoint=1,
                Capacity=(long)mib<<20,ReadOnly=false,WorkspaceName=Path.GetFileName(log),
                WorkspaceBytes=4096,WorkspaceFreeBytes=Math.Max(capacity,1L<<30),NativeTargetName=Path.GetFileName(target),
                NativeContainerId=Guid.NewGuid(),NativeVolumeId=Guid.NewGuid(),NativeXid=1,NativeGeneration=0,
                NativeCapacityBytes=capacity,NativeFreeBytes=capacity
            };
            Require(capacity==pages*4096L && NativeVolumes.Ready(r,s) && !NativeImages.CanDetachAndSave(s),
                "new volume has a separate, bounded file budget and cannot detach twice");
            Require(NativeVolumes.Ready(r,s with{WorkspaceFreeBytes=capacity}) &&
                !NativeVolumes.Ready(r,s with{WorkspaceFreeBytes=capacity-1}),
                "a single missing journal byte precludes the advertised free space");
            string previous=target+".old.apfs";
            var proof=new NativePrevious(previous,new(s.Capacity,Guid.NewGuid(),Guid.NewGuid(),
                s.VolumeName,17,new string('A',64)));
            var resume=r with{Previous=proof};
            var imported=s with{NativePreviousSha256=proof.Expected.Sha256,WorkspaceGeneration=1,
                WorkspaceBytes=12288,NativeGeneration=1,NativeXid=2};
            Require(resume.Validate(false).Previous==proof && resume.Validate(true).Previous==proof &&
                NativeVolumes.Ready(resume,imported) && !NativeVolumes.Ready(r,imported) &&
                !NativeVolumes.Ready(resume,s) && !NativeVolumes.Same(s,imported) &&
                NativeVolumes.Same(imported,imported),"new and continued sessions are distinct");
            foreach(var mismatch in new DriveStatus[]{
                imported with{NativePreviousSha256=null},imported with{NativePreviousSha256=new string('B',64)},
                imported with{NativePreviousSha256=new string('a',64)},imported with{VolumeName="别的卷"},
                imported with{NativeContainerId=proof.Expected.VolumeId},imported with{VolumeId=proof.Expected.ContainerId},
                imported with{WorkspaceGeneration=2},imported with{NativeXid=1},imported with{NativeGeneration=0}})
                Require(!NativeVolumes.Ready(resume,mismatch),"imported first checkpoint must match the chosen publication");
            foreach(var invalid in new DriveRequest[]{
                resume with{Previous=proof with{Image=seed}},resume with{Previous=proof with{Image=target}},
                resume with{NativeTarget=null,NativeBaseSha256=null},
                resume with{Previous=proof with{Expected=proof.Expected with{Bytes=5L<<20}}},
                resume with{Previous=proof with{Expected=proof.Expected with{Xid=1}}},
                resume with{Previous=proof with{Expected=proof.Expected with{Sha256=r.NativeBaseSha256!}}},
                resume with{Previous=proof with{Expected=proof.Expected with{ContainerId=r.Volume!.Value}}},
                resume with{Previous=proof with{Expected=proof.Expected with{ContainerId=proof.Expected.VolumeId}}}})
            {
                bool rejected=false;
                try{invalid.Validate(true);}catch(ArgumentException){rejected=true;}
                Require(rejected,"foreign or ambiguous origin cannot request import");
            }
            using(var interchange=new MemoryStream())
            {
                Send(interchange,new Message("prepared",id,Request:resume,Status:imported),default).GetAwaiter().GetResult();
                interchange.Position=0;
                var read=Receive(interchange,default).GetAwaiter().GetResult();
                Require(read.Request?.Validate(true).Previous==proof && read.Status==imported,
                    "keep the chosen version through the actual control-pipe codec");
            }
            var edit=s with{WorkspaceGeneration=5,WorkspaceBytes=65536,NativeFreeBytes=capacity-8192};
            var flush=edit with{NativeGeneration=5,NativeXid=3};
            var end=flush with{WorkspaceSha256=new string('2',64),NativeSha256=new string('3',64)};
            Require(NativeVolumes.Valid(edit,false) && NativeVolumes.Valid(flush,false) &&
                NativeVolumes.Same(s,end) && !NativeVolumes.Same(flush,edit) &&
                NativeVolumes.Valid(end,true) && !NativeVolumes.Valid(end,false) &&
                !NativeVolumes.Valid(edit,true) && !NativeVolumes.Valid(flush,true),"receipt transition");
            PortableReceipt(end,target);
            foreach(var bad in new DriveStatus[]{
                end with{NativeSha256=null},end with{WorkspaceSha256=null},end with{NativeSha256="1"},
                end with{NativeVolumeId=end.ContainerId},end with{NativeContainerId=end.VolumeId},
                end with{NativeVolumeId=end.NativeContainerId},end with{ReadOnly=true},end with{SourceKind="device"},
                end with{NativeTargetName=null},end with{NativeTargetName=target},end with{WorkspaceName="xyz.apfswork"},
                end with{NativeXid=0},end with{NativeXid=7},end with{NativeGeneration=6},end with{NativeGeneration=4},
                end with{NativeFreeBytes=capacity+1},end with{NativeCapacityBytes=capacity+4096},
                end with{WorkspaceFreeBytes=0},end with{WorkspaceBytes=65535},end with{WorkspaceBytes=4096},
                end with{NativeFreeBytes=-1},end with{VolumeXid=2},end with{NeedsAttention=true}})
                Require(!NativeVolumes.Valid(bad,true),"native receipt validation");

            // The previous pipe reader rejects unknown properties, even nulls.
            var ordinary=s with{NativeTargetName=null,NativeContainerId=null,NativeVolumeId=null,
                NativeXid=null,NativeGeneration=null,NativeCapacityBytes=null,NativeFreeBytes=null};
            if(mib==4)NativeProgressTests(s,end,ordinary);
            using var old=new MemoryStream();
            Send(old,new Message("state",id,Request:r with{NativeTarget=null,NativeBaseSha256=null},Status:ordinary),
                default).GetAwaiter().GetResult();
            using(var json=System.Text.Json.JsonDocument.Parse(old.ToArray().AsMemory(4)))
            {
                foreach(string field in new[]{"Request","Status"})
                    Require(!json.RootElement.GetProperty(field).EnumerateObject()
                        .Any(p=>p.Name.StartsWith("Native",StringComparison.Ordinal)),"ordinary wire shape");
            }
            old.Position=0;
            Require(Receive(old,default).GetAwaiter().GetResult().Status==ordinary &&
                NativeVolumes.Ordinary(ordinary),"ordinary drive roundtrip");
            using var wire=new MemoryStream();
            Send(wire,new Message("ready",id,Request:r,Status:end),default).GetAwaiter().GetResult();
            wire.Position=0;
            var message=Receive(wire,default).GetAwaiter().GetResult();
            Require(message.Status==end && message.Request?.Validate(true).NativeTarget==target &&
                message.Request.NativeBaseSha256==r.NativeBaseSha256,"preserve native binding over actual codec");
        }
        Reject<InvalidDataException>(()=>NativeVolumes.PreviewPreparation(target,log+".apfswork",4L<<20),
            "worker requires the precise journal name");
        Require(!File.Exists(target) && !File.Exists(seed) && !File.Exists(log),"no file creation in request tests");
        Console.WriteLine($"PASS  {count-before} isolated writable drive and receipt checks");
    }
}
