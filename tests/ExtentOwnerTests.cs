using Apfs.Core;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void ExtentOwnerTests(string root)
    {
        const ulong unknown=0xffff_ffff_ffff_fffeUL;
        const string bodyHash="fb0d34965f5915fe644ad9f952ee4f2e7e393b4e1c63bbc1f123b46869b347aa";
        const string resourceHash="8fb6c6b849e7e32fc4cd8dbf170a3aa70f1d3327aa1ec7847895cc34ef668fc8";
        const string splitHash="c8b4a2788a0ca0e98edd099ce65d97005784f71b42c204595fcd59f09f9349fd";
        var sample=File.ReadAllBytes(Path.Combine(root,"sample","References.apfs"));
        Require(Convert.ToHexString(SHA256.HashData(sample))=="57486668F7636A34E354EE017DBC131FA48413EC206B3A6D0B937C1B5E05BCB4",
            "pinned two-volume physical reference fixture");

        // tools/scenarios.py references(): page 74 covers 55 (body) and 56/57
        // (one logical run). Page 73 covers shared, cloned and xattr blocks.
        Catalog Read(ulong body=3001,ulong first=3002,ulong second=3002,ulong resource=3001,
            ulong shared=4003,ulong clone=4004,bool gap=false,bool overlap=false)
        {
            var copy=(byte[])sample.Clone();
            var low=copy.AsSpan(74*4096,4096);
            var high=copy.AsSpan(73*4096,4096);
            static void Owner(Span<byte> page,int slot,ulong owner)
                =>WriteUInt64LittleEndian(page[(4096-20*slot+8)..],owner);
            Owner(low,1,body);Owner(low,2,first);Owner(low,3,second);
            Owner(high,1,shared);Owner(high,2,clone);Owner(high,3,resource);
            if(gap)WriteUInt64LittleEndian(low[(56+24+16)..],(2UL<<60)+58);
            if(overlap)WriteUInt64LittleEndian(low[(4096-40)..],(1UL<<60)+2);
            FixtureChecksum(low);FixtureChecksum(high);
            var selection=new Container(new BufferSource(copy)).OpenBest();
            return selection.Read(selection.Volumes.Last());
        }

        static void Counts(Catalog tree,int matched,int uncheckedStreams,int conflicts,string label)
        {
            var report=tree.Allocations;
            Require(report is {Complete:true,Pages:3,Records:6,Shared:2} && report.Matched==matched &&
                report.Unchecked==uncheckedStreams && report.Conflicts==conflicts &&
                tree.NeedsAttention==(conflicts!=0) && !tree.Faulted,$"{label}: {report}");
        }

        foreach(ulong marker in new[]{0UL,ulong.MaxValue,unknown})
        {
            var tree=Read(first:marker);
            Counts(tree,2,1,0,$"unknown first physical owner {marker:X16}");
            var split=tree.Find("二段.bin")!;
            Require(split is {Readable:true,Allocation:AllocationCheck.NotChecked} && tree.ComputeHash(split)==splitHash,
                "an inconclusive segment cannot be upgraded by a matching segment");
            var both=Read(body:marker,resource:marker,second:marker);
            Counts(both,0,3,0,$"unresolved data and xattr {marker:X16}");
            var file=both.Find("打开我.txt")!;
            Require(file is {Readable:true,Allocation:AllocationCheck.NotChecked,
                Resource:{Readable:true,Allocation:AllocationCheck.NotChecked}} &&
                both.ComputeHash(file)==bodyHash && both.ComputeHash(file,attribute:file.Resource)==resourceHash,
                "independent body and xattr remain readable with their own bytes");
            Require(both.Find("二段.bin")?.Allocation==AllocationCheck.NotChecked,
                "a later inconclusive segment overrides an earlier match");
        }
        var extraOnly=Read(resource:unknown);
        Counts(extraOnly,2,1,0,"unknown xattr owner on a matched body");
        var holder=extraOnly.Find("打开我.txt")!;
        Require(holder is {Readable:true,Allocation:AllocationCheck.Matched,
            Resource:{Readable:true,Allocation:AllocationCheck.NotChecked}} &&
            extraOnly.ComputeHash(holder,attribute:holder.Resource)==resourceHash,
            "xattr owner is assessed independently of the matched body");
        var aliases=Read(shared:unknown,clone:unknown,resource:3050);
        Counts(aliases,3,0,0,"physical sharing and clone flag retain precedence");
        Require(aliases.Find("共享.bin") is {Readable:true,Allocation:AllocationCheck.Shared} &&
            aliases.Find("克隆.bin") is {Readable:true,Allocation:AllocationCheck.Shared} &&
            aliases.Find("打开我.txt")?.Resource?.Allocation==AllocationCheck.Matched,
            "shared, clone and xattr stream id classifications");

        foreach(var tree in new[]{Read(first:unknown,second:3001),Read(first:3001,second:unknown),
            Read(first:unknown,gap:true),Read(first:~2UL)})
        {
            Counts(tree,2,0,1,"explicit mismatch or gap takes precedence");
            var split=tree.Find("二段.bin")!;
            Require(!split.Readable && tree.Log.Count("data.layout")==1 && tree.Find("打开我.txt")!.Readable,
                "conflicting extent stays isolated");
            Reject<IOException>(()=>tree.Read(split,0,new byte[1]),"no bytes before unresolved conflict");
        }
        var wrong=Read(body:unknown,resource:9000);
        Counts(wrong,1,1,1,"foreign xattr owner on a readable body");
        var parent=wrong.Find("打开我.txt")!;
        Require(parent is {Readable:true,Allocation:AllocationCheck.NotChecked,Resource.Readable:false} &&
            wrong.Log.Count("attribute.layout")==1 && wrong.ComputeHash(parent)==bodyHash,
            "unknown body owner does not excuse another attribute owner");
        Reject<IOException>(()=>wrong.Read(parent,0,new byte[1],parent.Resource),"blocked resource");
        var crossed=Read(body:3002,resource:unknown);
        Counts(crossed,1,0,1,"foreign body remains blocked and its xattrs stay detached");
        Require(crossed.Find("打开我.txt") is {Readable:false,Resource:null},"no attribute bypass on blocked body");
        var overlap=Read(first:unknown,overlap:true);
        Require(overlap.NeedsAttention && overlap.Log.Count("reference.partial")==1 &&
            overlap.Allocations is {Complete:false,Records:0,Matched:0,Unchecked:5,Shared:0,Conflicts:0},
            "an overlapping reference tree remains unusable despite an unknown owner");
        Console.WriteLine("PASS  physical owner sentinels, mixed coverage, foreign owners, gaps, sharing and xattrs");
    }
}
