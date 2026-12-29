using Apfs.Core;
namespace Apfs.Export;

public enum CoverageStatus { Pending, Covered, NoRecord, Missing, Unavailable, Different, Conflict }
public enum CoverageCheck { NotEligible, Pending, Match, Missing, Unavailable, Different, Changed, NotRead, Conflict }

/// The original batch's history, separate from the outcome of this review.
/// Unlisted and UnlistedFolders must not be added across overlapping batches.
public sealed record CoverageBatch(int Number,string Receipt,bool Pinned,int ReceiptFormat,Guid Volume,ulong Xid,
    string? Snapshot,bool Historical,bool Partial,bool HasEnd,bool OriginalComplete,int Planned,int Recorded,
    int Folders,int Failed,int Skipped,int Interrupted,int Unlisted,int? UnlistedFolders,
    int? PriorWarnings,int PreviousDifferences,int IdentityWarnings,int PriorIdentityWarnings,
    IReadOnlyList<string> PreviousReceipts,int AlreadyMatched,int MatchedFolders)
{
    public bool PriorWarningsUnknown=>ReceiptFormat==4;
    public bool InheritedHistoryNeedsReview {get;init;}
    public int UnselectedReceipts {get;internal init;}
    public bool HasWarnings=>!Pinned || HasRecordWarnings();
    public bool HasRecordWarnings()=>!OriginalComplete || Partial || Historical || UnlistedFolders==null ||
        PriorWarningsUnknown || PriorWarnings>0 || PreviousDifferences>0 || IdentityWarnings>0 ||
        PriorIdentityWarnings>0 || UnselectedReceipts>0 || InheritedHistoryNeedsReview;
}

public sealed record CoverageCandidate(int Batch,string Record,string Path,string Source,ulong ObjectId,
    string? Attribute,long? Size,string? Digest,string? IdentityNotice,CoverageCheck Check)
{
    public string? First {get;internal init;}
    public string? Second {get;internal init;}
    public string? Reason {get;internal init;}
    public bool Rechecked {get;internal init;}
    public bool Rehashed {get;internal init;}
    public long RecheckBytes {get;internal init;}
    public bool Failed=>Check is CoverageCheck.Missing or CoverageCheck.Different or CoverageCheck.Unavailable or CoverageCheck.Changed;
}

public sealed record CoverageRow(int Number,string Path,string Source,ulong ObjectId,string? Attribute,bool Folder,
    long? Size,string? Digest,bool NameReview,CoverageStatus Status,IReadOnlyList<CoverageCandidate> Candidates)
{
    public string? ConflictReason {get;internal init;}
    public int? ChosenBatch {get;internal init;}
    public bool Extra=>Attribute!=null;
    // A path may already have a confirmed copy while another candidate is
    // unfinished. NotRead is an intentional skip, not an interrupted check.
    public bool HasUnfinishedChecks=>Candidates.Any(c=>c.Check==CoverageCheck.Pending ||
        c.Check==CoverageCheck.Match && !c.Rechecked);
    public bool Issue=>NameReview || Status is not (CoverageStatus.Pending or CoverageStatus.Covered) ||
        Candidates.Any(c=>c.Failed || c.Check==CoverageCheck.NotEligible);
    public string Label=>Status switch
    {
        CoverageStatus.Pending=>"尚未核对",
        CoverageStatus.Covered=>Folder?"目录存在":Extra?"附加数据与记录一致":"正文与记录一致",
        CoverageStatus.NoRecord=>"没有已通过的复制记录",
        CoverageStatus.Missing=>"未找到记录中的副本",
        CoverageStatus.Unavailable=>"无法完成核对",
        CoverageStatus.Different=>"副本与记录不同",
        CoverageStatus.Conflict=>"记录冲突，未自动选用",
        _=>throw new InvalidOperationException()
    };
}

public sealed record CoverageTotals(int Count,int Files,int Folders,int Attributes,int Pending,int Covered,
    int NoRecord,int Missing,int Unavailable,int Different,int Conflicts,int NameReview,int Attention,
    int FailedChecks,int UnverifiedRecords,int Unused,long CoveredBytes,long CandidateBytes)
{
    // Candidate observations, including earlier attempts on covered paths.
    public int PendingChecks {get;internal init;}
    public int AwaitingRecheck {get;internal init;}
    public int MissingChecks {get;internal init;}
    public int DifferentChecks {get;internal init;}
    public int UnavailableChecks {get;internal init;}
    public int ChangedChecks {get;internal init;}
    public int FirstReads {get;internal init;}
    public int SecondReads {get;internal init;}
    // Successful final observations, including directories. Only full verified
    // reads count as Rehashed. RecheckBytes includes partial hashed chunks.
    public int Rechecked {get;internal init;}
    public int Rehashed {get;internal init;}
    public long RecheckBytes {get;internal init;}
    public long RecheckBytesUpperBound=>CandidateBytes;
    // Paths covered only after at least one earlier candidate failed this review.
    public int Fallbacks {get;internal init;}
}

