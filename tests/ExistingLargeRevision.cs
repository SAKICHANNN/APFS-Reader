using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Full-size regular files on NTFS. The only inputs are generated
    // APFS pages. The host, discovery and drive letters are never started.
    public static void LargeRevision(int mib,bool session,int sector=0)
    {
        Require((sector==0?mib is 1024 or 4096 or 16384 or 65536:
            sector is 512 or 4096 && mib is 192 or 512 or 1024 or 4096 or 16384 or 65536) &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"checkout test sizes");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        string prefix=sector!=0?(session?"large-disk-session-":"large-disk-"):session?"large-session-":"large-copy-";
        using var folder=new InputPath(ExistingScratch(prefix));
        Require(Path.GetDirectoryName(folder.Folder)==scratch.Folder &&
            !Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"dedicated large test folder");
        Require(new DriveInfo(folder.Folder[..3]).AvailableFreeSpace>2L<<30,"space for two sparse copies");
        MountRuntime.Prepare();
        int before=count;
        WorkspaceCalls.LargeRevision(mib,folder.Folder,session,sector);
        string kind=sector!=0?(session?"disk session":"disk"):session?"session":"stored revision";
        Console.WriteLine($"PASS  {count-before} large {kind} checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void LargeRevision(int mib,string root,bool edit,int sector)
        {
            string ext=sector==0?".apfs":".img";
            string path=Path.Combine(root,"source"+ext),output=Path.Combine(root,"saved"+ext);
            string edits=Path.Combine(root,"edits.apfswork");
            const string name="source.bin";
            const int at=65535;
            var body=ExistingBody(20,190017);
            var patch=ExistingBody(21,65541);
            var note=ExistingBody(22,919);
            int Read(long offset,Span<byte> span)
            {
                body.AsSpan((int)offset,span.Length).CopyTo(span);
                return span.Length;
            }

            var active=ChunkVolume.Create(mib,Guid.NewGuid(),Guid.NewGuid(),"Large example",ExistingStamp-10000);
            var g=active.Layout;
            Console.WriteLine($"START  {Path.GetFileName(root)} {g.Length}");
            string digest,whole="";
            var disk=sector==0?null:NativeDiskLayout.New(sector,g.Length);
            try
            {
                for(int i=2;i<=4;i++)
                {
                    var next=active.Next(ExistingStamp+(ulong)i*1000,
                        [new(16,2,name,body.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                    active.Dispose();
                    active=next;
                }
                byte[] marker=new byte[Bs];
                marker[^1]=0xC7;
                using var view=active.View.Overlay(new Dictionary<int,byte[]>{{g.Blocks-1,marker}});
                var source=ExistingVolume.InspectGenerated(view);
                Require(source.Available(g.Blocks-1),"test marker in free space");
                var first=((ExtentData)source.View.Find(name)!.Data!).Parts[0].Physical;
                Require(first>g.Length/4 && (mib<16384 || first>1L<<32) &&
                    (mib<65536 || first>1L<<34 && g.Chunks==512 && g.Cibs==5),"distant physical data extent");
                Console.WriteLine($"OFFSET  {first}");
                CopyLayout plan;
                if(disk==null)
                {
                    plan=new CopyLayout(source);
                    digest=plan.Digest;
                }
                else
                {
                    var layout=source.DiskDigests(new GptEnvelope(disk),default,null,planCopy:true);
                    (whole,digest,plan)=(layout.Disk,layout.Partition,layout.Copy!);
                    CheckDiskGaps(root,plan,disk);
                }
                Require(plan.RequiredBytes<256L*MiB,"source allocation bound");
                using var stage=disk==null?FreshImageFile.CreateCopy(path,plan):
                    FreshImageFile.CreateDiskCopy(path,disk,plan);
                var buffer=new byte[CopyLayout.Unit];
                for(long pos=0;pos<view.Length;pos+=buffer.Length)
                {
                    view.Read(pos,buffer);
                    stage.Append(buffer);
                }
                using(var file=stage.Seal())
                {
                    var box=new Container(file);
                    var selected=box.Inspect(box.Latest);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(box.Latest.Xid==4 && stage.Sha256==digest && selected.CheckSpace(tree).Consistent &&
                        Contents(tree,name).SequenceEqual(body),"reopen stored original");
                }
                if(disk!=null)Require(stage.FinalDiskDigest()==whole,"source disk and partition digests");
                stage.Commit();
            }
            finally{active.Dispose();}
            Console.WriteLine($"ORIGINAL  {digest} {Allocated(path)}");
            if(edit)
            {
                string journal=NativeVolumes.WorkspacePath(output);
                var end=EditLarge(path,output,digest,g.Length,patch,note,disk,disk==null?null:whole);
                VerifyLarge(g,root,digest,journal,end.WorkspaceSha256!,end.NativeSha256!,
                    end.ContainerId,end.VolumeId,body,patch,note,true,end.NativeDisk);
                if(disk!=null)
                {
                    Require(NativeVolumes.HasDiskPublication(end) && end.NativeExistingDisk!.Layout==disk &&
                        end.NativeDisk!.SectorBytes==sector && end.NativeDisk.DiskId!=disk.DiskId &&
                        end.NativeDisk.PartitionId!=disk.PartitionId && end.NativeExistingDisk.PartitionSha256==digest &&
                        end.NativeExistingSha256==whole && end.NativeDiskSha256==CopyHash(output),
                        "published disk file, partition and original receipts");
                    Console.WriteLine($"DISK  {sector} {whole} {end.NativeDiskSha256}");
                }
                return;
            }
            string check;
            using(var session=Session.Image(path))
            {
                var view=session.Inspect(session.Layout.Single());
                var tree=session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"session space");
                using var lab=new Lab(tree,edits,identity:session.WorkspaceIdentity(),imageAttributes:true);
                lab.Log.StartFingerprint();
                var file=lab.Open(@"\"+name);
                var doc=lab.New(@"\note",HintsForNote);
                Require(lab.Put(file,patch,at)==0 && lab.Put(doc,note)==0,"journal writes");
                lab.Close(file);lab.Close(doc);
                Require(lab.Fs.Drain() && lab.Stops==0,"journal close");
                check=lab.Log.Fingerprint!;
            }
            Require(check==CopyHash(edits),"sealed journal bytes");
            string last="";
            long written=0;
            int reads=0;
            long seen=-1;
            var watch=new RevisionWatch(update=>
            {
                if(update.Step is "Checking the complete GPT image" or "Rechecking the complete GPT image")
                {
                    Require(disk!=null && update.Total==disk.DiskBytes && reads<2 &&
                        update.Step==(reads==0?"Checking the complete GPT image":"Rechecking the complete GPT image") &&
                        (seen<0?update.Count==0:update.Count==Math.Min(seen+16L*MiB,update.Total.Value)),
                        "bounded disk read progress in the right phase");
                    seen=update.Count;
                    if(seen==update.Total){reads++;seen=-1;}
                }
                if(update.Step!=last)
                {
                    last=update.Step;
                    Console.WriteLine($"STEP  {last} {update.Total}");
                }
                if(update.Step=="Writing the edited copy")written=update.Count;
            });
            if(disk!=null)
            {
                if(mib==192)
                {
                    var prior=System.IO.Directory.GetFiles(root).ToHashSet();
                    using var stop=new CancellationTokenSource();
                    Reject<OperationCanceledException>(()=>NativeImages.SaveDiskRevision(path,edits,output,check,
                        stop.Token,new RevisionWatch(step=>
                        {
                            if(step.Step=="Writing the edited copy" && step.Count>=2L*CopyLayout.Unit)
                                stop.Cancel();
                        })),"cancel inside the sparse partition");
                    var unfinished=System.IO.Directory.GetFiles(root).Except(prior).Single();
                    Require(stop.IsCancellationRequested && !File.Exists(output) && unfinished.EndsWith(".partial",
                        StringComparison.Ordinal) && File.GetAttributes(unfinished).HasFlag(FileAttributes.SparseFile) &&
                        CopyHash(edits)==check,"canceled disk held back, journal still intact");
                }
                var resultDisk=NativeImages.SaveDiskRevision(path,edits,output,check,progress:watch);
                var layout=resultDisk.Layout;
                Require(reads==2 && resultDisk.SourceSha256==whole && resultDisk.SourcePartitionSha256==digest &&
                    resultDisk.WorkspaceSha256==check && resultDisk.Bytes==g.Length+2*MiB &&
                    resultDisk.Files==2 && resultDisk.Folders==0 && resultDisk.DataBytes==body.Length+note.Length &&
                    written==g.Length-CopyLayout.Unit && layout.SectorBytes==sector && layout.DiskId!=disk.DiskId &&
                    layout.PartitionId!=disk.PartitionId && Allocated(path)>0 && Allocated(path)<256L*MiB,
                    "large disk revision and receipt");
                if(mib==192)
                {
                    var review=NativeImages.ReviewDiskRevision(path,edits);
                    string recovered=Path.Combine(root,"recovered.img");
                    Require(review.MinimumFreeBytes==Allocated(output)+FreshImageFile.ReserveBytes &&
                        review.SourceSha256==whole && review.WorkspaceSha256==check &&
                        review.PlannedPartitionSha256==resultDisk.PartitionSha256 && !File.Exists(recovered),
                        "sparse preview includes both GPT edges and the reserve");
                    var saved=NativeImages.RecoverDiskRevision(path,edits,recovered,review.ReviewId);
                    Require(saved==resultDisk with{Path=recovered,Layout=saved.Layout,Sha256=saved.Sha256} &&
                        saved.Sha256!=resultDisk.Sha256 && CopyHash(recovered)==saved.Sha256 &&
                        Allocated(recovered)==Allocated(output),"sparse review copy published with fresh IDs");
                }
                VerifyLarge(g,root,digest,edits,check,resultDisk.PartitionSha256,resultDisk.ContainerId,
                    resultDisk.VolumeId,body,patch,note,false,layout);
                Console.WriteLine($"DISK  {sector} {whole} {resultDisk.Sha256}");
                return;
            }
            var result=NativeImages.SaveRevision(path,edits,output,check,progress:watch);
            long sourceBytes=Allocated(path),used=Allocated(output);
            Require(result.SourceSha256==digest && result.WorkspaceSha256==check && result.Bytes==g.Length &&
                result.Files==2 && result.Folders==0 && result.DataBytes==body.Length+note.Length &&
                written==g.Length-CopyLayout.Unit && sourceBytes>0 && sourceBytes<256L*MiB &&
                used>0 && used<256L*MiB && File.GetAttributes(output).HasFlag(FileAttributes.SparseFile),
                "large release and independent allocation bounds");
            VerifyLarge(g,root,digest,edits,check,result.Sha256,result.ContainerId,result.VolumeId,body,patch,note,false);
        }

        static void CheckDiskGaps(string root,CopyLayout plan,NativeDiskLayout disk)
        {
            string unused=Path.Combine(root,"unused.img");
            var wrong=NativeDiskLayout.New(4096,disk.PartitionBytes==192L*MiB?512L*MiB:192L*MiB);
            Reject<InvalidOperationException>(()=>FreshImageFile.CreateDiskCopy(unused,wrong,plan),
                "copy map belongs to a different partition length");
            Reject<InvalidOperationException>(()=>FreshImageFile.CreateDiskCopy(unused,
                NativeDiskLayout.New(512,4L*MiB),plan),"no sparse plan for dense GPT");
            using var file=WorkspaceFileGuard.StageDisk(unused,disk,plan);
            Require(file.InitialRegion(disk.DiskBytes,ImageAllocation.SparseCopy)==plan.RequiredBytes+2L*MiB,
                "both GPT pads included in the reservation");
            new GptEnvelope(disk).Initialize(file);
            var gap=plan.Holes().First();
            // Allocate the very last byte of a translated gap. Looking up
            // the same offset without adding the prefix would miss it.
            file.Stream.Position=disk.PartitionStart+gap.At+gap.Bytes-1;
            file.Stream.WriteByte(0xA9);
            file.Stream.Flush(true);
            Reject<IOException>(file.VerifyStage,"unexpected allocation at end of translated hole");
            Require(!File.Exists(unused),"unverified stage never published");
        }

        static void VerifyLarge(ChunkLayout g,string root,string digest,string edits,string check,
            string released,Guid containerId,Guid volumeId,byte[] body,byte[] patch,byte[] note,bool session,
            NativeDiskLayout? disk=null)
        {
            const string name="source.bin";
            const int at=65535;
            string output=Path.Combine(root,disk==null?"saved.apfs":"saved.img");
            long used=Allocated(output);
            Require(used>0 && used<256L*MiB && File.GetAttributes(output).HasFlag(FileAttributes.SparseFile) &&
                new FileInfo(output).Length==(disk?.DiskBytes??g.Length) && released!=digest,"preserved sparse output");
            ulong last=session?6UL:5UL;
            byte[] edited=body.ToArray();
            patch.CopyTo(edited,at);
            using var input=new ImageSource(output);
            ISource saved=input;
            if(disk!=null)
            {
                var parts=GptEnvelope.Inspect(input);
                Require(parts.Layout==disk,"both published GPT tables");
                saved=parts.Partition.Open(input);
            }
            var container=new Container(saved);
            Require(container.Uuid==containerId && container.Log.IsEmpty &&
                container.Checkpoints.Select(x=>x.Xid).SequenceEqual(new[]{last,last-1,last-2}),"retained checkpoints");
            foreach(var cp in container.Checkpoints)
            {
                var selected=container.Inspect(cp);
                var tree=selected.Read(selected.Volumes.Single());
                var space=selected.CheckSpace(tree);
                Require(space.Consistent && space.Chunks==g.Chunks && space.Groups==g.Cibs &&
                    tree.Volume.Uuid==volumeId && Contents(tree,name).SequenceEqual(cp.Xid>=5?edited:body),
                    "old and current contents and allocation");
                if(cp.Xid==last)
                    Require(Contents(tree,"note").SequenceEqual(note) &&
                        WindowsFileHints.Read(tree,tree.Find("note")!)==HintsForNote,"new item and hint");
                else Require(tree.Find("note")==null,"new name absent in history");
            }
            Span<byte> tail=stackalloc byte[1];
            saved.Read(g.Length-1,tail);
            Require(tail[0]==0xC7 && check==CopyHash(edits),"preserved unallocated marker and journal");
            Console.WriteLine($"LARGE  {Path.GetFileName(root)} {g.Length} {digest} {check} {released} {used}");
        }

        const uint HintsForNote=WindowsFileHints.NotIndexed;
    }
}
