using Apfs.Core;
namespace Apfs.Export;

public sealed partial class BatchCoverage
{
    public object Summary()=>new
    {
        type="coverageResult",state=State.ToString(),Baseline,Repeated,AllCopies,AllListedCovered,HasWarnings,
        Totals,Batches,StopReason,listedOnly=true,sourceChecked=false,localExtrasChecked=false,
        atomicSnapshot=false,recheckMayRead=State!=ReviewState.Preview
    };

    public static object Item(CoverageRow row)=>new
    {
        type="coverageItem",row.Number,row.Path,row.Source,row.ObjectId,row.Attribute,row.Folder,row.Extra,row.Size,row.Digest,
        status=row.Status.ToString(),row.Label,row.NameReview,row.Issue,row.HasUnfinishedChecks,row.ConflictReason,row.ChosenBatch,
        candidates=row.Candidates.Select(c=>new
        {
            c.Batch,c.Record,c.Path,c.Source,c.ObjectId,c.Attribute,c.Size,c.Digest,c.IdentityNotice,
            check=c.Check.ToString(),c.First,c.Second,c.Reason,c.Rechecked,c.Rehashed,c.RecheckBytes
        })
    };

    // A report records observations at review time. It cannot be consumed
    // as a copy receipt, nor authorize skipping or deleting any file.
    public SavedReport Save(string destination,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        string path=WindowsNames.FullLocalPath(destination);
        new BatchGuard(inputs,null).RequireOutside(path);
        var begin=new {type="coverageBegin",format=1,savedUtc=DateTime.UtcNow,algorithm="SHA-256",Baseline,
            state=State.ToString(),Repeated,AllCopies,items=Rows.Count,listedOnly=true,sourceChecked=false,localExtrasChecked=false,
            atomicSnapshot=false,recheckMayRead=State!=ReviewState.Preview};
        return ReviewReport.SaveTable(path,null,Rows.Count,begin,i=>Item(Rows[i]),Summary,progress,cancel,
            output=>{foreach(var batch in inputs)output.ExcludeFolder(batch.Root);});
    }
}
