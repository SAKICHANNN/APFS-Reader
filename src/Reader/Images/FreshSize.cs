using Apfs.Core;

namespace Apfs.Reader.Images;

internal sealed partial class FreshImage
{
    readonly bool tryLarger;
    sealed class NeedsSpace:Exception{}

    // An explicit size must either work or fail at that size. For automatic
    // sizing try only larger profiles on a layout capacity refusal. Never
    // retry a validation, read, cancellation or host disk error as a resize.
    internal static FreshImage PlanExport(int? fixedMiB,string label,ulong created,IReadOnlyList<FreshItem> entries,
        FreshRead read,Action<CancellationToken> verify,Action<Catalog,CancellationToken> validate,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var container=Guid.NewGuid();
        var volume=Guid.NewGuid();
        FreshImage Plan(int mib,bool more)=>new(mib,container,volume,label,created,entries,read,more)
        {
            WorkspaceVerification=verify,
            ValidateTree=validate
        };
        if(fixedMiB is int selected)return Plan(selected,false);

        // Skip impossible profiles using only a lower bound. The real
        // planner decides the fit, including allocation rounding, catalog
        // pages, object maps, extents and the final reserve. No staging
        // file or file data is touched when a smaller profile is rejected.
        var sizes=NativeImages.SizesMiB;
        long maximum=(long)sizes[^1]<<20;
        long bytes=0;
        foreach(var entry in entries)
        {
            cancel.ThrowIfCancellationRequested();
            if(entry is {Length:>0})bytes+=Math.Min(entry.Length,maximum-bytes);
        }
        for(int i=0;i<sizes.Count-1;i++)
        {
            cancel.ThrowIfCancellationRequested();
            if(bytes>=((long)sizes[i]<<20))continue;
            try{return Plan(sizes[i],true);}
            catch(NeedsSpace){}
        }
        cancel.ThrowIfCancellationRequested();
        return Plan(sizes[^1],false);
    }
}
