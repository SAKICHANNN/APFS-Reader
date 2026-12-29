namespace Apfs.Core;

// Evidence for a sector range is monotone: retain the highest volume transaction in
// which the range was an index or reserved space. A later relocation cannot erase it.
internal sealed partial class IndexCoverage
{
    internal const int MaxRuns=2_097_152;
    internal readonly record struct Run(long Start,long End,ulong Xid=0);
    readonly Run[] ranges;
    readonly int size;
    internal ulong Highest {get;}
    internal int Count=>ranges.Length;

    internal IndexCoverage(long[] sorted,int blockSize,SpacePool? pool)
    {
        size=blockSize;
        // Blocks are already sorted by the catalog. Do not expand the two pool reservations.
        Span<Run> spans=stackalloc Run[2];
        int z=0,n=0;
        if(pool!=null)
        {
            spans[0]=new(pool.MapStart,pool.MapEnd);
            spans[1]=new(pool.Start,pool.End);
            if(spans[0].Start>spans[1].Start)(spans[0],spans[1])=(spans[1],spans[0]);
            n=2;
        }
        List<Run> rows=[];
        for(int i=0;i<sorted.Length || z<n;)
        {
            if(z<n && (i==sorted.Length || spans[z].Start<=sorted[i]))
                Add(rows,spans[z++],MaxRuns);
            else
            {
                long start=sorted[i],end=checked(start+1);
                if(start<0 || i>0 && sorted[i-1]>start)throw new InvalidDataException("索引位置未按块号排序。");
                i++;
                Add(rows,new(start,end),MaxRuns);
            }
        }
        ranges=rows.ToArray();
    }

    IndexCoverage(int blockSize,Run[] data,ulong highest){size=blockSize;ranges=data;Highest=highest;}

    static void Add(List<Run> items,Run next,int limit)
    {
        if(next.Start<0 || next.End<=next.Start)throw new InvalidDataException("索引保护区间无效。");
        if(items.Count>0)
        {
            var last=items[^1];
            if(last.Start>next.Start || last.End>next.Start && last.Xid!=next.Xid)
                throw new InvalidDataException("索引保护区间未按顺序合并。");
            if(last.End>=next.Start && last.Xid==next.Xid)
            {
                if(last.End<next.End)items[^1]=last with{End=next.End};
                return;
            }
        }
        if(items.Count>=limit)throw new NotSupportedException("已达到本次会话的索引保护上限。请保留现有结果。");
        items.Add(next);
    }

    // Allocation bitmaps arrive in physical storage order, not chunk order.
    // Find the first possibly overlapping run without copying or expanding it.
    internal ReadOnlySpan<Run> RangesFrom(long start)
    {
        int low=0,high=ranges.Length;
        while(low<high)
        {
            int mid=low+((high-low)>>1);
            if(ranges[mid].End<=start)low=mid+1;
            else high=mid;
        }
        return ranges.AsSpan(low);
    }

    internal bool Intersects(long start,long end)
    {
        if(end<=start)return false;
        var remaining=RangesFrom(start);
        return !remaining.IsEmpty && remaining[0].Start<end;
    }

    // A linear overlay of two sorted, disjoint sequences. No per-block expansion and
    // no mutation of the previous proof if a new observation is cancelled or too large.
    internal IndexCoverage Observe(IndexCoverage? before,ulong xid,int limit,CancellationToken cancel)
    {
        if(Highest!=0 || xid==0 || before!=null && before.size!=size)
            throw new InvalidDataException("无法合并不同布局或版本的索引证据。");
        var old=before?.ranges??[];
        int i=0,j=0,steps=0;
        long at=0;
        List<Run> result=[];
        bool changed=before==null || xid>before.Highest;
        cancel.ThrowIfCancellationRequested();
        while(i<old.Length || j<ranges.Length)
        {
            if((steps++&4095)==0)cancel.ThrowIfCancellationRequested();
            bool previous=i<old.Length && old[i].Start<=at;
            bool incoming=j<ranges.Length && ranges[j].Start<=at;
            long a=i==old.Length?long.MaxValue:previous?old[i].End:old[i].Start;
            long b=j==ranges.Length?long.MaxValue:incoming?ranges[j].End:ranges[j].Start;
            long next=Math.Min(a,b);
            if(next<=at)throw new InvalidDataException("索引保护区间无效。");
            if(previous || incoming)
            {
                var earlier=previous?old[i].Xid:0;
                var stamp=incoming?Math.Max(xid,earlier):earlier;
                if(stamp!=earlier)changed=true;
                Add(result,new(at,next,stamp),limit);
            }
            if(previous && a==next)i++;
            if(incoming && b==next)j++;
            at=next;
        }
        cancel.ThrowIfCancellationRequested();
        return !changed?before!:new(size,result.ToArray(),Math.Max(xid,before?.Highest??0));
    }

    internal IndexCoverage NewerThan(ulong xid,CancellationToken cancel)
    {
        List<Run> selected=[];
        cancel.ThrowIfCancellationRequested();
        for(int i=0;i<ranges.Length;i++)
        {
            if((i&4095)==0)cancel.ThrowIfCancellationRequested();
            var r=ranges[i];
            if(r.Xid>xid)Add(selected,new(r.Start,r.End),MaxRuns);
        }
        return new(size,selected.ToArray(),0);
    }
}
