using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Apfs.Export;

/// One durable, size-bounded sequence of observations per new output batch.
internal sealed class ReceiptWriter(OutputDirectory directory):IDisposable
{
    static readonly JsonSerializerOptions Json=new(){Encoder=ReceiptBudget.Encoder};
    readonly FileStream journal=directory.Journal();
    readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    bool finished;
    internal string Name=>journal.Name;
    internal void Write(object value,bool sync=false)
    {
        if(finished)throw new InvalidOperationException();
        var line=JsonSerializer.SerializeToUtf8Bytes(value,Json);
        if(line.Length>AuditReceipt.MaxLine || journal.Position+line.Length+1>AuditReceipt.MaxBytes)
            throw new IOException("核对记录超过预检上限，已停止复制。");
        journal.Write(line);journal.WriteByte(10);
        hash.AppendData(line);hash.AppendData("\n"u8);
        journal.Flush(sync);
    }
    internal static object BeginRecord(CopyPlan plan,string fileSystem)
    {
        var catalog=plan.Catalog;
        bool multi=plan.Comparison?.Batches.Count>1;
        bool inherited=plan.Comparison?.HistoryNeedsReview==true;
        int format=plan.Comparison==null?3:inherited?(multi?9:8):(multi?6:7);
        var header=new {type="begin",format,utc=DateTime.UtcNow,volume=catalog.Volume.Uuid,xid=catalog.Volume.Xid,
            snapshot=catalog.Snapshot?.Name,historical=catalog.Historical,partial=catalog.Partial,files=plan.Files,
            unavailable=plan.Unavailable,bytes=plan.Bytes,folders=plan.Folders,attributes=plan.ExtraCount,allAttributes=plan.IncludeAttributes,
            algorithm="SHA-256",target=fileSystem,
            previousReceipt=plan.Comparison?.PreviousReceipt,alreadyMatched=plan.Comparison?.AlreadyMatched,
            previousReceipts=multi?plan.Comparison!.Batches.Select(b=>b.Receipt).ToArray():null,
            priorWarnings=plan.Comparison?.Warnings,
            priorIdentityWarnings=plan.Comparison?.PriorIdentityWarnings,
            matchedFolders=plan.Comparison?.MatchedFolders,
            selectedFromLocalReview=plan.Local?.Selection.ToString(),
            semantics="Reproducible bytes on two source reads and destination readback. No prior original digest assumed."};
        // A flag, not a sum: inputs can share ancestors and old counts may be unknown.
        // Omit the field entirely on the established formats.
        if(!inherited)return header;
        var tagged=JsonSerializer.SerializeToNode(header,Json)!.AsObject();
        tagged["inheritedHistoryNeedsReview"]=true;
        return tagged;
    }

    // Formats 7 and later repeat the comparison count in the footer. Keep older
    // layouts unchanged, including ordinary and independent copy receipts.
    sealed record Footer(string type,DateTime utc,int Planned,int Verified,int Failed,int Skipped,long VerifiedBytes,
        bool Cancelled,bool Stable,string? Error,bool Complete,int VerifiedAttributes,int PreviousDifferences,
        int IdentityWarnings,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? PriorWarnings,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool InheritedHistoryNeedsReview);
    internal static object EndRecord(CopyResult result)=>new Footer("end",DateTime.UtcNow,result.Planned,result.Verified,
        result.Failed,result.Skipped,result.VerifiedBytes,result.Cancelled,result.Stable,ReceiptBudget.Summary(result.Error),
        result.Complete,result.VerifiedAttributes,result.PreviousDifferences,result.IdentityWarnings,
        result.Comparison is {Batches.Count:1} or {HistoryNeedsReview:true}?result.Comparison.Warnings:null,
        result.Comparison?.HistoryNeedsReview==true);
    internal CopyResult End(CopyResult result)
    {
        Write(EndRecord(result),true);
        finished=true;
        return result with {ManifestSha256=Convert.ToHexStringLower(hash.GetHashAndReset())};
    }
    public void Dispose(){hash.Dispose();journal.Dispose();}
}
