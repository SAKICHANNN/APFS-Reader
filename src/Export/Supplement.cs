using System.Buffers;
using Apfs.Core;
namespace Apfs.Export;

public sealed record Comparison(string? PreviousReceipt,bool Pinned,bool PreviousCompleted,int MatchedFiles,
    int MatchedAttributes,int MatchedFolders,long MatchedBytes,int ArchiveIssues,int SourceDifferences,
    int WithoutRecord,int Unavailable)
{
    public int AlreadyMatched=>MatchedFiles+MatchedAttributes;
    public int IdentityWarnings {get;init;}
    public int PriorIdentityWarnings=>Batches.Sum(b=>b.IdentityWarnings);
    public bool CheckNames=>IdentityWarnings!=0 || PriorIdentityWarnings!=0;
    public IReadOnlyList<BatchMatch> Batches {get;init;}=[];
    public int ConflictingRecords=>Batches.Sum(b=>b.ConflictingRecords);
    // Included in ConflictingRecords. A size contradiction is visible before
    // looking for a usable copy and is not an unused duplicate of a match.
    public int LengthConflicts {get;internal init;}
    public int UnusedDuplicates=>Batches.Sum(b=>b.UnusedDuplicates);
    public int Warnings=>ArchiveIssues+SourceDifferences+ConflictingRecords;
    // Earlier jobs may overlap. Keep these observations per receipt instead
    // of adding them to Warnings or treating missing history as a known zero.
    public bool HistoryNeedsReview=>Batches.Any(b=>b.HistoryNeedsReview);
}

public sealed record ComparisonIssue(string Path,string Reason)
{
    public int Batch {get;init;}=1;
}

/// Only the user's current selection supplies source paths and output names.
/// An earlier batch can remove a part from the new batch only after its identity,
/// the live bytes, and the previously published bytes agree with its record.
/// Never appends to a receipt or resumes an individual partial file.
public static class Supplement
{
    public const int MaxBatches=16;
    internal sealed record Evidence(string Previous,string? Current);
    internal static string Relative(CopyPart part)=>(part.Attribute==null?"文件\\":"附加数据\\")+part.Relative;

    public static CopyPlan Review(CopyPlan selected,string previousFolder,string? expected=null,
        IProgress<ScanProgress>? progress=null,CancellationToken cancel=default,Action<ComparisonIssue>? onIssue=null)
        =>ReviewMany(selected,[new(previousFolder,expected)],progress,cancel,onIssue);

