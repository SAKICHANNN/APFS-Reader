using System.Buffers;
using Apfs.Core;

namespace Apfs.Export;

public enum CandidateState { Pending, Match, Mismatch, Unstable, Stopped }

/// Remains distinct from a FileComparison. Even two matching reads do not
/// authenticate the missing directory entry, timestamps, or Mac attributes.
public sealed record CandidateRow(FileComparison Reference,CandidateState State=CandidateState.Pending,
    string? First=null,string? Second=null,string? Readback=null,string? Reason=null)
{
    internal DetachedFile Record=>Reference.Detached!;
    public ExpectedFile Expected=>Reference.Expected;
    public ulong Id=>Record.Id;
    public long Length=>Record.Length;
    public string Label=>State switch
    {
        CandidateState.Pending=>"仅有线索",
        CandidateState.Match when Readback!=null=>"已核对并另存",
        CandidateState.Match=>"两遍均与清单相符",
        CandidateState.Mismatch=>"与清单不同",
        CandidateState.Unstable=>"复读不一致",
        _=>"核对中止"
    };
    public string? SavedName=>State==CandidateState.Match && Readback!=null?CandidateBatch.OutputName(Expected,Id):null;
}

public sealed class CandidateReview
{
    public DigestReview Reference {get;}
    public IReadOnlyList<CandidateRow> Rows {get;}
    public ReviewState State {get;}
    public CopyResult? Batch {get;}
    public string? StopReason {get;}
    public long Bytes {get;}
    public long MatchingBytes {get;}
    public int Matches {get;}
    public int Mismatches {get;}
    public int Pending {get;}
    public int Errors=>Rows.Count-Matches-Mismatches-Pending;
    public bool AllMatched=>State==ReviewState.Finished && Matches==Rows.Count && Rows.Count>0;

    CandidateReview(DigestReview reference,CandidateRow[] rows,ReviewState state=ReviewState.Preview,
        CopyResult? batch=null,string? stop=null)
    {
        Reference=reference;Rows=Array.AsReadOnly(rows);State=state;Batch=batch;StopReason=stop;
        foreach(var row in rows)
        {
            Bytes=checked(Bytes+row.Length);
            if(row.State==CandidateState.Match){Matches++;MatchingBytes=checked(MatchingBytes+row.Length);}
            if(row.State==CandidateState.Mismatch)Mismatches++;
            if(row.State==CandidateState.Pending)Pending++;
        }
    }

    public static CandidateReview Preview(DigestReview reference,IReadOnlyCollection<int>? numbers=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(reference.Catalog.Faulted)throw new IOException(reference.Catalog.Failure);
        if(reference.List.Format!=DigestFormat.TransferList)
            throw new InvalidOperationException("独立核对需要同时记录路径、字节数和 SHA-256 的迁移清单。");
        if(numbers is {Count:0} || numbers?.Count>reference.Rows.Count)
            throw new ArgumentException("请指定有效的清单项目编号。");
        var selected=numbers?.ToHashSet();
        if(selected?.Count!=numbers?.Count)throw new ArgumentException("清单项目编号重复。");
        var rows=new List<CandidateRow>();
        var seen=new HashSet<ulong>();
        foreach(var row in reference.Rows)
        {
            cancel.ThrowIfCancellationRequested();
            if(row.Detached==null || selected!=null && !selected.Remove(row.Expected.Number))continue;
            if(row.Outcome!=DigestOutcome.Missing || row.File!=null || row.Expected.Length!=row.Detached.Length ||
                !seen.Add(row.Detached.Id))throw new InvalidDataException("独立记录重复或与清单预检不符。");
            rows.Add(new(row));
        }
        if(selected?.Count>0)throw new ArgumentException("指定的编号不属于通过筛选的独立记录。");
        if(rows.Count==0)throw new InvalidOperationException("这份清单在此目录下没有可独立核对的记录。");
        return new(reference,rows.ToArray());
    }

