using System.Text.Json;
using Apfs.Core;

namespace Apfs.Export;

/// The reference path is journal data only. All host names in this distinct
/// batch are synthesized from integers and a bounded media suffix allowlist.
internal sealed class CandidateBatch:IDisposable
{
    readonly CandidateReview plan;
    readonly OutputDirectory output;
    ReceiptWriter? journal;
    int matched,failed;
    long copied;

    internal static string OutputName(ExpectedFile file,ulong id)
    {
        var p=file.Path;
        int dot=p.LastIndexOf('.');
        string type=dot>=0 && p.Length-dot<=6?p[dot..].ToLowerInvariant():"";
        string suffix=type switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".heic" or ".heif" or
            ".dng" or ".tif" or ".tiff" or ".nef" or ".cr2" or ".cr3" or ".arw" or ".raf" or
            ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".3gp" or ".webm" or
            ".m4a" or ".wav" or ".mp3" or ".flac" or ".txt"=>type,
            _=>".bin"
        };
        return FormattableString.Invariant($"记录-{file.Number:000000}-{id:X16}{suffix}");
    }
    internal static string Source(ulong id)=>"/@detached/"+id.ToString("X16");

    internal CandidateBatch(CandidateReview review,string destination,int? sourceDisk,CancellationToken cancel)
    {
        plan=review;
        var catalog=review.Reference.Catalog;
        if(!review.Reference.List.Pinned || catalog.Volume.Uuid==Guid.Empty || catalog.Volume.Xid==0 || !catalog.Log.Partial)
            throw new InvalidDataException("缺少可复核的卷身份、缺口信息或清单指纹。");
        // At most 300,000 rows. The only variable text in each journal row is
        // the bounded, encoded reference path. The error description is fixed.
        long budget=2L<<20;
        foreach(var row in review.Rows)
        {
            cancel.ThrowIfCancellationRequested();
            int length=JsonEncodedText.Encode(row.Expected.Path,ReceiptBudget.Encoder).EncodedUtf8Bytes.Length+2048;
            if(length>AuditReceipt.MaxLine)throw new IOException("清单路径超过记录容量。");
            budget=checked(budget+length);
        }
        if(budget>AuditReceipt.MaxBytes)throw new IOException("请分批选择独立记录。");
        long required=checked(review.Bytes+budget+8192L*review.Rows.Count);
        output=new OutputDirectory(destination,cancel,sourceDisk);
        if(output.Free<required)
        {
            output.Dispose();
            throw new IOException($"目标可用空间不足。此批最多需要约 {required:N0} 字节，请减少选择范围。");
        }
    }
    internal OutputFile Create(CandidateRow row,CandidateRow[] completed,int index,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(journal==null)
        {
            output.Begin(64,true);
            journal=new ReceiptWriter(output);
            var cat=plan.Reference.Catalog;
            journal.Write(new {type="begin",format=5,utc=DateTime.UtcNow,volume=cat.Volume.Uuid,xid=cat.Volume.Xid,
                snapshot=cat.Snapshot?.Name,historical=cat.Historical,partial=cat.Partial,files=plan.Rows.Count,
                unavailable=0,bytes=plan.Bytes,folders=0,attributes=0,allAttributes=false,algorithm="SHA-256",
                target=output.FileSystem,independent=true,manifestSha256=plan.Reference.List.Sha256,
                referenceCount=plan.Reference.Rows.Count,root=VerifiedCopy.RawPath(plan.Reference.Folder),
                semantics="Isolated data by object ID. Missing directory entries and original paths are not reconstructed."},true);
            // Stable mismatches that preceded the first matching file are
            // recorded as failures, never dropped from the denominator.
            for(int n=0;n<index;n++)
            {
                cancel.ThrowIfCancellationRequested();
                Observe(completed[n]);
            }
        }
        cancel.ThrowIfCancellationRequested();
        return output.Create(OutputName(row.Expected,row.Id));
    }
    internal void Observe(CandidateRow row)
    {
        if(journal==null)return;
        bool ok=row.State==CandidateState.Match && row.Readback!=null &&
            row.First==row.Expected.Sha256 && row.Second==row.First && row.Readback==row.First;
        if(ok){matched++;copied=checked(copied+row.Length);}else failed++;
        journal.Write(new{type=ok?"verified":"failed",source=Source(row.Id),relative=OutputName(row.Expected,row.Id),
            id=row.Id,size=row.Length,expected=row.Expected.Sha256,expectedPath=row.Expected.Path,
            number=row.Expected.Number,first=row.First,second=row.Second,readback=row.Readback,
            outcome=row.State.ToString()},!ok || matched%32==0);
    }
    internal CopyResult? Finish(ReviewState state,string? error)
    {
        if(journal==null)return null;
        return journal.End(new(output.Job,journal.Name,plan.Rows.Count,matched,failed,0,copied,
            state==ReviewState.Cancelled,state==ReviewState.Finished,state==ReviewState.Stopped?error:null));
    }
    public void Dispose()
    {
        try{journal?.Dispose();}
        finally{output.Dispose();}
    }
}
