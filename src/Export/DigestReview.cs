using System.Buffers;
using Apfs.Core;
namespace Apfs.Export;

public enum DigestOutcome { Pending, Missing, Unavailable, SizeMismatch, Match, Mismatch, ReadError, Unstable }
public enum ReviewState { Preview, Finished, Cancelled, Stopped }

public sealed record FileComparison(ExpectedFile Expected,Entry? File,DigestOutcome Outcome,
    string? First=null,string? Second=null,string? Reason=null)
{
    internal DetachedFile? Detached {get;init;}
    public ulong? CandidateId=>Detached?.Id;
    public string? CandidateExcluded {get;internal init;}
    public string Label=>Outcome switch
    {
        DigestOutcome.Pending=>"未核对内容",
        DigestOutcome.Missing=>"未找到路径",
        DigestOutcome.Unavailable=>"不可直接读取",
        DigestOutcome.SizeMismatch=>"大小不同",
        DigestOutcome.Match=>"摘要一致",
        DigestOutcome.Mismatch=>"摘要不同",
        DigestOutcome.ReadError=>"读取失败",
        DigestOutcome.Unstable=>"复读不一致",
        _=>throw new InvalidOperationException()
    };
    public bool Issue=>Outcome is not (DigestOutcome.Match or DigestOutcome.Pending);
}

public sealed record ReviewTotals(int Count,int Pending,int Missing,int Unavailable,int SizeMismatch,
    int Matches,int Mismatches,int ReadErrors,int Unstable,long EligibleBytes,long MatchedBytes)
{
    public int Issues=>Missing+Unavailable+SizeMismatch+Mismatches+ReadErrors+Unstable;
    public int Compared=>Matches+Mismatches;
    public int Eligible=>Count-Missing-Unavailable-SizeMismatch;
    public int Candidates {get;init;}
    public long CandidateBytes {get;init;}
}

/// Maps original, case-sensitive APFS component names. A transformed Windows
/// alias, a similar basename or the same length is never an identity test.
public sealed class DigestReview
{
    public Catalog Catalog {get;}
    public Entry Folder {get;}
    public DigestList List {get;}
    public IReadOnlyList<FileComparison> Rows {get;}
    public ReviewTotals Totals {get;}
    public ReviewState State {get;}
    public bool Repeated {get;}
    public string? StopReason {get;}
    public bool AllMatched=>State==ReviewState.Finished && Totals.Matches==Totals.Count && Totals.Count>0;

    DigestReview(Catalog catalog,Entry folder,DigestList list,FileComparison[] rows,ReviewState state,
        bool repeated=false,string? error=null)
    {
        Catalog=catalog;Folder=folder;List=list;State=state;Repeated=repeated;StopReason=error;
        Rows=Array.AsReadOnly(rows);
        var counts=new int[Enum.GetValues<DigestOutcome>().Length];
        long eligible=0,matched=0,candidateBytes=0;
        int candidates=0;
        foreach(var row in rows)
        {
            counts[(int)row.Outcome]++;
            if(row.Detached is {} hint)
            {
                if(row.Outcome!=DigestOutcome.Missing || row.File!=null || row.Expected.Length!=hint.Length)
                    throw new InvalidDataException("缺失目录项的线索与核对结果冲突。");
                candidates++;candidateBytes=checked(candidateBytes+hint.Length);
            }
            if(row.Outcome is DigestOutcome.Missing or DigestOutcome.Unavailable or DigestOutcome.SizeMismatch)continue;
            eligible=checked(eligible+row.File!.Length);
            if(row.Outcome==DigestOutcome.Match)matched=checked(matched+row.File.Length);
        }
        int Count(DigestOutcome kind)=>counts[(int)kind];
        Totals=new(rows.Length,Count(DigestOutcome.Pending),Count(DigestOutcome.Missing),Count(DigestOutcome.Unavailable),
            Count(DigestOutcome.SizeMismatch),Count(DigestOutcome.Match),Count(DigestOutcome.Mismatch),
            Count(DigestOutcome.ReadError),Count(DigestOutcome.Unstable),eligible,matched)
            {Candidates=candidates,CandidateBytes=candidateBytes};
        if(Totals.Count!=list.Entries.Count || Totals.Issues+Totals.Pending+Totals.Matches!=rows.Length)
            throw new InvalidDataException("清单项目统计不一致。");
    }

