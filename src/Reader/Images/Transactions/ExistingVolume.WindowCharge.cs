using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // Count the same 64 KiB journal windows as a page-by-page comparison.
    // A small edit near EOF must not walk the entire inherited file on
    // every callback. Both page indexes are immutable and sorted by offset.
    internal static long WindowCharge(WorkspaceData? before,WorkspaceData data,
        long size,long start,int changed)
    {
        const int unit=WorkspaceData.Page;
        static long Rounded(long n)=>(n+B-1)/B*B;
        if(before==null || before.Length==0)return Rounded(size);
        long complete=size/unit,common=Math.Min(complete,before.Length/unit);
        long at=complete*unit;
        int tail=(int)(size-at);
        long extra=0;
        if(tail!=0 && (changed>0 && start+changed>at || !TailMatches(before,data,at,tail,size)))
            extra=Rounded(tail);

        // All windows beyond the shared length need space. Windows touched
        // by the pending write need it too, even when their old rows match.
        long first=changed==0?0:Math.Min(common,start/unit);
        long end=changed==0?0:Math.Min(common,(start+changed-1)/unit+1);
        long count=complete-common+end-first;
        if(count==complete)return count*unit+extra;

        // An absent row inherits up to SourceLimit, then supplies zeros.
        // Initially assume both sides use this rule. Only the windows
        // between the two cutoffs can differ. Never count a write twice.
        long low=Math.Min(before.SourceLimit,data.SourceLimit);
        long high=Math.Max(before.SourceLimit,data.SourceLimit);
        long from=Math.Min(common,low/unit);
        long to=low==high?from:Math.Min(common,(high-1)/unit+1);
        count+=to-from-Math.Max(0,Math.Min(end,to)-Math.Max(first,from));
        if(from==to && ReferenceEquals(before.PageIndex,data.PageIndex))return count*unit+extra;

        // Override the inherited comparison at each stored row. Equal
        // records on both sides can make a cutoff difference irrelevant.
        using var left=before.PageIndex.GetEnumerator();
        using var right=data.PageIndex.GetEnumerator();
        long a=left.MoveNext()?left.Current.Key:common;
        long b=right.MoveNext()?right.Current.Key:common;
        while(Math.Min(a,b)<common)
        {
            long key=Math.Min(a,b);
            if(key<first || key>=end)
            {
                bool equal=a==b && left.Current.Value==right.Current.Value;
                if(key>=from && key<to)
                {
                    if(equal)count--;
                }
                else if(!equal)count++;
            }
            if(key==a)a=left.MoveNext()?left.Current.Key:common;
            if(key==b)b=right.MoveNext()?right.Current.Key:common;
        }
        Need(count>=0 && count<=complete,"journal window count");
        return count*unit+extra;
    }

    static bool TailMatches(WorkspaceData before,WorkspaceData data,long at,int n,long size)
    {
        if(at>before.Length-n || n%B!=0 && (before.Length!=size || data.Length!=size))return false;
        long index=at/WorkspaceData.Page;
        bool a=before.PageIndex.TryGetValue(index,out var left);
        bool b=data.PageIndex.TryGetValue(index,out var right);
        // A resize proposal still carries the old row. Resize appends a
        // replacement if the cut removes any of its stored bytes. Count
        // that row now, even when the new tail ends on a block boundary.
        if(a || b)return a && b && left==right && right.Length<=n;
        return Math.Clamp(before.SourceLimit-at,0,n)==Math.Clamp(data.SourceLimit-at,0,n);
    }
}
