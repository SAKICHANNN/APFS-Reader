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
        Console.WriteLine($"PASS  {count-start} closed GPT input checks");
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
            Console.WriteLine($"DISK-INPUT  {Path.GetFileName(root)} {label} {binding.DiskSha256} {binding.PartitionSha256} {expected} {next.Digest}");
        }
    }
}
