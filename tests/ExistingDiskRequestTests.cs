using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingDiskRequestTests()
    {
        MountRuntime.Prepare();
        int start=count;
        const long m=1<<20;
        foreach(int mib in NativeVolumes.DiskSizesMiB)
        {
            long n=mib*m;
            var full=NativeVolumes.CopyBudget(n,n+2*m,true);
            Require(full.Growth==0 && full.Minimum==NativeVolumes.CopyBudget(n,n).Minimum+2*m,
                "full partition with both GPT regions");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,n,true),"missing GPT edges");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,2*m,true),"no seed");
            if(mib<192)
            {
                Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,n+m,true),"short dense seed");
                continue;
            }
            var sparse=NativeVolumes.CopyBudget(n,14*m,true);
            Require(sparse.Growth==Math.Min(n-12*m,ExistingVolume.JournalLimit(n)+8*m) &&
                sparse.Minimum==full.Minimum-n+12*m+sparse.Growth,"disk growth ignores both GPT edges");
        }
        foreach(long n in new[]{4*m+Bs,17*m,193*m,1020*m+Bs,(64L<<30)-Bs})
        {
            long rounded=ExistingVolume.CopyLayout.ChargeCeiling(n);
            var disk=new NativeDiskLayout(512,n,Guid.NewGuid(),Guid.NewGuid());
            Require(disk.CopyValid && !disk.Valid && NativeDiskLayout.SparseCopy(n) && disk.ForCopy().CopyValid &&
                NativeVolumes.CopyBudget(n,rounded+2*m,true).Growth==0,"exact existing partition size");
            Reject<ArgumentException>(disk.Check,"not a new blank template");
            Reject<ArgumentException>(()=>NativeDiskLayout.New(512,n),"no creation profile");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,n+2*m,true),"unrounded final band");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,6*m,true),"missing last band");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,rounded+6*m,true),"beyond last band");
        }
        foreach(long n in new[]{4*m-Bs,193*m+1,(64L<<30)+Bs,long.MaxValue})
        {
            var disk=new NativeDiskLayout(4096,n,Guid.NewGuid(),Guid.NewGuid());
            Reject<ArgumentException>(disk.CheckCopy,"unsupported partition length");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(n,14*m,true),"invalid disk size");
        }
        string root=ExistingScratch("disk-request-");
        foreach(int sector in new[]{512,4096})
            foreach(bool fold in new[]{false,true})
                WorkspaceCalls.EditDiskRequest(root,sector,fold);
        Console.WriteLine($"PASS  {count-start} GPT requests and receipts without a mount");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void EditDiskRequest(string root,int sector,bool fold)
        {
            string label=(fold?"fold":"exact")+"-"+sector;
            string prefix=Path.Combine(root,label);
            string input=prefix+".img",target=prefix+"-copy.img",logPath=NativeVolumes.WorkspacePath(target);
            var data=ExistingFixture(fold);
            var original=NativeDiskLayout.New(sector,data.Length);
            var raw=DiskBytes(original,data);
            WriteSeed(input,raw);
            static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
            string source=Hash(raw),partition=Hash(data),other=new('B',64);
            Reject<InvalidDataException>(()=>NativeVolumes.PreviewCopy(input,target,partition),
                "partition digest cannot identify a whole disk");
            Reject<IOException>(()=>NativeVolumes.PreviewCopy(input,prefix+".apfs"),"refuse a flat target");
            Reject<ArgumentException>(()=>NativeVolumes.PreviewCopy(input,input),"original remains separate");
            Reject<OperationCanceledException>(()=>NativeVolumes.PreviewCopy(input,target,cancel:new(true)),
                "cancel before parsing a disk");
            var plan=NativeVolumes.PreviewCopy(input,target,source.ToLowerInvariant());
            Require(plan.SourceDisk==original && plan.SourcePartitionSha256==partition && plan.SourceSha256==source &&
                plan.PartitionBytes==data.Length && plan.ImageBytes==raw.Length && plan.SeedBytes==raw.Length &&
                !plan.UsesSparseStorage && plan.EditBytes>0 && plan.Workspace==logPath &&
                plan.MinimumFreeBytes==NativeVolumes.CopyBudget(data.Length,raw.Length,true).Minimum,"disk preview");
            var r=Wire(new("open",Request:plan.Request('q'))).Request!.Validate(true);
            var origin=r.NativeExistingDisk!;
            var to=r.NativeDisk!;
            Require(origin.Layout==original && origin.PartitionSha256==partition && r.NativeBaseSha256==source &&
                r.NativeExistingBytes==data.Length && r.Images.Single()==input && r.NativeTarget==target &&
                to.SectorBytes==sector && to.PartitionBytes==data.Length &&
                new[]{to.DiskId,to.PartitionId,original.DiskId,original.PartitionId}.Distinct().Count()==4 &&
                plan.Request('q').NativeDisk!=to,"manager and worker agree, new IDs per request");
            foreach(var invalid in new[]{r with{NativeExistingDisk=null},r with{NativeDisk=null},
                r with{NativeExistingBytes=null},r with{NativeExistingBytes=raw.Length},
                r with{NativeExistingDisk=origin with{PartitionSha256=source}},
                r with{NativeExistingDisk=origin with{PartitionSha256=new string('0',64)}},
                r with{NativeExistingDisk=origin with{Layout=null!}},
                r with{NativeDisk=to with{PartitionId=original.DiskId}},
                r with{NativeDisk=to with{DiskId=original.PartitionId}},
                r with{NativeDisk=to with{DiskId=plan.VolumeId}},
                r with{NativeDisk=to with{SectorBytes=sector==512?4096:512}},
                r with{ExpectedContainer=original.PartitionId},r with{Volume=original.DiskId},
                r with{NativeTarget=input,Workspace=NativeVolumes.WorkspacePath(input)},
                new DriveRequest{Images=[input],NativeExistingDisk=origin}})
                Reject<ArgumentException>(()=>invalid.Validate(true),"mixed disk request");
            using var session=Session.Image(input);
            var (_,view,volume)=r.SelectVolume(session,default);
            var catalog=session.Read(volume);
            Require(session.CheckSpace().Consistent && catalog.Capacity==data.Length,"partition capacity");
            var changed=origin with{Layout=original with{DiskId=Guid.NewGuid()}};
            foreach(var mismatch in new[]{r with{NativeExistingDisk=origin with{PartitionSha256=other}},
                r with{NativeExistingDisk=changed},r with{ExpectedContainer=Guid.NewGuid()}})
                Reject<InvalidDataException>(()=>NativeVolumes.PrepareExisting(mismatch,session,default),
                    "recheck pinned geometry, partition digest and volume");
            Reject<IOException>(()=>NativeVolumes.PrepareExisting(r with{NativeBaseSha256=other},session,default),
                "recheck full disk");
            Require(!File.Exists(target) && !File.Exists(logPath),"no files after a refused plan");
            var initial=new DriveStatus
            {
                SessionId=Guid.NewGuid(),HostPid=Environment.ProcessId,Letter='Q',StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(input),VolumeName=volume.Name,
                ContainerId=view.Container.Uuid,VolumeId=volume.Uuid,VolumeSerialNumber=123,VolumeXid=volume.Xid,
                Checkpoint=view.Selection.Checkpoint.Xid,Partition=1,Capacity=catalog.Capacity,ReadOnly=false,
                WorkspaceName=Path.GetFileName(logPath)
            };
            var (pin,log,tree,image)=NativeVolumes.PrepareExisting(r,session,default);
            DriveStatus ended;
            using(pin)
            using(log)
            using(image)
            {
                var counters=new MountCounters();
                var fs=new WorkspaceFileSystem(tree,123,counters,counters.Fail,pending:true,publish:image.Flush);
                DriveStatus Sample(bool closed=false)=>Wire(new("state",Status:NativeVolumes.Describe(
                    initial.SampleWorkspace(counters,log,tree.ReportedFreeBytes,closed),image,tree,closed))).Status!;
                var ready=Sample();
                Require(NativeVolumes.Ready(r,ready) && ready.NativeDisk==to && ready.NativeExistingDisk==origin &&
                    ready.NativeExistingSha256==source && ready.NativeSha256==null && ready.NativeDiskSha256==null &&
                    ready.NativeCapacityBytes==data.Length && ready.NativeFreeBytes==plan.EditBytes &&
                    !NativeVolumes.HasDiskPublication(ready) && !File.Exists(target),"pinned disk ready");
                foreach(var candidate in new[]{ready with{NativeExistingDisk=changed},ready with{NativeDisk=original},
                    ready with{NativeExistingDisk=null},ready with{NativeExistingSha256=null},
                    ready with{SourceName="other.apfs"},ready with{NativeDiskSha256=source}})
                    Require(!NativeVolumes.Ready(r,candidate),"reject unrelated startup");
                fs.Activate();
                if(!fold)
                {
                    Require(fs.Open(@"\empty",0,Edit,out var n,out var h,out _,out _)==0 &&
                        fs.SetFileSize(n,h,4097,false,out _)==0 && fs.Flush(n,h,out _)==0,
                        "flush disk edit "+counters.LastError);
                    fs.Cleanup(n,h,@"\empty",0);
                    fs.Close(n,h);
                    var running=Sample();
                    Require(running.NativeXid==5 && running.NativeSha256==null && running.NativeDiskSha256==null &&
                        DriveController.SameDrive(ready,running) && !NativeVolumes.Ready(r,running),"private edit");
                }
                Require(fs.Drain(),"disk drain "+counters.LastError);
                ended=Sample(true);
                Require(DriveController.SameDrive(ready,ended) && NativeVolumes.HasDiskPublication(ended) &&
                    !DriveController.SameDrive(ready,ended with{NativeExistingDisk=changed}) &&
                    !NativeVolumes.Valid(ended,false) && (ended.NativeSha256==partition)==fold &&
                    ended.NativeDiskSha256!=source && ended.NativeDiskSha256!=ended.NativeSha256 &&
                    !File.Exists(target) && ended.NativeExistingDisk==origin,"whole disk release");
                foreach(var invalid in new[]{ended with{NativeDisk=null},ended with{NativeDisk=original},
                    ended with{NativeExistingDisk=null},ended with{NativeExistingSha256=null},
                    ended with{NativeExistingDisk=origin with{PartitionSha256=source}},
                    ended with{NativeDiskSha256=source},ended with{NativeDiskSha256=partition},
                    ended with{NativeSha256=source},ended with{NativeSha256=fold?other:partition},
                    ended with{WorkspaceSha256=partition},ended with{NativeDiskSha256=null},
                    ended with{NativeDisk=to with{SectorBytes=2048}},ended with{NativeHistoryStartXid=4}})
                    Require(!NativeVolumes.HasPublicationReceipt(invalid),"refuse mixed release");
                Reject<InvalidOperationException>(()=>NativeVolumeReceipt.CaptureDisk(ended),"not a generated volume");
                Require(ImageWorkspaceReceipt.Capture(ended).WorkspaceSha256==ended.WorkspaceSha256,
                    "journal receipt can be saved separately");
                image.Commit();
            }
            var saved=File.ReadAllBytes(target);
            using var reopened=new BufferSource(saved);
            Require(Hash(saved)==ended.NativeDiskSha256 && Hash(saved.AsSpan(Edge,data.Length))==ended.NativeSha256 &&
                GptEnvelope.Inspect(reopened).Layout==to && File.ReadAllBytes(input).SequenceEqual(raw) &&
                Hash(File.ReadAllBytes(logPath))==ended.WorkspaceSha256,"four disk digests and journal readback");
            Reject<IOException>(()=>NativeVolumes.PreviewCopy(input,target,source),"occupied disk target");
            var next=NativeVolumes.PreviewCopy(target,prefix+"-later.img",ended.NativeDiskSha256);
            Require(next.SourceDisk==to && next.SourcePartitionSha256==ended.NativeSha256 &&
                next.SourceSha256==ended.NativeDiskSha256 && next.Checkpoint==(ulong)ended.NativeXid! &&
                next.ContainerId==plan.ContainerId && next.VolumeId==plan.VolumeId,"next edit starts at the published version");
            Console.WriteLine($"DISK-REQUEST  {Path.GetFileName(root)} {label} {source} {partition} "+
                $"{ended.WorkspaceSha256} {ended.NativeDiskSha256} {ended.NativeSha256}");
        }
    }
}
