using Apfs.Core;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void FootprintModel()
    {
        // An intentionally flat per-block model with no range logic. Compare all
        // boundaries, including reservations, repeats, descending visits and gaps.
        var rng=new Random(119427);
        const int width=261;
        long assertions=0;
        for(int trial=0;trial<7;trial++)
        {
            IndexCoverage? history=null;
            var byBlock=new ulong[width];
            for(int iteration=0;iteration<35;iteration++)
            {
                ulong xid=(ulong)rng.Next(1,23);
                long[] blocks=Enumerable.Range(0,rng.Next(0,46)).Select(i=>rng.NextInt64(0,width)).Order().ToArray();
                int a=rng.Next(0,width-18),b=rng.Next(0,width-12);
                SpacePool? pool=rng.Next(2)==0?null:new(a,a+18,b,b+12,0,0,[],0,0,0,0,0,0,0,new(0,0,null));
                var current=new IndexCoverage(blocks,4096,pool);
                foreach(var offset in blocks)byBlock[offset]=Math.Max(byBlock[offset],xid);
                if(pool!=null)
                    for(int k=0;k<width;k++)
                        if(k>=a && k<a+18 || k>=b && k<b+12)byBlock[k]=Math.Max(byBlock[k],xid);
                history=current.Observe(history,xid,IndexCoverage.MaxRuns,default);
                Require(history.Count<=width && ReferenceEquals(history,current.Observe(history,xid,width,default)),
                    "repeated observation idempotent");
                foreach(var threshold in new ulong[]{0,xid-1,xid,(ulong)rng.Next(1,25),22,ulong.MaxValue})
                {
                    var ranges=history.NewerThan(threshold,default);
                    for(int pos=0;pos<width;pos++)
                    {
                        int end=Math.Min(width,pos+rng.Next(0,8));
                        bool expect=false;
                        for(int k=pos;k<end;k++)expect|=byBlock[k]>threshold;
                        if(ranges.Intersects(pos,end)!=expect || ranges.Intersects(pos,pos+1)!=(byBlock[pos]>threshold))
                            throw new Exception($"footprint mismatch at {trial}/{iteration}, {pos}..{end}, through {threshold}");
                        assertions+=2;
                    }
                }
            }
        }
        var whole=new IndexCoverage([0,1,2,3,4,5,6],4096,null).Observe(null,5,1,default);
        var split=new IndexCoverage([1,3,5],4096,null);
        Reject<NotSupportedException>(()=>split.Observe(whole,6,6,default),"cap controls fragmentation");
        Reject<InvalidDataException>(()=>new IndexCoverage([2,1],4096,null),"unsorted input rejected");
        Reject<InvalidDataException>(()=>new IndexCoverage([1],8192,null).Observe(whole,6,100,default),"new block size");
        Reject<OperationCanceledException>(()=>split.Observe(whole,6,7,new(true)),"cancelled footprint");
        Require(whole.Count==1 && whole.Highest==5 && !whole.NewerThan(5,default).Intersects(0,7),"preserve old map on failure");
        var updated=split.Observe(whole,6,7,default);
        Require(updated.Count==7 && updated.NewerThan(5,default).Count==3 &&
            updated.NewerThan(4,default).Count==1 && !updated.NewerThan(5,default).Intersects(2,3),"touching bands");
        long distant=12_000_000_000_000L/4096-1;
        var big=new IndexCoverage([distant],4096,new(1,10,12,distant-1,0,0,[],0,0,0,0,0,0,0,new(0,0,null)));
        var r=big.Observe(null,ulong.MaxValue,3,default).NewerThan(ulong.MaxValue-1,default);
        Require(r.Count==3 && r.Intersects(distant,distant+1) && !r.Intersects(distant-1,distant) &&
            r.Intersects(5,distant-2) && !r.Intersects(10,12),"large reservations never expanded and no 32-bit truncation");
        Console.WriteLine($"PASS  {assertions} footprint decisions against independent per-block model with interval and cancellation limits");
    }

    static void PartitionFootprints(string dir)
    {
        byte[] dual=File.ReadAllBytes(Path.Combine(dir,"Dual.img"));
        var tree=File.ReadAllBytes(Path.Combine(dir,"CrossedHistory.apfs"));
        using var src=new BufferSource(dual);
        using var session=new Session(src,"dual","dual");
        var a=session.Layout[0];var b=session.Layout[1];
        Require(a.Length==tree.Length && b.Length==tree.Length,"paired partitions for independent histories");
        // Two partitions cloned from the same synthetic bytes, including both APFS UUIDs.
        tree.CopyTo(dual,a.Start);
        tree.CopyTo(dual,b.Start);
        Catalog Read(Partition p,ulong xid)
        {
            var v=session.Inspect(p,xid);
            return session.Read(v.Selection.Volumes.Single());
        }
        Read(a,20);
        Require(Read(a,16).IndexProtection?.BlockedFiles==1,"first partition uses observed history");
        Require(Read(b,16).IndexProtection==null,"never apply earlier partition's evidence to a clone");
        Require(Read(a,16).IndexProtection?.BlockedFiles==1,"retained after partition switch");
        Read(b,22);
        src.ChangeByteForTest(checked((int)a.Start+6*4096+76)); // unused descriptor, no effect on parsing
        Reject<IOException>(()=>session.Preview(a,20),"different descriptor identity after returning");
        Require(session.Failed,"reject stale history on changed container");
        Console.WriteLine("PASS  independent history per partition even with cloned identifiers, changed descriptor ring stops session");
    }
}