    public DigestReview ConfirmList(string trusted)
    {
        var list=List.Pin(trusted);
        return list==List?this:new(Catalog,Folder,list,Rows.ToArray(),State,Repeated,StopReason);
    }
    public static DigestReview Preview(Catalog catalog,Entry folder,DigestList list,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        catalog.RequireEntry(folder);
        if(!folder.IsFolder)throw new ArgumentException("请指定清单路径所对应的起始文件夹。");
        if(catalog.Faulted)throw new IOException(catalog.Failure);
        var aliases=new Dictionary<Entry,Dictionary<string,Entry>>();
        Entry? Exact(Entry dir,string name)
        {
            var ordinary=dir.Child(name);
            if(ordinary?.OriginalName==name)return ordinary;
            if(!aliases.TryGetValue(dir,out var index))
            {
                index=new(StringComparer.Ordinal);
                foreach(var e in dir.Children)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(e.Renamed && !index.TryAdd(e.OriginalName,e))
                        throw new InvalidDataException("原目录存在重名且无法消除歧义。");
                }
                aliases.Add(dir,index);
            }
            return index.GetValueOrDefault(name);
        }
        FileComparison Resolve(ExpectedFile expected)
        {
            var current=folder;
            var parts=expected.Path.Split('/');
            for(int i=0;i<parts.Length;i++)
            {
                string name=parts[i];
                if(!current.IsFolder)return new(expected,null,DigestOutcome.Unavailable,Reason:"上级路径不是可浏览的目录。");
                var next=Exact(current,name);
                if(next==null)
                {
                    var hint=i==parts.Length-1 && expected.Length is long size && current.MissingBranches>0?
                        catalog.Detached.Find(current.ObjectId,name,size):null;
                    string reason=current.MissingBranches>0?
                        $"上级目录有 {current.MissingBranches:N0} 个索引分支未读到，可能缺少目录项。":
                        "所选目录中找不到完全相同的原始路径。";
                    if(hint!=null)reason+="找到同名、同大小的独立记录。内容和原路径均未确认。";
                    var excluded=hint==null && i==parts.Length-1 && expected.Length is long count && current.MissingBranches>0?
                        catalog.Detached.DeclineReason(current.ObjectId,name,count):null;
                    if(excluded!=null)reason+="已排除同名同大小的记录。"+excluded;
                    return new(expected,null,DigestOutcome.Missing,Reason:reason){Detached=hint,CandidateExcluded=excluded};
                }
                current=next;
            }
            if(!current.Readable)return new(expected,current,DigestOutcome.Unavailable,Reason:current.Status);
            if(expected.Length is long length && length!=current.Length)
                return new(expected,current,DigestOutcome.SizeMismatch,Reason:"大小不同，未读取内容。");
            return new(expected,current,DigestOutcome.Pending);
        }
        var result=new FileComparison[list.Entries.Count];
        for(int i=0;i<result.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            result[i]=Resolve(list.Entries[i]);
        }
        if(catalog.Faulted)throw new IOException(catalog.Failure);
        return new(catalog,folder,list,result,ReviewState.Preview);
    }

    public DigestReview Verify(bool repeat=false,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        if(State!=ReviewState.Preview)throw new InvalidOperationException("请从清单预览开始核对。");
        var rows=Rows.ToArray();
        var buffer=ArrayPool<byte>.Shared.Rent(1<<20);
        int position=-1,done=0;
        long bytes=0,last=-1000;
        string? first=null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            if(Totals.Eligible==0)return new(Catalog,Folder,List,rows,ReviewState.Finished,repeat);
            Catalog.Verify(true,cancel);
            for(int i=0;i<rows.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var item=rows[i];
                if(item.Outcome!=DigestOutcome.Pending)continue;
                position=i;first=null;
                var entry=item.File!;
                void Report(long count,bool second)
                {
                    long now=Environment.TickCount64;
                    if(now-last<100)return;
                    last=now;
                    double walked=bytes+(repeat?((second?entry.Length:0d)+count)/2d:count);
                    string title=second?"复读":"核对";
                    string message=$"{title}  ·  {done+1:N0} / {Totals.Eligible:N0}\n{entry.Path}";
                    progress?.Report(ScanProgress.Fraction(message,Totals.EligibleBytes>0?
                        walked/Totals.EligibleBytes:(double)done/Totals.Eligible));
                }
                try
                {
                    Catalog.Verify(false,cancel);
                    var part=new CopyPart(entry);
                    first=VerifiedCopy.HashSource(Catalog,part,buffer,n=>Report(n,false),cancel);
                    string? second=null;
                    if(repeat)
                    {
                        cancel.ThrowIfCancellationRequested();
                        second=VerifiedCopy.HashSource(Catalog,part,buffer,n=>Report(n,true),cancel);
                        if(!Catalog.ConfirmReads(first,second))
                        {
                            rows[i]=item with{Outcome=DigestOutcome.Unstable,First=first,Second=second,Reason=Catalog.Failure};
                            return new(Catalog,Folder,List,rows,ReviewState.Stopped,repeat,Catalog.Failure);
                        }
                    }
                    var outcome=item.Expected.Sha256==first?DigestOutcome.Match:DigestOutcome.Mismatch;
                    rows[i]=item with{Outcome=outcome,First=first,Second=second};
                }
                catch(Exception ex)when(ex is InvalidDataException or NotSupportedException && !Catalog.Faulted)
                {
                    rows[i]=item with{Outcome=DigestOutcome.ReadError,First=first,Reason=ex.Message};
                }
                bytes+=entry.Length;
                done++;
                position=-1;
            }
            cancel.ThrowIfCancellationRequested();
            Catalog.Verify(true,cancel);
            return new(Catalog,Folder,List,rows,ReviewState.Finished,repeat);
        }
        catch(OperationCanceledException)when(!Catalog.Faulted)
        {
            return new(Catalog,Folder,List,rows,ReviewState.Cancelled,repeat,"核对已取消，结果仅包含已检查的项目。");
        }
        catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ObjectDisposedException or OperationCanceledException)
        {
            string message=Catalog.Failure??ex.Message;
            if(position>=0)rows[position]=rows[position] with{Outcome=DigestOutcome.ReadError,First=first,Reason=message};
            return new(Catalog,Folder,List,rows,ReviewState.Stopped,repeat,message);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }
}
