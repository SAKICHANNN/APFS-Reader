using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Restrict all hard links and aliases to the same data together. Publish
// only after verifying the source again, never midway through a scan.
internal sealed record SpaceDecision(SpaceReview Review,CatalogStats Stats,DetachedStats Detached,
    HashSet<ExtentData> Conflicts,string? Fingerprint);

/// Bucket only known streams by chunk. The bitmap can be discarded as soon
/// as all its slices have been tested. No physical address is read here.
internal sealed class SpaceTargets(Catalog catalog,int count,CancellationToken cancel)
{
    const int MaxSlices=2_000_000;
    readonly record struct Slice(ExtentData Owner,int Start,int End,int Next);
    readonly int[] first=new int[count];
    readonly List<Slice> pieces=[];
    readonly HashSet<ExtentData> conflicts=[];
    readonly int width=8*catalog.BlockSize;
    readonly int[] offsets=new int[catalog.BlockSize/8+1];
    int streams;

    internal void Prepare()
    {
        HashSet<ExtentData> seen=[];
        void Add(ExtentData? owner)
        {
            if(owner==null || owner.Allocated==0 || !seen.Add(owner))return;
            foreach(var run in owner.Parts)
            {
                if(run.Physical==0)continue;
                long pos=run.Physical/catalog.BlockSize,last=pos+run.Count/catalog.BlockSize;
                while(pos<last)
                {
                    if((pieces.Count&1023)==0)cancel.ThrowIfCancellationRequested();
                    Need(pieces.Count<MaxSlices,"文件区段过多，无法在内存预算内核对分配位图。");
                    int group=checked((int)(pos/width)),start=(int)(pos%width);
                    int take=(int)Math.Min(width-start,last-pos);
                    Need((uint)group<(uint)count,"文件区段超出可检查范围。");
                    pieces.Add(new(owner,start,start+take,first[group]));
                    first[group]=pieces.Count;
                    pos+=take;
                }
            }
        }
        Visit(entry=>
        {
            Add(entry.Data?.Mapping);
            Add(entry.Data?.HeaderMapping);
            foreach(var attr in entry.Attributes)Add(attr.Data?.Mapping);
        });
        foreach(var loose in catalog.Detached.Items)Add(loose.Data);
        streams=seen.Count;
    }

    void Visit(Action<Entry> item)
    {
        item(catalog.Root);
        int visited=0;
        foreach(var e in catalog.Root.Descendants())
        {
            if((visited++&1023)==0)cancel.ThrowIfCancellationRequested();
            item(e);
        }
    }

    // A prefix count for each 64-bit word bounds work even when a large
    // number of clones or sparse streams reference the same bitmap.
    internal void Inspect(int index,ReadOnlySpan<byte> bits,int available)
    {
        int p=first[index];
        if(available==0 || p==0)return;
        if(!bits.IsEmpty)
        {
            for(int i=1;i<offsets.Length;i++)
                offsets[i]=offsets[i-1]+System.Numerics.BitOperations.PopCount(bits.U64((i-1)*8));
        }
        int n=0;
        while(p!=0)
        {
            if((n++&1023)==0)cancel.ThrowIfCancellationRequested();
            var s=pieces[p-1];
            if(bits.IsEmpty || Prefix(bits,s.End)-Prefix(bits,s.Start)!=s.End-s.Start)
                conflicts.Add(s.Owner);
            p=s.Next;
        }
    }
    int Prefix(ReadOnlySpan<byte> map,int bit)=>offsets[bit>>6]+SpaceReader.Count(map,bit&~63,bit);

    internal SpaceDecision Finish(SpaceReview report,string? fingerprint)
    {
        if(!report.Complete)return new(report,catalog.Initial,catalog.Detached.Stats,[],null);
        int files=0,attributes=0,candidates=0;
        long bytes=0;
        if(conflicts.Count>0)
        {
            Visit(e=>
            {
                if(e.Data?.BlockedBy(conflicts)==true)
                {
                    files++;
                    bytes=checked(bytes+e.Length);
                }
                foreach(var extra in e.Attributes)
                    if(extra.Data?.Mapping is {} b && conflicts.Contains(b))attributes++;
            });
            foreach(var item in catalog.Detached.Items)if(conflicts.Contains(item.Data))candidates++;
        }
        var stats=catalog.Initial;
        var detached=catalog.Detached.Stats;
        return new(report with{ComparedStreams=streams,BlockedStreams=conflicts.Count,BlockedFiles=files,
                BlockedAttributes=attributes,BlockedCandidates=candidates},
            stats with{ReadableFiles=stats.ReadableFiles-files,Unavailable=stats.Unavailable+files,
                VisibleBytes=stats.VisibleBytes-bytes},
            detached with{Eligible=detached.Eligible-candidates,InvalidLayout=detached.InvalidLayout+candidates},
            conflicts,fingerprint);
    }
}
