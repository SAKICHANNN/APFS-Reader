using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingDiskTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string root=ExistingScratch("existing-disk-");
        foreach(int sector in new[]{512,4096})
            foreach(bool fold in new[]{false,true})
                WorkspaceCalls.ExistingDisk(root,sector,fold);
        Console.WriteLine($"PASS  {count-start} closed GPT revision checks");
    }

    static partial class WorkspaceCalls
    {
        const int Edge=NativeDiskLayout.Padding;

        static byte[] DiskBytes(NativeDiskLayout layout,byte[] inner)
        {
            var envelope=new GptEnvelope(layout);
            byte[] disk=new byte[checked((int)layout.DiskBytes)];
            envelope.Leading.CopyTo(disk);
            inner.CopyTo(disk,Edge);
            envelope.Trailing.CopyTo(disk.AsSpan(disk.Length-Edge));
            return disk;
        }

        static void CheckEnvelope(byte[] disk,NativeDiskLayout plan)
        {
            int sector=plan.SectorBytes;
            using var source=new BufferSource(disk);
            var valid=GptEnvelope.Inspect(source);
            Require(valid.Layout==plan,"raw GPT dimensions and IDs");
            foreach(int offset in new[]{0,450,510,sector+16,2*sector+5,Edge-1,
                disk.Length-Edge,disk.Length-sector-91,disk.Length-sector+16,disk.Length-1})
            {
                disk[offset]^=1;
                try
                {
                    Reject<InvalidDataException>(()=>GptEnvelope.Inspect(source),"altered outer byte "+offset);
                }
                finally{disk[offset]^=1;}
            }

            // Add a valid unrelated partition in the leading alignment gap.
            // Both header and array checksums are correct, so enumeration
            // still reports the same single APFS partition.
            var more=disk.ToArray();
            const int bytes=128*128;
            var extra=more.AsSpan(2*sector+128,128);
            Guid.NewGuid().TryWriteBytes(extra);
            Guid.NewGuid().TryWriteBytes(extra[16..]);
            long lba=2+bytes/sector;
            WriteInt64LittleEndian(extra[32..],lba);
            WriteInt64LittleEndian(extra[40..],lba);
            var table=more.AsSpan(2*sector,bytes);
            table.CopyTo(more.AsSpan(more.Length-sector-bytes,bytes));
            foreach(int at in new[]{sector,more.Length-sector})
            {
                var h=more.AsSpan(at,92);
                WriteUInt32LittleEndian(h[88..],Bytes.Crc32(table));
                h.Slice(16,4).Clear();
                WriteUInt32LittleEndian(h[16..],Bytes.Crc32(h));
            }
            using var mixed=new BufferSource(more);
            Require(DiskLayout.Read(mixed).Single()==valid.Partition,"extra partition hidden from APFS list");
            Reject<InvalidDataException>(()=>GptEnvelope.Inspect(mixed),"must not discard a non-APFS partition");
        }

        internal static void ExistingDisk(string root,int sector,bool fold)
        {
            string label=(fold?"fold":"exact")+"-"+sector;
            string prefix=Path.Combine(root,label);
            string path=prefix+".img",journal=prefix+".apfswork";
            var inner=ExistingFixture(fold);
            var plan=NativeDiskLayout.New(sector,inner.Length);
            byte[] disk=DiskBytes(plan,inner);
            CheckEnvelope(disk,plan);
            WriteSeed(path,disk);
            string identity,expected;
            byte[] payload=ExistingBody(17,65539);
            using(var session=Session.Image(path))
            {
                var view=session.Inspect(session.Layout.Single());
                var tree=session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"original space review");
                identity=session.WorkspaceIdentity();
                using var lab=new Lab(tree,journal,identity:identity,imageAttributes:true);
                lab.Log.StartFingerprint();
                var h=lab.Open(@"\hardlink");
                var moved=lab.Open(@"\empty");
                var note=lab.New(@"\note");
                Require(lab.Put(h,[3,2,1],5)==0 && lab.Put(note,payload)==0 &&
                    lab.Fs.Rename(moved.Node,moved.Desc,@"\empty",@"\renamed",false)==0,
                    "edit through the disk catalog");
                lab.Close(h);lab.Close(note);lab.Close(moved);
                Require(lab.Fs.Drain() && lab.Stops==0,"clean disk workspace close");
                expected=lab.Log.Fingerprint!;
            }
            var (digest,generation)=CheckDiskReplay(prefix,plan,disk,inner,identity,expected,payload);
            var result=SaveEditedDisk(prefix,plan,disk,inner,expected,digest,generation,payload,sector==512 && !fold);
            var (review,recovered)=DiskRecovery(prefix,result,identity);
            Console.WriteLine($"DISK-INPUT  {Path.GetFileName(root)} {label} {result.SourceSha256} "+
                $"{result.SourcePartitionSha256} {expected} {digest} {result.Sha256} {review} {recovered}");
        }

        static (string Digest,long Generation) CheckDiskReplay(string prefix,NativeDiskLayout plan,byte[] disk,
            byte[] inner,string identity,string expected,byte[] payload)
        {
            string path=prefix+".img",journal=prefix+".apfswork";
            using var input=new ImageSource(path);
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>new ExistingVolume.DiskBinding(input,new(true)),
                "cancel before inspection");
            Reject<OperationCanceledException>(()=>new ExistingVolume.DiskBinding(input,stop.Token,
                (at,total)=>{if(at>0 && at<total)stop.Cancel();}),"cancel while checking the partition");
            long last=-1;
            var binding=new ExistingVolume.DiskBinding(input,default,(at,total)=>
            {
                Require(total==disk.Length && at>=last && at<=total,"whole disk hash progress");
                last=at;
            });
            Require(last==disk.Length && binding.Layout==plan && binding.Identity==identity &&
                binding.DiskSha256==Convert.ToHexString(SHA256.HashData(disk)) &&
                binding.PartitionSha256==Convert.ToHexString(SHA256.HashData(inner)),
                "session identity and distinct raw digests");
            using var pin=WorkspaceFileGuard.Examine(journal);
            using var log=new WorkspaceLog(pin.Stream,identity,false);
            var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,expected);
            var flat=new ExistingVolume.SourceBinding(binding.Source,default);
            Require(flat.Identity!=identity,"partition is not the disk");
            Reject<InvalidDataException>(()=>ExistingVolume.Editor.BorrowReplay(flat,log,receipt,default),
                "wrong aperture");
            string other=prefix+"-other.img";
            WriteSeed(other,DiskBytes(plan with{DiskId=Guid.NewGuid()},inner));
            using var alternate=new ImageSource(other);
            var different=new ExistingVolume.DiskBinding(alternate,default);
            Require(different.PartitionSha256==binding.PartitionSha256 && different.Identity!=identity &&
                different.Layout.PartitionId==plan.PartitionId,"only the disk identity changed");
            Reject<InvalidDataException>(()=>ExistingVolume.Editor.BorrowReplay(different,log,receipt,default),
                "same APFS, same partition, different disk");
            var next=ExistingVolume.Editor.BorrowReplay(binding,log,receipt,default);
            var linked=Contents(binding.Source.View,"dir/file");
            new byte[]{3,2,1}.CopyTo(linked,5);
            Require(next.Checkpoint.Xid==5 && next.PreviousXid==4 && next.Volume.Uuid==binding.Source.Volume.Uuid &&
                next.View.Find("empty")==null && next.View.Find("renamed")!.ObjectId==18 &&
                Contents(next.View,"hardlink").SequenceEqual(linked) &&
                Contents(next.View,"dir/file").SequenceEqual(linked) && Contents(next.View,"note").SequenceEqual(payload),
                "disk journal replay inside original APFS volume");
            Require(receipt==WorkspaceReceipt.Capture(log,pin.Stream,identity,expected) && input.SameFile,
                "pinned originals retained");
            return (next.Digest,receipt.Generation);
        }

        static DiskRevisionResult SaveEditedDisk(string prefix,NativeDiskLayout plan,byte[] disk,byte[] inner,
            string expected,string planned,long generation,byte[] payload,bool faults)
        {
            string path=prefix+".img",journal=prefix+".apfswork",saved=prefix+"-saved.img";
            string other=prefix+"-other.img",unused=prefix+"-unused.img";
            DiskRevisionResult Save(string name,CancellationToken cancel=default,RevisionWatch? progress=null)=>
                NativeImages.SaveDiskRevision(path,journal,name,expected.ToLowerInvariant(),cancel,progress);
            static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
            Reject<IOException>(()=>Save(path),"no in-place GPT edits");
            Reject<IOException>(()=>Save(prefix+".apfs"),"no flat destination for a disk");
            Reject<ArgumentException>(()=>NativeImages.SaveDiskRevision(path,journal,unused,new string('0',64)),
                "missing saved check");
            Reject<InvalidDataException>(()=>NativeImages.SaveDiskRevision(path,journal,unused,new string('B',64)),
                "stale saved check");
            Reject<InvalidDataException>(()=>NativeImages.SaveDiskRevision(other,journal,unused,expected),
                "same volume, different disk");
            Reject<OperationCanceledException>(()=>Save(unused,new(true)),"cancel before opening originals");
            using(var held=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
                Reject<IOException>(()=>Save(unused),"in-use disk workspace");
            if(faults)
            {
                string bad=prefix+"-gap.img";
                var tampered=disk.ToArray();
                tampered[Edge-1]=1;
                WriteSeed(bad,tampered);
                Reject<InvalidDataException>(()=>NativeImages.SaveDiskRevision(bad,journal,unused,expected),
                    "unknown data in the alignment gap");
                foreach(string phase in new[]{"Writing the edited copy","Checking the complete GPT image",
                    "Rechecking both originals","Rechecking the complete GPT image"})
                {
                    using var stop=new CancellationTokenSource();
                    Reject<OperationCanceledException>(()=>Save(unused,stop.Token,new(update=>
                    {
                        if(update.Step==phase && (phase!="Writing the edited copy" || update.Count>0) &&
                            (phase!="Rechecking the complete GPT image" || update.Count==disk.Length))
                            stop.Cancel();
                    })),"cancel at "+phase);
                    Require(stop.IsCancellationRequested && !File.Exists(unused),"no final name after cancellation");
                }
                string race=prefix+"-late.img";
                Reject<IOException>(()=>Save(race,progress:new(update=>
                {
                    if(update.Step=="Rechecking both originals")WriteSeed(race,[4,5,6]);
                })),"competing file arrived after GPT readback");
                Require(File.ReadAllBytes(race) is [4,5,6],"preserve late arrival");
            }
            Require(!File.Exists(unused) && !File.Exists(saved),"refused saves leave no published image");
            var result=Save(saved);
            var layout=result.Layout;
            Guid[] ids=[plan.DiskId,plan.PartitionId,layout.DiskId,layout.PartitionId,result.ContainerId,result.VolumeId];
            Require(ids.Distinct().Count()==ids.Length && layout.SectorBytes==plan.SectorBytes &&
                layout.PartitionBytes==plan.PartitionBytes,"new GPT identities, same disk geometry");
            Reject<IOException>(()=>Save(saved),"never replace the result");
            byte[] bytes=File.ReadAllBytes(saved);
            Require(result.Path==saved && result.Sha256==Hash(bytes) && result.Bytes==disk.Length &&
                result.PartitionSha256==planned && planned==Hash(bytes.AsSpan(Edge,inner.Length)) &&
                result.WorkspaceSha256==expected && result.Generation==generation &&
                result.SourceSha256==Hash(disk) && result.SourcePartitionSha256==Hash(inner) &&
                File.ReadAllBytes(path).SequenceEqual(disk) && Hash(File.ReadAllBytes(journal))==expected,
                "complete receipt and originals unchanged");
            using var source=new BufferSource(bytes);
            Require(GptEnvelope.Inspect(source).Layout==layout,"reopen both tables of published copy");
            using var image=Session.Image(saved);
            var part=image.Layout.Single();
            var view=image.Inspect(part);
            var tree=image.Read(view.Selection.Volumes.Single());
            Require(image.CheckSpace().Consistent && view.Container.Uuid==result.ContainerId &&
                view.Container.Latest.Xid==5 && tree.Volume.Uuid==result.VolumeId &&
                tree.Find("renamed")?.ObjectId==18 && Contents(tree,"note").SequenceEqual(payload),
                "ordinary reader sees the new checkpoint");
            var prior=image.Inspect(part,4);
            var old=image.Read(prior.Selection.Volumes.Single());
            Require(old.Find("empty")?.ObjectId==18 && old.Find("renamed")==null && old.Find("note")==null &&
                old.Volume.Uuid==result.VolumeId && old.ComputeHash(old.Find("dir/compressed-lzfse-fork")!)==
                "5f46d97f947137dcf974fc19914c547acd18fcdb25124c846c1100f8b3fbca5f" &&
                tree.ComputeHash(tree.Find("dir/compressed-lzfse-fork")!)==old.ComputeHash(old.Find("dir/compressed-lzfse-fork")!),
                "original APFS checkpoint and compressed data retained");
            return result;
        }
    }
}
