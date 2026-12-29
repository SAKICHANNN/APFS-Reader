using Apfs.Core;
namespace Apfs.Export;

public sealed partial class LocalReview
{
    public object Summary()=>new{type="localResult",state=State.ToString(),Repeat,Totals,Eligible,EligibleBytes,Limited,
        AllCompared,AllVisibleMatch,StopReason,sourceStopped=Catalog.Faulted};

    public static object Item(LocalRow row)=>new
    {
        type="localItem",path=row.Source.Path,rawPath=VerifiedCopy.RawPath(row.Source),row.Source.ObjectId,
        kind=row.Source.Kind.ToString(),row.Relative,sourceLength=row.Source.IsFolder?(long?)null:row.Source.Length,
        row.LocalLength,row.Source.Renamed,row.Source.IdentityNotice,row.Source.MissingBranches,hasResource=row.Source.Resource!=null,
        row.AncestorRenamed,row.PathRenamed,row.DisplayWarning,row.NeedsNameReview,
        outcome=row.Status.ToString(),row.Label,row.LocalHash,row.SourceHash,row.LocalRepeat,row.SourceRepeat,row.Reason
    };

    public SavedReport Save(string output,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        string path=RequireOutside(output);
        var begin=new {type="localBegin",format=1,savedUtc=DateTime.UtcNow,algorithm="SHA-256",
            mapping=Source.IsFolder?"windowsRelativePath":"explicitFile",localName=Path.GetFileName(LocalPath),
            volume=Catalog.Volume.Uuid,xid=Catalog.Volume.Xid,snapshot=Catalog.Snapshot?.Xid,
            Catalog.Historical,partial=Catalog.Partial,root=Source.Path,state=State.ToString(),Repeat,
            visibleDataForksOnly=true,localExtrasChecked=false,items=Rows.Count,Eligible,EligibleBytes};
        return ReviewReport.SaveTable(path,sourceDisk,Rows.Count,begin,i=>Item(Rows[i]),Summary,progress,cancel,ExcludeRoot);
    }
}
