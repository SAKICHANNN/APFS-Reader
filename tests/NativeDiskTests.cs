using Apfs.Reader;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void NativeDiskTests()
    {
        int before=count;
        string root=PrivatePartitionFolder();
        string path=Path.Combine(root,"单.img");
        string seed=NativeVolumes.BasePath(path),work=NativeVolumes.WorkspacePath(path);
        var id=Guid.NewGuid();
        string sha=new('A',64),inner=new('B',64),journal=new('C',64);
        Require(NativeVolumes.DiskSizesMiB.SequenceEqual([4,16,64,128,192,512,1024,4096,16384,65536]),"qualified GPT sizes");
        foreach(int other in new[]{-1,0,1,3,5,193,513,1025,4095,4097,16383,16385,65535,65537,131072,int.MaxValue})
            Reject<ArgumentException>(()=>NativeVolumes.MinimumDiskFreeBytes(other),"unqualified capacity");
        foreach(long invalid in new[]{-1L,0L,(4L<<30)-1,(4L<<30)+1,(1L<<52)+(4L<<30),long.MaxValue})
            Require(!NativeDiskLayout.Supported(invalid),"no truncation to a supported capacity");
        Require(NativeVolumes.MinimumDiskFreeBytes(4096)==5_233_504_256L,"4 GiB includes both GPT regions");
        Require(NativeVolumes.MinimumDiskFreeBytes(16384)==20_406_132_736L &&
            NativeVolumes.MinimumDiskFreeBytes(65536)==81_034_780_672L,"wide disks include both GPT regions");
        Reject<ArgumentException>(()=>NativeVolumes.PreviewDisk(path,4,2048),"unknown sector size");
        Reject<IOException>(()=>NativeVolumes.PreviewDisk(seed,4),"no APFS suffix for a disk");
        foreach(int mib in NativeVolumes.DiskSizesMiB)
        foreach(int sector in new[]{512,4096})
        {
            long partition=(long)mib<<20, usable=NativeVolumes.CapacityBytes(mib);
            var layout=NativeDiskLayout.New(sector,partition);
            long required=NativeVolumes.MinimumDiskFreeBytes(mib);
            var mbr=new GptEnvelope(layout).Leading;
            long lastLba=layout.DiskBytes/sector-1;
            Require(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(mbr[458..])==lastLba &&
                (lastLba>=1024*255*63?mbr[451..454].SequenceEqual(new byte[]{255,255,255}):
                (((mbr[453]+(mbr[452]&192)*4)*255+mbr[451])*63+(mbr[452]&63)-1)==lastLba),
                "protective MBR uses exact LBA length and saturates CHS only when necessary");
            if(new DriveInfo(root[..3]).AvailableFreeSpace>=required)
                NativeVolumes.PreviewDisk(path,mib,sector);
            else
            {
                try{NativeVolumes.PreviewDisk(path,mib,sector);throw new Exception("missing free space refusal");}
                catch(IOException e) when(e.Message.Contains("128 MiB",StringComparison.Ordinal)){count++;}
            }
            FreshImageFile.RequireRoom(required,required-FreshImageFile.ReserveBytes);
            Reject<IOException>(()=>FreshImageFile.RequireRoom(required-1,required-FreshImageFile.ReserveBytes),
                "whole disk and reserve are required");
            Require(layout.Valid && layout.DiskBytes==partition+(2L<<20) &&
                NativeVolumes.MinimumDiskFreeBytes(mib)==NativeVolumes.MinimumFreeBytes(mib)+(2L<<20),
                "all leading and trailing bytes are budgeted");
            var r=new DriveRequest
            {
                Images=[seed],Workspace=work,CreateWorkspace=true,Letter='T',Volume=Guid.NewGuid(),
                ExpectedContainer=Guid.NewGuid(),ExpectedVolumeXid=1,Partition=1,Checkpoint=1,
                CheckSpace=true,NativeTarget=path,NativeBaseSha256=new string('1',64),NativeDisk=layout
            };
            var s=new DriveStatus
            {
                Letter='T',HostPid=1234,VolumeSerialNumber=1876,StartedUtc=DateTimeOffset.UtcNow,
                SessionId=id,SourceKind="image",SourceName=Path.GetFileName(seed),VolumeId=r.Volume!.Value,
                ContainerId=r.ExpectedContainer!.Value,VolumeName="影像",VolumeXid=1,Partition=1,Checkpoint=1,
                Capacity=partition,ReadOnly=false,WorkspaceName=Path.GetFileName(work),
                WorkspaceBytes=4096,WorkspaceFreeBytes=Math.Max(usable,1L<<30),NativeTargetName=Path.GetFileName(path),
                NativeContainerId=Guid.NewGuid(),NativeVolumeId=Guid.NewGuid(),NativeXid=1,NativeGeneration=0,
                NativeCapacityBytes=usable,NativeFreeBytes=usable,NativeDisk=layout
            };
            Require(NativeVolumes.Ready(r,s) && !NativeVolumes.Ordinary(s) &&
                !NativeVolumes.HasDiskPublication(s) && !NativeImages.CanDetachAndSave(s),
                "one-character disk name and fresh drive");
            Require(!NativeVolumes.Ready(r,s with{WorkspaceFreeBytes=usable-1}),
                "the reported drive space must fit in the workspace");
            var otherPlan=NativeDiskLayout.New(sector,partition);
            Require(!NativeVolumes.Ready(r,s with{NativeDisk=otherPlan}) &&
                !NativeVolumes.Same(s,s with{NativeDisk=otherPlan}) &&
                !NativeVolumes.Ready(r,s with{NativeDiskSha256=sha}),"no exchanged or premature receipt");
            foreach(bool incoming in new[]{false,true})
            {
                var prepared=r.Validate(incoming);
                Require(prepared.NativeDisk==layout && prepared.Workspace==work && prepared.Images.Single()==seed,
                    "request identity");
                foreach(var bad in new DriveRequest[]{
                    r with{NativeDisk=null},r with{NativeTarget=null},r with{NativeTarget=seed},
                    r with{CheckSpace=false},r with{Device=null,Partition=2},r with{Checkpoint=2},
                    r with{NativeDisk=layout with{DiskId=s.VolumeId}},
                    r with{NativeDisk=layout with{PartitionId=s.ContainerId}},
                    r with{NativeDisk=layout with{SectorBytes=1024}},
                    r with{NativeDisk=layout with{PartitionBytes=partition+4096}},
                    r with{NativeDisk=layout with{DiskId=layout.PartitionId}},
                    r with{ExpectedWorkspace=journal},r with{PartitionIndex=path+".index"},
                    r with{HistoryBytes=partition},r with{Images=[path]}})
                {
                    bool refused=false;
                    try{bad.Validate(incoming);}
                    catch(Exception e) when(e is ArgumentException or IOException){refused=true;}
                    Require(refused,"no ambiguous, resumed or foreign target");
                }
            }
            Reject<ArgumentException>(()=>VolumeOffer.CheckRequest(new DriveRequest{Images=[path],NativeDisk=layout}),
                "read-only selection cannot create a disk");
            var end=s with{WorkspaceGeneration=2,WorkspaceBytes=20480,NativeXid=2,NativeGeneration=2,
                NativeFreeBytes=usable-4096,NativeDiskSha256=sha,NativeSha256=inner,WorkspaceSha256=journal};
            Require(NativeVolumes.HasDiskPublication(end) && NativeVolumes.Same(s,end) &&
                !NativeVolumes.Valid(end,false) && !NativeVolumes.Same(end,s),"finished publication");
            Reject<InvalidOperationException>(()=>NativeVolumeReceipt.Capture(end),
                "a partition hash is not a standalone image receipt");
            foreach(var bad in new DriveStatus[]{
                end with{NativeDisk=null},end with{NativeDiskSha256=null},end with{NativeSha256=null},
                end with{NativeDiskSha256=inner},end with{NativeSha256=journal},end with{NativeDiskSha256=journal},
                end with{NativeDiskSha256=new string('0',64)},end with{NativeDiskSha256=sha.ToLowerInvariant()},
                end with{NativeDiskSha256="Z"+sha[1..]},end with{NativeDiskSha256=sha[1..]},
                end with{NativeDisk=layout with{PartitionId=s.NativeVolumeId!.Value}},
                end with{NativeDisk=layout with{DiskId=s.NativeContainerId!.Value}},
                end with{NativeDisk=layout with{PartitionBytes=mib==4?16L<<20:4L<<20}},
                end with{NativeDisk=layout with{SectorBytes=0}},end with{NativePreviousSha256=sha},
                end with{NativeHistoryStartXid=2},end with{NativeHistoryKey=sha},
                end with{ActiveReads=1},end with{Errors=1},end with{OpenReadHandles=1},
                end with{PublishedWorkspace=true},end with{Partition=2}})
                Require(!NativeVolumes.HasDiskPublication(bad),"refuse incomplete or conflicting identities");
            using var wire=new MemoryStream();
            Send(wire,new Message("ready",id,Request:r,Status:end),default).GetAwaiter().GetResult();
            wire.Position=0;
            var msg=Receive(wire,default).GetAwaiter().GetResult();
            Require(msg.Request?.Validate(true).NativeDisk==layout && msg.Status==end &&
                NativeVolumes.HasDiskPublication(msg.Status!),"full drive pipe round trip");
        }
        Require(!Directory.EnumerateFileSystemEntries(root).Any(),"preview and requests leave no data behind");
        foreach(var name in new[]{path,seed,work})
        {
            string exclusive=Path.Combine(root,"test-"+Guid.NewGuid().ToString("N")+".img");
            string occupied=exclusive+name[path.Length..];
            using(var f=new FileStream(occupied,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.WriteByte(73);
            Reject<IOException>(()=>NativeVolumes.PreviewDisk(exclusive,4),"never replace an existing component");
            Require(File.ReadAllBytes(occupied).SequenceEqual(new byte[]{73}),"existing byte preserved");
        }
        Console.WriteLine($"PASS  {count-before} native GPT drive and receipt checks");
    }
}