    public CandidateReview Run(string? destination=null,int? sourceDisk=null,IProgress<ScanProgress>? progress=null,
        CancellationToken cancel=default)
    {
        if(State!=ReviewState.Preview)throw new InvalidOperationException("请从独立记录预检开始。");
        if(!Reference.List.Pinned)throw new InvalidOperationException("请先用从可信来源取得的清单 SHA-256 确认清单。");
        cancel.ThrowIfCancellationRequested();
        var cat=Reference.Catalog;
        var guard=new OutputGuard(cat);
        if(cat.Faulted)throw new IOException(cat.Failure);
        using var store=destination==null?null:new CandidateBatch(this,destination,sourceDisk,cancel);
        var rows=Rows.ToArray();
        var bytes=ArrayPool<byte>.Shared.Rent(1<<20);
        long walked=0,last=-1000;
        string? stop=null;
        var state=ReviewState.Finished;
        try
        {
            cat.Verify(true,cancel);
            for(int i=0;i<rows.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var row=rows[i];
                string? first=null,second=null,readback=null;
                void Read(long offset,Span<byte> data)=>cat.ReadDetached(row.Record,offset,data);
                string Transfer(string step,int pass,Stream? input=null,Stream? output=null)
                {
                    return VerifiedCopy.Transfer(row.Length,Read,input,output,bytes,n=>
                    {
                        long now=Environment.TickCount64;
                        if(now-last<100)return;
                        last=now;
                        double part=(pass*(double)row.Length+n)/(store==null?2:3);
                        progress?.Report(ScanProgress.Fraction($"{step}  ·  {i+1:N0} / {rows.Length:N0}\n{row.Expected.Path}",
                            (walked+part)/Bytes));
                    },cancel);
                }
                try
                {
                    first=Transfer("独立核对",0);
                    cancel.ThrowIfCancellationRequested();
                    bool match=first==row.Expected.Sha256;
                    // Start no output until an independent read matches the
                    // trusted digest. An ordinary mismatch never gets a file.
                    using(var target=match?store?.Create(row,rows,i,cancel):null)
                    {
                        second=Transfer("复读独立记录",1,output:target?.Stream);
                        if(!cat.ConfirmReads(first,second))throw new IOException(cat.Failure);
                        cancel.ThrowIfCancellationRequested();
                        if(target!=null)
                        {
                            target.Stream.Flush(true);
                            target.Stream.Position=0;
                            readback=Transfer("回读独立副本",2,input:target.Stream);
                            if(first!=readback)throw new VerifiedCopy.Mismatch("目标回读与清单不同，已停止另存。");
                            cat.Verify(false,cancel);
                            cancel.ThrowIfCancellationRequested();
                            target.Publish(null,guard,cancel);
                        }
                    }
                    guard.Check();
                    rows[i]=new(row.Reference,match?CandidateState.Match:CandidateState.Mismatch,first,second,readback,
                        match?null:"两次读取一致，均与清单不同。未另存。");
                }
                catch(OperationCanceledException)when(!cat.Faulted){throw;}
                catch(Exception ex)when(OperationError(ex))
                {
                    bool changed=first!=null && second!=null && first!=second;
                    rows[i]=new(row.Reference,changed?CandidateState.Unstable:CandidateState.Stopped,
                        first,second,readback,cat.Failure??ex.Message);
                    store?.Observe(rows[i]);
                    throw;
                }
                store?.Observe(rows[i]);
                walked=checked(walked+row.Length);
            }
            cancel.ThrowIfCancellationRequested();
            cat.Verify(true,cancel);
            guard.Check();
        }
        catch(OperationCanceledException)when(!cat.Faulted)
        {state=ReviewState.Cancelled;stop="独立核对已取消。已核对的结果保留，其余项目未完成。";}
        catch(Exception ex)when(OperationError(ex))
        {state=ReviewState.Stopped;stop=cat.Failure??ex.Message;}
        finally{ArrayPool<byte>.Shared.Return(bytes,true);}
        var batch=store?.Finish(state,stop);
        return new(Reference,rows,state,batch,stop);
    }

    static bool OperationError(Exception e)=>e is IOException or InvalidDataException or NotSupportedException
        or ObjectDisposedException or UnauthorizedAccessException or OperationCanceledException;
}
