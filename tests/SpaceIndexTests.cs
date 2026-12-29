using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void SpaceIndexCases(byte[] demo)
    {
        const long size=16_000_000_000_000L;
        const long aboveInt=1L<<31,aboveUint=1L<<32;
        foreach(var (block,move) in new[]{(30000,false),(0,false),(22,false),(29,false),(30000,true),(22,true)})
        {
            using var src=new TallSpace(demo,size,block);
            if(move)src.MoveDemoLeaf(aboveInt);
            var view=new Container(src).OpenBest();
            var cat=view.Read(view.Volumes.Single());
            var before=cat.Stats;
            Require(view.Space.Plan.Supported && cat.Volume.Block==22 && cat.Metadata.Intersects(22,23) &&
                cat.Metadata.Intersects(29,30)==!move && cat.Metadata.Intersects(aboveInt,aboveInt+1)==move &&
                !cat.Metadata.Intersects(30000,30001) &&
                !cat.Partial && cat.SpaceReview==null,"known synthetic index footprint");
            int calls=src.Calls;
            Require(!view.Space.Plan.CanTryWithinBudget,"regular estimates use only the default review");
            Reject<NotSupportedException>(()=>view.CheckSpaceWithinBudget(cat),"trial requires a large layout");
            Require(src.Calls==calls && cat.SpaceReview==null,"trial refusal before reading a regular layout");
            var r=view.CheckSpace(cat);
            bool consistent=block==30000 && !move;
            int indexFree=(block is 22 or 29?1:0)+(move?1:0);
            Require(r is {Complete:true,CountMismatches:0,BlockedStreams:0,BlockedFiles:0,
                    BlockedAttributes:0,BlockedCandidates:0} && r.ReportedFreeBytes==r.CountedFreeBytes &&
                r.FreeIndexBlocks==indexFree && r.FreeReservedBlocks==(block==0?1:0) &&
                r.Consistent==consistent,"count-preserving free bit at "+block+" "+r);
            Require(cat.SpaceReview==r && cat.Partial==!consistent && cat.NeedsAttention==!consistent &&
                !cat.Log.Partial && !cat.Faulted && cat.Stats==before && cat.Find("欢迎使用.txt")!.Readable &&
                (consistent || cat.ExplorerFreeBytes==null),"allocation warning stays separate from file integrity");
            Require(r.Maps==13 && r.MetadataBytes==3_993_600 &&
                r.MetadataBytes<=view.Space.Plan.MaximumBytes,"same metadata reads for each 16 TB substitution");
            Console.WriteLine($"SPACE 16 TB free bit {block}, leaf {(move?aboveInt:29)}, requests {src.Calls-calls}, {r}");
        }

        // The default dense estimate above the unsigned boundary still
        // prevents any speculative read. The explicit trial is separate.
        using var over=new TallSpace(demo,24_000_000_000_000L,30000);
        const long highLeaf=aboveUint+17;
        over.MoveDemoLeaf(highLeaf);
        var unsupported=new Container(over).OpenBest();
        var other=unsupported.Read(unsupported.Volumes.Single());
        int reads=over.Calls;
        Require(other.Metadata.Intersects(highLeaf,highLeaf+1) && !other.Partial &&
            !unsupported.Space.Plan.Supported && unsupported.Space.Plan.MaximumBytes>512L*MiB,
            "uint rollover does not relax allocation budget");
        Reject<NotSupportedException>(()=>unsupported.CheckSpace(other),"over-budget allocation review");
        Require(over.Calls==reads && other.SpaceReview==null,"no allocation reads beyond budget");
        Require(unsupported.CheckSpaceWithinBudget(other) is {Complete:true,Consistent:false,FreeIndexBlocks:1,
            BlockedStreams:0} && other.Partial && !other.Faulted,"sparse 24 TB index above uint");

        foreach(long boundary in new[]{aboveInt,aboveUint})
        {
            long[] blocks=[boundary-3,boundary-1,boundary-1,boundary,boundary+1,boundary+1,
                boundary+2,boundary+3,boundary+4,boundary+7,boundary+8,boundary+12];
            var index=new IndexCoverage(blocks,Bs,null);
            (long First,long End)[] reserved=[(boundary+3,boundary+4),(boundary,boundary+2)];
            // Out-of-order chunks, duplicate references, partial tail and
            // disjoint reservations inside an otherwise contiguous run.
            Require(SpaceReader.FreeIndex(index,boundary,12,[0x10,0],reserved,default)==3 &&
                SpaceReader.FreeIndex(index,boundary-8,8,[0x20],reserved,default)==1 &&
                SpaceReader.FreeIndex(index,boundary-8,20,default,reserved,default)==6 &&
                SpaceReader.FreeIndex(index,boundary+13,1,[0],reserved,default)==0,
                "unique free index blocks across "+boundary);
            Reject<OperationCanceledException>(()=>SpaceReader.FreeIndex(index,boundary,12,default,reserved,new(true)),
                "cancel index comparison");
        }
        Console.WriteLine("PASS  free index blocks, reservations, duplicates, int/uint boundaries and budget refusal");
        SpaceBudgetCases(demo);
    }
}
