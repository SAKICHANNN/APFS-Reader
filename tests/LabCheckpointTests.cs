using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCheckpointTests(string root)
    {
        const int block=4096;
        const string sourceHash="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
        const string previousHash="59277d20be495ed2436c1198cb3ffb91af45d645d5cbac80b136ad3b32bfd5cb";
        static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexStringLower(SHA256.HashData(data));
        string path=Path.Combine(root,"fixtures","case_sensitive.img");
        var pinned=File.ReadAllBytes(path);
        Require(Hash(pinned)==sourceHash,"pinned APFS lab source");
        var before=pinned.AsSpan(95*block,16).ToArray();
        Require(Hash(before)==previousHash,"original data fork");
        using var original=new BufferSource(pinned);
        var old=Open(original);
        // Four compressed siblings (two external resource forks) require
        // the optional native decoder. Never count unavailable streams as checked.
        int streams=NativeDecoder.Available?9:7;
        Require(old.Log.Count("data.unsupported")== (NativeDecoder.Available?0:4),
            "expected decoder availability");
        Console.WriteLine($"LAB  source allocation {old.Allocations}, decoder={NativeDecoder.Available}");
        var names=old.Root.Descendants().Select(e=>(e.OriginalPath,e.ObjectId,e.Kind)).ToArray();
        Require(names.Length==44 && old.Volume.Xid==4,"original catalog");

        Reject<ArgumentOutOfRangeException>(()=>LabCheckpoint.Rewrite(pinned,[]),"zero length");
        Reject<ArgumentOutOfRangeException>(()=>LabCheckpoint.Rewrite(pinned,new byte[block+1]),"two blocks");
        Reject<InvalidDataException>(()=>LabCheckpoint.Rewrite(pinned.AsSpan(1),before),"short image");
        var fake=pinned.ToArray();
        fake[202*block+64]^=1;
        FixtureChecksum(fake.AsSpan(202*block,block));
        Reject<InvalidDataException>(()=>LabCheckpoint.Rewrite(fake,before),"resealed foreign volume");
        fake=pinned.ToArray();
        fake[^1]^=1;
        Reject<InvalidDataException>(()=>LabCheckpoint.Rewrite(fake,before),"changed free space");

        void CheckView(Selection selection,ulong xid,int free,byte[] expected)
        {
            var view=selection.Read(selection.Volumes.Single());
            var review=selection.CheckSpace(view);
            Require(view.Volume.Xid==xid && selection.Checkpoint.Xid==xid &&
                !view.Partial && view.Historical==(xid!=5) && view.Volume.AllocatedBlocks==98,
                "selected exact lab checkpoint "+xid);
            Require(review is {Complete:true,Consistent:true} && review.ComparedStreams==streams &&
                review.CountedFreeBytes==free*block && review.ReportedFreeBytes==free*block &&
                view.Allocations is {Complete:true,Records:9,Conflicts:0} && view.Allocations.Matched==streams &&
                view.Log.Count("data.unsupported")==old.Log.Count("data.unsupported"),
                $"lab space and ownership {xid}: {review} {view.Allocations}");
            Require(names.SequenceEqual(view.Root.Descendants().Select(e=>(e.OriginalPath,e.ObjectId,e.Kind))),
                "every directory name and inode preserved");
            foreach(var alias in new[]{"dir/file","hardlink"})
            {
                var file=view.Find(alias)!;
                Require(file is {Readable:true,VisibleNames:2,ObjectId:20,LinkCountDiffers:false,
                    Inode.LinkCount:2,Allocation:AllocationCheck.Matched} && file.Length==expected.Length,
                    "shared inode length and allocation "+alias);
                Require(file.Inode!.WriteGeneration==(xid==5?3u:2u),"write generation "+alias);
                Require(Contents(view,alias).AsSpan().SequenceEqual(expected) &&
                    view.ComputeHash(file)==Hash(expected),"independent alias read and hash "+alias);
            }
        }

        void Verify(byte[] image,byte[] payload)
        {
            Require(image.Length==pinned.Length && !ReferenceEquals(image,pinned),"isolated output");
            var data=image.AsSpan(205*block,block);
            Require(data[..payload.Length].SequenceEqual(payload) &&
                !data[payload.Length..].ContainsAnyExcept((byte)0),"data and slack");
            var stream=image.AsSpan(206*block+2376+112,40);
            Require(ReadInt64LittleEndian(stream)==payload.Length && ReadInt64LittleEndian(stream[8..])==block &&
                ReadInt64LittleEndian(stream[24..])==16+payload.Length,"dstream size, allocation and writes");
            using var src=new BufferSource(image);
            var container=new Container(src);
            CheckView(container.OpenBest(),5,810,payload);
            CheckView(container.Inspect(container.Checkpoints.Single(x=>x.Xid==4)),4,819,before);
            CheckView(container.Inspect(container.Checkpoints.Single(x=>x.Xid==3)),3,822,before);
        }

        // Project the sole metadata correction back to the original Python
        // vectors. Never return this projection to a filesystem caller.
        static string PythonControl(byte[] image)
        {
            var projected=image.ToArray();
            var leaf=projected.AsSpan(206*4096,4096);
            WriteUInt32LittleEndian(leaf[(2376+64)..],2);
            FixtureChecksum(leaf);
            return Hash(projected);
        }

        var reference="APFS COW lab v1\n"u8.ToArray();
        var result=LabCheckpoint.Rewrite(pinned,reference);
        Verify(result,reference);
        Require(PythonControl(result)=="9275becf5a9c3cd96d9e78b5191165bd8444675341bc36906933b8bfea90d87a",
            "generation-normalized match to Python clean image");
        Reject<InvalidDataException>(()=>LabCheckpoint.Rewrite(result,before),"no chained checkpoints");
        using(var reader=new BufferSource(result))
        {
            var container=new Container(reader);
            var retired=container.Inspect(container.Checkpoints.Single(x=>x.Xid==2));
            var review=retired.CheckSpace(retired.Read(retired.Volumes.Single()));
            Require(!review.Consistent && !review.Complete && review.Failure!=null,
                "XID 2 CIB reuse remains visible");
        }
        int[] changed=[0,1,2,23,24,25,26,65,79,80,205,206,207,208,209,210,211,212,213];
        Require(changed.SequenceEqual(Enumerable.Range(0,1024).Where(n=>
            !result.AsSpan(n*block,block).SequenceEqual(pinned.AsSpan(n*block,block)))),"exact write set");
        foreach(int n in changed.Except([65,80,205]))
            Require(Bytes.Valid(result.AsSpan(n*block,block)),"APFS object checksum "+n);

        // Model the final writes in reverse. A partial block-zero refresh
        // is not a safe commit primitive even with a valid descriptor ring.
        var torn=result.ToArray();
        pinned.AsSpan(512,block-512).CopyTo(torn.AsSpan(512));
        using(var bad=new BufferSource(torn))
            Reject<InvalidDataException>(()=>new Container(bad),"torn block zero");
        pinned.AsSpan(0,block).CopyTo(result);
        Require(PythonControl(result)=="f7c45ebb51e8c7703ee5a1360912e39a2240427e67c19216f74d087a0f9f57aa",
            "generation-normalized match to Python ring publication");
        Verify(result,reference);
        pinned.AsSpan(2*block,block).CopyTo(result.AsSpan(2*block));
        using(var staged=new BufferSource(result))
        {
            var last=new Container(staged).OpenBest();
            var view=last.Read(last.Volumes.Single());
            Require(last.Checkpoint.Xid==4 && view.ComputeHash(view.Find("dir/file")!)==previousHash,
                "pre-publication view");
        }

        var random=new Random(2545);
        int[] lengths=[1,2,15,16,17,511,512,513,1023,2048,4095,4096,
            ..Enumerable.Range(0,12).Select(_=>random.Next(1,block+1))];
        foreach(int length in lengths)
        {
            var payload=new byte[length];
            random.NextBytes(payload);
            var pristine=payload.ToArray();
            Verify(LabCheckpoint.Rewrite(pinned,payload),pristine);
            Require(payload.AsSpan().SequenceEqual(pristine),"unchanged caller payload");
        }
        Verify(LabCheckpoint.Rewrite(pinned,new byte[block]),new byte[block]);
        Verify(LabCheckpoint.Rewrite(pinned,pinned.AsSpan(95*block,16)),before);
        Require(Hash(pinned)==sourceHash && Hash(File.ReadAllBytes(path))==sourceHash &&
            old.ComputeHash(old.Find("dir/file")!)==previousHash,"mother image and old reader unchanged");
        Console.WriteLine($"PASS  native checkpoint, two Python vectors, {lengths.Length} variable writes, retained XIDs 3/4 and rejection cases");
    }
}