    public static CopyPlan ReviewMany(CopyPlan selected,IReadOnlyList<PreviousBatch> batches,
        IProgress<ScanProgress>? progress=null,CancellationToken cancel=default,Action<ComparisonIssue>? onIssue=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(selected.Comparison!=null || selected.Local!=null)throw new InvalidOperationException("请用完整的当前选择与旧批次比对。");
        if(batches.Count is <1 or >MaxBatches)throw new ArgumentException($"请选择 1 到 {MaxBatches} 个批次。");
        var requests=batches.ToArray();
        foreach(var request in requests)
        {
            if(string.IsNullOrWhiteSpace(request?.Folder))throw new ArgumentException("请选择旧批次。");
            if(request.Expected is {} expected && (expected.Length!=64 || !expected.All(char.IsAsciiHexDigit)))
                throw new ArgumentException("需要完整的核对记录 SHA-256。");
        }
        var catalog=selected.Catalog;
        var policy=catalog.Access.State;
        using var inputs=new BatchInputs();
        var archives=inputs.Load(requests,selected,progress,cancel);
        var guard=new BatchGuard(archives.Select(a=>a.Identity).ToArray(),policy);
        guard.Check(catalog);
        catalog.Verify(true,cancel);
        var ok=new HashSet<CopyPart>();
        var observed=new Dictionary<CopyPart,Evidence>();
        int absent=0,unavailable=0,lengthConflicts=0,finished=0,items=selected.TotalItems+selected.Folders;
        long walked=0,last=-1000;
        var buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            foreach(var part in selected.Parts)
            {
                cancel.ThrowIfCancellationRequested();
                guard.Check(catalog);
                string relative=Relative(part);
                bool compareData=!part.Folder && part.Readable;
                long high=0;
                int number=0;
                void Report(string phase,long n)
                {
                    long now=Environment.TickCount64;
                    if(now-last<100)return;
                    last=now;high=Math.Max(high,n);
                    string batch=archives.Count>1?$"第 {number} 批  ·  ":"";
                    var label=$"{batch}{phase}  ·  {finished:N0} / {items:N0}\n{relative}";
                    progress?.Report(selected.Bytes>0?
                        ScanProgress.Fraction(label,(double)(walked+high)/(2*selected.Bytes)):
                        new ScanProgress(label,finished,items));
                }
                void Issue(string detail)=>onIssue?.Invoke(new(relative,detail){Batch=number});
                try
                {
                    if(!part.Folder && !part.Readable){unavailable++;continue;}
                    string? actual=null;
                    Evidence? priorEvidence=null;
                    bool matched=false,hasRecord=false;
                    foreach(var batch in archives)
                    {
                        cancel.ThrowIfCancellationRequested();
                        number=batch.Index;
                        if(!batch.Records.TryGetValue(relative,out var prior) || prior.Folder!=part.Folder ||
                            prior.Id!=part.Entry.ObjectId || prior.Source!=VerifiedCopy.RawPath(part.Entry) ||
                            prior.Attribute!=part.Attribute?.Name)continue;
                        if(prior.Size!=part.Length)
                        {
                            if(part.Folder)continue;
                            hasRecord=true;
                            batch.ConflictingRecords++;
                            lengthConflicts++;
                            priorEvidence??=new(prior.Digest,null);
                            Issue($"旧记录为 {prior.Size:N0} 字节，当前来源为 {part.Length:N0} 字节。长度不一致，未读取这份旧副本。");
                            continue;
                        }
                        hasRecord=true;
                        // The first fully verified match wins. A later record does
                        // not establish the health of a second copy of the file.
                        if(matched)
                        {
                            batch.UnusedDuplicates++;
                            if(!part.Folder && !prior.Digest.Equals(actual,StringComparison.OrdinalIgnoreCase))
                            {
                                batch.ConflictingRecords++;
                                Issue("后续批次记录的摘要不同。已有匹配副本，未读取这一份，请单独复核。");
                            }
                            continue;
                        }
                        LocalStamp stamp;
                        Report("复核已保存的副本",0);
                        try
                        {
                            stamp=ArchiveAudit.CheckStoredPart(batch.Dir,prior,buffer,n=>Report("复核已保存的副本",n),cancel);
                        }
                        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                        {
                            batch.ArchiveIssues++;
                            if(!part.Folder)priorEvidence??=new(prior.Digest,null);
                            Issue("旧副本未通过检查。"+ex.Message);
                            continue;
                        }
                        if(part.Folder)
                        {
                            batch.Identity.Used.Add(new(prior.Path,true,stamp,""));
                            matched=true;batch.Folders++;continue;
                        }
                        // Never catch a source read fault as an archive problem.
                        // A second candidate reuses this one live observation.
                        actual??=VerifiedCopy.HashSource(catalog,part,buffer,
                            n=>Report("对照当前来源",part.Length+n),cancel);
                        if(!actual.Equals(prior.Digest,StringComparison.OrdinalIgnoreCase))
                        {
                            priorEvidence=new(prior.Digest,actual);
                            batch.SourceDifferences++;
                            Issue("当前来源与已验证的旧副本内容不同。两者都应保留。");
                            continue;
                        }
                        batch.Identity.Used.Add(new(prior.Path,false,stamp,prior.Digest));
                        matched=true;batch.Bytes+=part.Length;
                        if(prior.Extra)batch.Attributes++;else batch.Files++;
                    }
                    if(matched)ok.Add(part);
                    else if(!hasRecord)absent++;
                    else if(priorEvidence!=null)observed.Add(part,priorEvidence);
                }
                finally
                {
                    if(compareData)walked+=2*part.Length;
                    finished++;
                }
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
        cancel.ThrowIfCancellationRequested();
        catalog.Verify(true,cancel);
        guard.Check(catalog);
        var results=archives.Select(a=>a.Result()).ToArray();
        var result=new Comparison(results.Length==1?results[0].Receipt:null,results.All(x=>x.Pinned),
            results.All(x=>x.Completed),results.Sum(x=>x.Files),results.Sum(x=>x.Attributes),results.Sum(x=>x.Folders),
            results.Sum(x=>x.Bytes),results.Sum(x=>x.ArchiveIssues),results.Sum(x=>x.SourceDifferences),absent,unavailable)
            {Batches=Array.AsReadOnly(results),IdentityWarnings=selected.IdentityWarnings,LengthConflicts=lengthConflicts};
        return new CopyPlan(selected,ok,result,guard,observed,cancel);
    }
}