/// Covers only explicitly selected receipt evidence. No APFS session, source
/// pathname or implicit search for jobs mentioned by other receipts.
public sealed partial class BatchCoverage
{
    public const int MaxObservations=300_000;
    public const int MaxCharacters=64<<20;
    readonly BatchIdentity[] inputs;
    public int? Baseline {get;}
    public IReadOnlyList<CoverageBatch> Batches {get;}
    public IReadOnlyList<CoverageRow> Rows {get;}
    public CoverageTotals Totals {get;}
    public ReviewState State {get;}
    public bool Repeated {get;}
    public bool AllCopies {get;}
    public string? StopReason {get;}
    public bool AllListedCovered=>State==ReviewState.Finished && Totals.Count>0 && Totals.Count==Totals.Covered;
    public bool HasWarnings=>Totals.Attention>0 || Totals.Unused>0 || Batches.Any(b=>b.HasWarnings) || Totals.Count==0 ||
        State is ReviewState.Stopped or ReviewState.Cancelled;

    BatchCoverage(BatchIdentity[] inputs,IReadOnlyList<CoverageBatch> batches,int? baseline,CoverageRow[] rows,
        ReviewState state=ReviewState.Preview,bool repeat=false,string? reason=null,bool allCopies=false)
    {
        this.inputs=inputs;Batches=batches;Baseline=baseline;Rows=Array.AsReadOnly(rows);
        State=state;Repeated=repeat;StopReason=reason;AllCopies=allCopies;
        int folders=0,extras=0,names=0,attention=0,first=0,second=0,fallbacks=0;
        int[] checks=new int[Enum.GetValues<CoverageCheck>().Length];
        int[] counts=new int[Enum.GetValues<CoverageStatus>().Length];
        int rechecked=0,rehashed=0,awaiting=0;
        long bytes=0,budget=0,recheckBytes=0;
        foreach(var row in rows)
        {
            counts[(int)row.Status]++;
            if(row.Folder)folders++;
            if(row.Extra)extras++;
            if(row.NameReview)names++;
            if(row.Issue)attention++;
            if(row.Status==CoverageStatus.Covered)bytes=checked(bytes+row.Size.GetValueOrDefault());
            bool fallback=false;
            foreach(var c in row.Candidates)
            {
                checks[(int)c.Check]++;
                if(c.First!=null)first++;
                if(c.Second!=null)second++;
                if(c.Rechecked)rechecked++;
                else if(c.Check==CoverageCheck.Match)awaiting++;
                if(c.Rehashed)rehashed++;
                recheckBytes=checked(recheckBytes+c.RecheckBytes);
                if(c.Failed && c.Batch<row.ChosenBatch)fallback=true;
                if(row.Status!=CoverageStatus.Conflict && c.Record=="verified")budget=checked(budget+c.Size!.Value);
            }
            if(fallback)fallbacks++;
        }
        int C(CoverageCheck check)=>checks[(int)check];
        int missing=C(CoverageCheck.Missing),different=C(CoverageCheck.Different),
            denied=C(CoverageCheck.Unavailable),changed=C(CoverageCheck.Changed);
        int N(CoverageStatus status)=>counts[(int)status];
        Totals=new(rows.Length,rows.Length-folders-extras,folders,extras,N(CoverageStatus.Pending),
            N(CoverageStatus.Covered),N(CoverageStatus.NoRecord),N(CoverageStatus.Missing),N(CoverageStatus.Unavailable),
            N(CoverageStatus.Different),N(CoverageStatus.Conflict),names,attention,
            missing+different+denied+changed,C(CoverageCheck.NotEligible),C(CoverageCheck.NotRead),bytes,budget)
        {
            PendingChecks=C(CoverageCheck.Pending),AwaitingRecheck=awaiting,
            MissingChecks=missing,DifferentChecks=different,UnavailableChecks=denied,ChangedChecks=changed,
            FirstReads=first,SecondReads=second,Fallbacks=fallbacks,
            Rechecked=rechecked,Rehashed=rehashed,RecheckBytes=recheckBytes
        };
    }
}
