using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void GptReopenChecks()
    {
        int before=count;
        string folder=PrivatePartitionFolder();
        string Name(string file)=>Path.Combine(folder,file);
        static string HashOf(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
        const int size=4<<20,pad=1<<20;
        foreach(int sector in new[]{512,4096})
        {
            string prior=Name($"保留-{sector}.img"),next=Name($"新版-{sector}.img");
            var layout=NativeDiskLayout.New(sector,size);
            string whole,apfs;
            var payload=Enumerable.Range(0,16387).Select(i=>(byte)(i*11%239)).ToArray();
            byte[] version=(byte[])payload.Clone();
            "revised"u8.CopyTo(version.AsSpan(4094));
            var first=NativeImages.Create(NativeVolumes.BasePath(prior),4,"素材");
            using(var session=Session.Image(first.Path))
            {
                var view=session.Inspect(session.Layout.Single());
                var catalog=session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"blank allocation");
                using var journal=WorkspaceFileGuard.Open(NativeVolumes.WorkspacePath(prior),true);
                using var log=new WorkspaceLog(journal.Stream,session.WorkspaceIdentity(),true);
                var tree=new WorkspaceTree(catalog,log,journal.AvailableBytes);
                using var drive=new ActiveImage(prior,session,tree,journal,disk:layout);
                tree.Create(@"\照片",true,0);
                var entry=tree.Create(@"\照片\相机.bin",false,0);
                tree.Write(entry,0,payload);
                drive.Flush(false);
                for(int i=0;i<8;i++)
                {
                    byte[] patch=[(byte)(1+i)];
                    tree.Write(entry,i,patch);
                    version[i]=payload[i]=patch[0];
                    drive.Flush(false);
                }
                drive.Flush(true);
                Require(drive.State.Xid==10 && drive.DiskSha256!=null && !File.Exists(prior),
                    "retained checkpoint window has rotated");
                whole=drive.DiskSha256!;
                apfs=drive.State.Sha256;
                drive.Commit();
            }
            byte[] disk=File.ReadAllBytes(prior);
            Require(whole==HashOf(disk) && apfs==HashOf(disk.AsSpan(pad,size)) && whole!=apfs,
                "two original receipts");
            string invalid=Name($"不同-{sector}.img");
            Reject<ArgumentException>(()=>NativeVolumes.InspectPreviousDisk(prior,whole[..62]),"short digest");
            Reject<ArgumentException>(()=>NativeVolumes.InspectPreviousDisk(prior,new('0',64)),"uninitialized digest");
            Reject<InvalidDataException>(()=>NativeVolumes.InspectPreviousDisk(prior,apfs),"wrong scope");
            Reject<IOException>(()=>NativeVolumes.InspectPrevious(prior,whole),"not flat input");
            Reject<IOException>(()=>NativeVolumes.InspectPreviousDisk(first.Path,first.Sha256),"no flat previous");
            Reject<OperationCanceledException>(()=>NativeVolumes.InspectPreviousDisk(prior,whole,new(true)),"before open");
            using(var f=new FileStream(invalid,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                disk[pad-1]^=1;f.Write(disk);
            }
            Reject<InvalidDataException>(()=>NativeVolumes.InspectPreviousDisk(invalid,whole),"changed file");
            Reject<InvalidDataException>(()=>NativeVolumes.InspectPreviousDisk(invalid,HashOf(disk)),
                "foreign padding even with independently matching file digest");
            disk[pad-1]^=1;
            var plan=NativeVolumes.InspectPreviousDisk(prior,whole.ToLowerInvariant());
            Require(plan.Disk==layout && plan.Sha256==whole && plan.PartitionSha256==apfs &&
                plan.MiB==4 && plan.Label=="素材" && plan.Xid==10 && plan.Files==1 && plan.Folders==1 &&
                plan.DataBytes==payload.Length && plan.RemainingBytes==NativeVolumes.CapacityBytes(4)-7*4096,
                "bounded APFS input, disk and file payload summaries");
            Require(!plan.CanContinueWith(null) && !plan.NeedsHistoryKey && !plan.CanReplayHistory &&
                !plan.CanContinueWith(new string('A',208)),"no silent history path");
            Reject<NotSupportedException>(()=>NativeVolumes.PreviewContinuation(plan,next),"no reuse of disk identities");
            Reject<ArgumentException>(()=>NativeVolumes.PreviewResume(plan,prior),"original path");
            Reject<IOException>(()=>NativeVolumes.PreviewResume(plan,next+".apfs"),"cannot save as a raw partition");
            NativeVolumes.PreviewResume(plan,next);
            Require(!File.Exists(next) && !File.Exists(NativeVolumes.BasePath(next)) &&
                !File.Exists(NativeVolumes.WorkspacePath(next)),"preview and refusals write nothing");
            var p=plan.Previous.Expected;
            var identity=p.Disk!;
            var altered=identity with{Layout=layout with{DiskId=Guid.NewGuid()}};
            void Wrong(ReopenReceipt pin,string why)
            {
                Reject<InvalidDataException>(()=>ReopenSource.Open(prior,pin).Dispose(),why);
            }
            Wrong(p with{Disk=altered},"changed GPT identity at worker");
            Wrong(p with{Disk=identity with{PartitionSha256=new string('E',64)}},"changed partition pin");
            Wrong(p with{Sha256=apfs},"single pin for both scopes");
            Wrong(p with{Disk=identity with{Layout=null!}},"missing geometry");
            Wrong(p with{ContainerId=layout.PartitionId},"container and GPT alias");
            Wrong(p with{VolumeId=Guid.NewGuid()},"changed APFS identity at worker");
            var nextLayout=NativeDiskLayout.New(sector,size);
            var seed=NativeImages.Create(NativeVolumes.BasePath(next),4,plan.Label);
            var request=new DriveRequest
            {
                Images=[seed.Path],Workspace=NativeVolumes.WorkspacePath(next),CreateWorkspace=true,Letter='T',
                Volume=seed.VolumeId,ExpectedContainer=seed.ContainerId,ExpectedVolumeXid=1,Partition=1,Checkpoint=1,
                CheckSpace=true,NativeTarget=next,NativeBaseSha256=seed.Sha256,NativeDisk=nextLayout,Previous=plan.Previous
            };
            using(var input=new MemoryStream())
            {
                Send(input,new Message("ready",Guid.NewGuid(),Request:request.Validate(false)),default).GetAwaiter().GetResult();
                input.Position=0;
                var msg=Receive(input,default).GetAwaiter().GetResult();
                Require(msg.Request?.Validate(true).Previous==plan.Previous && msg.Request.NativeDisk==nextLayout,
                    "disk layout and both previous digests cross the pipe");
            }
            foreach(var bad in new DriveRequest[]{
                request with{NativeDisk=layout},request with{NativeTarget=prior},
                request with{NativeDisk=nextLayout with{SectorBytes=4608-sector}},
                request with{NativeDisk=nextLayout with{PartitionBytes=16<<20}},
                request with{NativeDisk=nextLayout with{DiskId=p.ContainerId}},
                request with{NativeDisk=nextLayout with{PartitionId=layout.DiskId}},
                request with{ExpectedContainer=layout.DiskId},request with{NativeBaseSha256=apfs},
                request with{NativeDisk=null},request with{HistoryBytes=size},
                request with{Previous=plan.Previous with{Expected=p with{Disk=null}}},
                request with{Previous=plan.Previous with{Expected=null!}},
                request with{Previous=plan.Previous with{PreserveHistory=true}},
                request with{Previous=plan.Previous with{HistoryKey=whole}}})
            foreach(bool inbound in new[]{false,true})
            {
                bool refused=false;
                try{bad.Validate(inbound);}
                catch(Exception e) when(e is ArgumentException or IOException){refused=true;}
                Require(refused,"no inconsistent import wire value");
            }
            string newWhole,newApfs;
            using(var opened=ReopenSource.Open(prior,p))
            using(var blank=Session.Image(seed.Path))
            {
                var view=blank.Inspect(blank.Layout.Single());
                var catalog=blank.Read(view.Selection.Volumes.Single());
                Require(blank.CheckSpace().Consistent,"new allocation");
                Reject<InvalidDataException>(()=>opened.PrepareContinuation(),"no history at source");
                using var journal=WorkspaceFileGuard.Open(request.Workspace!,true);
                using var log=new WorkspaceLog(journal.Stream,blank.WorkspaceIdentity(),true);
                Reject<OperationCanceledException>(()=>opened.ImportInto(blank,journal,log,new(true)),"cancel before seal");
                Require(log.Generation==0 && !File.Exists(next),"nothing published on cancel");
                var imported=opened.ImportInto(blank,journal,log);
                Require(imported.Generation==1 && imported.Sha256==log.Fingerprint,"complete log rechecked");
                var tree=new WorkspaceTree(catalog,log,journal.AvailableBytes);
                using var live=new ActiveImage(next,blank,tree,journal,disk:nextLayout);
                Require(live.State.Xid==2 && live.State.Generation==1 && !File.Exists(next),"first independent save");
                var node=tree.Find(@"\照片\相机.bin")!;
                var copy=new byte[payload.Length];
                Require(tree.Read(node,0,copy)==copy.Length && copy.SequenceEqual(payload),"imported original bytes");
                tree.Write(node,4094,"revised"u8);
                tree.Rename(node,@"\照片\成片.bin",false);
                live.Flush(true);
                newWhole=live.DiskSha256!;
                newApfs=live.State.Sha256;
                live.Commit();
            }
            var repeated=NativeVolumes.InspectPreviousDisk(next,newWhole);
            var expected=repeated.Previous.Expected;
            Require(repeated.Disk==nextLayout && repeated.Xid==3 && repeated.Files==1 && repeated.Folders==1 &&
                repeated.PartitionSha256==newApfs && new HashSet<string>{newWhole,newApfs,whole,apfs}.Count==4 &&
                new HashSet<Guid>{p.VolumeId,p.ContainerId,expected.VolumeId,expected.ContainerId,
                    layout.DiskId,layout.PartitionId,nextLayout.DiskId,nextLayout.PartitionId}.Count==8,
                "new independent publication, no input identity reused");
            var ready=new DriveStatus
            {
                Letter='T',HostPid=1234,VolumeSerialNumber=1876,StartedUtc=DateTimeOffset.UtcNow,SessionId=Guid.NewGuid(),
                SourceKind="image",SourceName=Path.GetFileName(seed.Path),ContainerId=seed.ContainerId,VolumeId=seed.VolumeId,
                VolumeName=p.Label,VolumeXid=1,Partition=1,Checkpoint=1,Capacity=size,ReadOnly=false,
                WorkspaceName=Path.GetFileName(request.Workspace),WorkspaceBytes=40960,WorkspaceGeneration=1,
                WorkspaceFreeBytes=1L<<30,NativeTargetName=Path.GetFileName(next),NativeDisk=nextLayout,
                NativeContainerId=expected.ContainerId,NativeVolumeId=expected.VolumeId,NativeXid=2,NativeGeneration=1,
                NativeCapacityBytes=NativeVolumes.CapacityBytes(4),NativeFreeBytes=plan.RemainingBytes,
                NativePreviousSha256=whole
            };
            var end=ready with{NativeXid=3,NativeGeneration=3,WorkspaceGeneration=3,WorkspaceBytes=65536,
                NativeSha256=newApfs,NativeDiskSha256=newWhole,WorkspaceSha256=HashOf(File.ReadAllBytes(request.Workspace!))};
            Require(NativeVolumes.Ready(request,ready) && NativeVolumes.Same(ready,end) &&
                NativeVolumes.HasDiskPublication(end),"drive status agrees with pinned whole predecessor");
            Require(!NativeVolumes.Ready(request,ready with{NativePreviousSha256=apfs}) &&
                !NativeVolumes.Ready(request,ready with{NativeContainerId=layout.DiskId}) &&
                !NativeVolumes.Ready(request,ready with{NativeVolumeId=layout.PartitionId}) &&
                !NativeVolumes.Ready(request,ready with{NativeDisk=layout}) &&
                !NativeVolumes.Same(ready,end with{NativePreviousSha256=apfs}),"wrong scope or stale source");
            foreach(var conflict in new[]{newWhole,newApfs,end.WorkspaceSha256!,new string('0',64)})
                Require(!NativeVolumes.HasDiskPublication(end with{NativePreviousSha256=conflict}),
                    "conflicting old disk digest");
            var refFile=NativeVolumeReceipt.CaptureDisk(end);
            byte[] encoded=refFile.Encode();
            string saved=Name("新版-"+sector+".apfsreceipt");
            refFile.SaveNew(saved);
            Reject<IOException>(()=>refFile.SaveNew(saved),"keep existing independent reference");
            var loaded=NativeVolumeReceipt.Load(saved);
            Require(encoded.Length<=NativeVolumeReceipt.Limit && encoded.SequenceEqual(File.ReadAllBytes(saved)) &&
                encoded.SequenceEqual(loaded.Encode()) && loaded.Sha256==newWhole && loaded.PartitionSha256==newApfs &&
                loaded.ImageBytes==size+2L*pad && loaded.HistoryKey==null && loaded.Disk==nextLayout &&
                loaded.Matches(repeated) && !loaded.Matches(plan),"only this complete disk matches");
            Reject<InvalidOperationException>(()=>NativeVolumeReceipt.Capture(end),"not an APFS-only receipt");
            Reject<InvalidOperationException>(()=>NativeVolumeReceipt.CaptureDisk(ready),"unpublished disk");
            for(int b=0;b<encoded.Length;b++)
            {
                encoded[b]^=1;
                Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(encoded),"mutated disk reference");
                encoded[b]^=1;
            }
            string raw=System.Text.Encoding.ASCII.GetString(encoded);
            Require(!raw.Contains(whole) && !raw.Contains(end.WorkspaceSha256!) && !raw.Contains(next) &&
                raw.StartsWith("APFS Reader disk receipt v1\r\n"),"no unrelated paths or previous hashes");
            string body=raw[..raw.IndexOf("Check=",StringComparison.Ordinal)];
            byte[] Envelope(string text)=>System.Text.Encoding.ASCII.GetBytes(text+"Check="+
                HashOf(System.Text.Encoding.ASCII.GetBytes(text))+"\r\n");
            foreach(string wrong in new[]{body.Replace("History=-","History=unknown"),
                body.Replace("disk receipt","volume receipt"),body.Replace($"Sector={sector}","Sector=256"),
                body.Replace(nextLayout.PartitionId.ToString(),expected.ContainerId.ToString()),
                body.Replace(newApfs,newWhole),body.Replace("Bytes=6291456","Bytes=4194304"),
                body.Replace("Bytes=6291456","Bytes=06291456"),body.Replace("Sector=","Sector=4096\r\nSector=")})
                Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(Envelope(wrong)),
                    "reject rechecksummed invalid layout or overlapping identity");
            var alteredReceipt=NativeVolumeReceipt.Decode(Envelope(body.Replace($"Sector={sector}",$"Sector={4608-sector}")));
            Require(!alteredReceipt.Matches(repeated),"shape alone cannot authenticate the input");
            Console.WriteLine($"DISK RECEIPT  {sector}  {HashOf(encoded)}  {encoded.Length}");
            using(var result=ReopenSource.Open(next,expected))
            {
                var entry=result.Catalog.Root.Descendants().Single(n=>!n.IsFolder);
                byte[] data=new byte[version.Length];
                result.Catalog.Read(entry,0,data);
                Require(entry.Name=="成片.bin" && data.SequenceEqual(version),"bound partition, final bytes");
                result.Verify();
            }
            Require(disk.AsSpan().SequenceEqual(File.ReadAllBytes(prior)) && whole==HashOf(disk),
                "earlier disk is byte-for-byte unchanged");
            Console.WriteLine(JsonSerializer.Serialize(new{File=Path.GetFileName(next),Disk=nextLayout,
                DiskSHA256=newWhole,PartitionSHA256=newApfs,FileSHA256=HashOf(version),Xid=3,FileBytes=version.Length}));
        }
        Console.WriteLine($"PASS  {count-before} GPT reopen, independent import, changed inputs and retained originals");
    }
}
