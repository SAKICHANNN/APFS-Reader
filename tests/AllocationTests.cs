using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void AllocationCases(string dir)
    {
        var bytes=File.ReadAllBytes(Path.Combine(dir,"References.apfs"));
        Catalog Read(int block=0,int offset=0,ulong value=0,bool seal=true,bool word=false)
        {
            var copy=(byte[])bytes.Clone();
            if(block!=0)
            {
                var page=copy.AsSpan(block*4096,4096);
                if(word)WriteUInt32LittleEndian(page[offset..],checked((uint)value));
                else WriteUInt64LittleEndian(page[offset..],value);
                if(seal)FixtureChecksum(page);
            }
            var selection=new Container(new BufferSource(copy)).OpenBest();
            return selection.Read(selection.Volumes.Last());
        }
        var clean=Read();
        var names=new WinNames();
        var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<32768;i++)
        {
            var spelling=new string(Enumerable.Range(0,15).Select(j=>(i&(1<<j))==0?'a':'A').ToArray());
            string alias=names.Assign(spelling+".png",17);
            if(!aliases.Add(alias) || alias.Length>240)throw new Exception("duplicate alias");
        }
        Require(aliases.Count==32768,"bounded suffix generation for case-only variants");
        var duplicate=(byte[])bytes.Clone();
        var leaf=duplicate.AsSpan(52*4096,4096);
        int record=leaf.IndexOf("共享.bin"u8);
        Require(record>0,"duplicate-name test source");
        "二段.bin"u8.CopyTo(leaf[record..]);
        FixtureChecksum(leaf);
        var duplicateView=new Container(new BufferSource(duplicate)).OpenBest();
        var ambiguous=duplicateView.Read(duplicateView.Volumes.Last());
        Require(ambiguous.Log.Count("entry.ambiguous")==2 && ambiguous.NeedsAttention &&
            ambiguous.Find("二段.bin") is {Kind:EntryKind.Ambiguous,Readable:false,ObjectId:0} &&
            ambiguous.Find("打开我.txt")!.Readable && ambiguous.Stats.UnreachableFiles==2,
            "identical on-disk name is not a recoverable rename");
        Reject<IOException>(()=>ambiguous.ComputeHash(ambiguous.Find("二段.bin")!),"no arbitrary collision winner");
        Require(!clean.NeedsAttention && clean.Allocations is
            {Complete:true,Pages:3,Records:6,Matched:3,Shared:2,Conflicts:0,Unchecked:0},"complete physical index");
        Require(clean.Find("打开我.txt") is {Allocation:AllocationCheck.Matched,
            Resource.Allocation:AllocationCheck.Matched},"separate attribute owner");
        Require(clean.Find("二段.bin")?.Allocation==AllocationCheck.Matched,"one run across multiple owners' segments");
        Require(clean.Find("共享.bin")?.Allocation==AllocationCheck.Shared &&
            clean.Find("克隆.bin")?.Allocation==AllocationCheck.Shared,"shared ownership and clone flags");
        Require(clean.Find("空文件.txt")?.Allocation==AllocationCheck.NoExternalData,"empty file");
        var owner=Read(74,4096-20+8,3002);
        var affected=owner.Find("打开我.txt")!;
        Require(owner.NeedsAttention && owner.Allocations is {Complete:true,Conflicts:1} &&
            !affected.Readable && affected.Problem!.Contains("归属"),"block crossed-owner data");
        Reject<IOException>(()=>owner.Read(affected,0,new byte[2]),"blocked bytes cannot escape");
        Require(!owner.Faulted && owner.Find("二段.bin")!.Readable,"local conflict not device failure");
        // Keep a well-formed tree but move the last physical key to leave a gap.
        var gap=Read(74,56+24+16,(2UL<<60)+58);
        Require(gap.Allocations is {Complete:true,Conflicts:1} &&
            gap.Find("二段.bin") is {Readable:false} && gap.Find("打开我.txt")!.Readable,"block incomplete coverage");
        var unknown=Read(74,4096-40+8,ulong.MaxValue);
        Require(!unknown.Log.Partial && unknown.Allocations.Unchecked==1 &&
            unknown.Find("二段.bin")?.Allocation==AllocationCheck.NotChecked,"unresolved owner does not assert success");
        var attribute=Read(73,4096-60+8,9000);
        Require(attribute.Log.Count("attribute.layout")==1 && attribute.Allocations.Conflicts==1 &&
            attribute.Find("打开我.txt") is {Readable:true,Resource.Readable:false},"independent attribute quarantined");
        var other=Read(73,4096-60+8,3050);
        Require(!other.Log.Partial && other.Find("打开我.txt")?.Resource?.Allocation==AllocationCheck.Matched,
            "same attribute stream identifier");
        foreach(var invalid in new[]{Read(73,4096-20+8,3001,false),Read(74,4096-20,(1UL<<60)+2),
            Read(72,4096-40-8,72),Read(73,16,99),Read(72,4096-8,1),Read(73,4096-20,(2UL<<60)+1),
            Read(74,4096-20+16,0,true,true),Read(73,56+24,(2UL<<60)+58)})
        {
            Require(invalid.NeedsAttention && invalid.Log.Count("reference.partial")==1 &&
                invalid.Allocations is {Complete:false,Matched:0,Shared:0,Conflicts:0,Unchecked:5,Records:0} &&
                invalid.Stats.ReadableFiles==5,"incomplete reference index is discarded as a unit");
        }
        var snapshots=Read(48,216,1);
        Require(!snapshots.Log.Partial && snapshots.Allocations is {Complete:false,Pages:0,Unchecked:5} &&
            snapshots.Find("二段.bin")?.Allocation==AllocationCheck.NotChecked,"do not use a snapshot delta as the full index");
        Console.WriteLine("PASS  physical references, shared/clone, gaps, unknown, partial and conflicting ownership");
    }
}
