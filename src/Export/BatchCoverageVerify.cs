using System.Buffers;
using Apfs.Core;
namespace Apfs.Export;

internal sealed partial class BatchInputs
{
    internal void ConfirmCoverage(IReadOnlyList<BatchIdentity> identities)
    {
        for(int i=0;i<identities.Count;i++)
        {
            var (dir,journal)=pins[i];
            dir.LocalFolder("");
            if(dir.LocalRoot!=identities[i].Root || OutputDirectory.CheckStream(journal)!=identities[i].Journal)
                throw new IOException("批次目录或记录发生变化。");
        }
    }
}

public sealed partial class BatchCoverage
{
    // Finalize the private observation array without changing the preview.
    // A confirmed candidate counts even when the overall review stopped.
    internal BatchCoverage CompleteReview(CoverageRow[] rows,ReviewState state,bool repeat,bool allCopies,string? reason)
    {
        for(int i=0;i<rows.Length;i++)
        {
            var row=rows[i];
            if(ReferenceEquals(row,Rows[i]))continue;
            int? chosen=null;
            bool pending=false,different=false,unavailable=false;
            foreach(var c in row.Candidates)
            {
                if(c.Rechecked)chosen??=c.Batch;
                else if(c.Check is CoverageCheck.Pending or CoverageCheck.Match)pending=true;
                else if(c.Check==CoverageCheck.Different)different=true;
                else if(c.Check is CoverageCheck.Unavailable or CoverageCheck.Changed)unavailable=true;
            }
            var status=chosen!=null?CoverageStatus.Covered:pending?CoverageStatus.Pending:
                different?CoverageStatus.Different:unavailable?CoverageStatus.Unavailable:CoverageStatus.Missing;
            rows[i]=row with {Status=status,ChosenBatch=chosen};
        }
        return new(inputs,Batches,Baseline,rows,state,repeat,reason,allCopies);
    }

    public BatchCoverage Verify(bool repeat=false,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null,
        bool allCopies=false)
    {
        if(State!=ReviewState.Preview)throw new InvalidOperationException("请从离线批次预检开始。");
        var rows=Rows.ToArray();
        var buffer=ArrayPool<byte>.Shared.Rent(1<<20);
        var last=Environment.TickCount64-1000;
        // Bounded by MaxObservations. Do not retain file handles or expose
        // transient file identities in the caller's preview or saved report.
        var matches=new List<MatchTarget>();
        BatchCoverage Finish(ReviewState state,string? reason=null)=>CompleteReview(rows,state,repeat,allCopies,reason);
        try
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new("复查批次目录和全部记录摘要",0,rows.Length));
            using var opened=BatchInputs.Reopen(inputs,cancel);
            for(int i=0;i<rows.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var row=rows[i];
                if(row.Status!=CoverageStatus.Pending)continue;
                var attempts=row.Candidates.ToArray();
                rows[i]=row with {Candidates=Array.AsReadOnly(attempts)};
                int? chosen=null;
                for(int j=0;j<attempts.Length;j++)
                {
                    var c=attempts[j];
                    if(c.Check!=CoverageCheck.Pending)continue;
                    if(chosen!=null && !allCopies)
                    {
                        attempts[j]=c with {Check=CoverageCheck.NotRead};
                        continue;
                    }
                    cancel.ThrowIfCancellationRequested();
                    void Report(int pass,long offset)
                    {
                        long now=Environment.TickCount64;
                        if(now-last<120)return;
                        last=now;
                        double fraction=c.Size>0?(double)offset/c.Size.Value:0;
                        double step=(j+(pass+fraction)/(repeat?2:1))/attempts.Length;
                        string phase=pass==0?"核对副本":"完整复读";
                        var text=$"第 {c.Batch} 批  ·  {phase}  ·  {i+1:N0} / {rows.Length:N0}\n{DirectoryIndex.Label(c.Path)}";
                        progress?.Report(ScanProgress.Fraction(text,(i+step)/rows.Length));
                    }
                    try
                    {
                        Report(0,0);
                        cancel.ThrowIfCancellationRequested();
                        CheckCandidate(opened.CoverageDirectory(c.Batch),attempts,j,repeat,buffer,Report,cancel,out var stamp);
                        if(attempts[j].Check==CoverageCheck.Match)
                        {
                            chosen??=c.Batch;
                            matches.Add(new(attempts,j,stamp));
                        }
                    }
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        int code=ex.HResult&0xffff;
                        bool absent=ex is IOException && code is 2 or 3;
                        attempts[j]=attempts[j] with
                        {
                            Check=absent?CoverageCheck.Missing:CoverageCheck.Unavailable,
                            Reason=absent?"未找到对应的本地副本。":$"无法安全读取本地副本（0x{ex.HResult:X8}）。"
                        };
                        // Do not keep probing a disconnected or failing volume.
                        if(DeviceFailure(ex))
                            return Finish(ReviewState.Stopped,"出现设备读取异常，已停止本次检查。");
                    }
                    if(attempts[j].Check==CoverageCheck.Changed)
                        return Finish(ReviewState.Stopped,"同一副本在核对中发生变化，已停止。");
                }
            }
            cancel.ThrowIfCancellationRequested();
            if(!RecheckMatches(opened,matches,buffer,progress,cancel))
                return Finish(ReviewState.Stopped,"收尾复查出现设备读取异常，已停止本次检查。");
            cancel.ThrowIfCancellationRequested();
            opened.ConfirmCoverage(inputs);
            cancel.ThrowIfCancellationRequested();
            return Finish(ReviewState.Finished);
        }
        catch(OperationCanceledException)
        {
            return Finish(ReviewState.Cancelled,"已取消。未完成的项目不计入已覆盖。");
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return Finish(ReviewState.Stopped,"无法重新确认已选批次目录和记录。请重新预检。");
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }

    static bool DeviceFailure(Exception ex)=>ex is IOException && (ex.HResult&0xffff) is 21 or 23 or 31 or 55 or 121 or 995 or 1117 or 1167;

    readonly record struct MatchTarget(CoverageCandidate[] Attempts,int Index,LocalStamp Stamp);

    // Sequential observations, never an atomic snapshot. A failed final
    // check invalidates only that candidate and preserves its original hashes.
    static bool RecheckMatches(BatchInputs opened,List<MatchTarget> matches,byte[] buffer,
        IProgress<ScanProgress>? progress,CancellationToken cancel)
    {
        if(matches.Count==0)return true;
        const string stage="收尾复查已匹配副本";
        progress?.Report(new(stage,0,matches.Count));
        long last=Environment.TickCount64;
        for(int i=0;i<matches.Count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var (attempts,index,stamp)=matches[i];
            var c=attempts[index];
            var dir=opened.CoverageDirectory(c.Batch);
            var observed=new StoredObservation(c.Path,c.Record=="folder",stamp,c.Digest??"");
            bool hash=observed.NeedsHash(dir);
            CoverageCheck? outcome=null;
            long bytes=0;
            void Report(long offset)
            {
                bytes=offset;
                long now=Environment.TickCount64;
                if(now-last<120)return;
                last=now;
                double fraction=stamp.Length>0?(double)offset/stamp.Length:0;
                progress?.Report(ScanProgress.Fraction($"{stage}  ·  {i+1:N0} / {matches.Count:N0}\n{DirectoryIndex.Label(c.Path)}",
                    (i+fraction)/matches.Count));
            }
            try
            {
                Report(0);
                cancel.ThrowIfCancellationRequested();
                bool confirmed=hash?observed.CheckPinnedHash(dir,buffer,Report,cancel):observed.Check(dir,buffer,Report,cancel);
                outcome=confirmed?CoverageCheck.Match:CoverageCheck.Changed;
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Failure to obtain a handle is not proof of changed content.
                outcome=ex is InvalidDataException || ex is IOException && (ex.HResult&0xffff) is 2 or 3?
                    CoverageCheck.Changed:CoverageCheck.Unavailable;
                if(DeviceFailure(ex))return false;
            }
            finally
            {
                attempts[index]=c with
                {
                    Check=outcome??c.Check,
                    Reason=outcome switch
                    {
                        CoverageCheck.Changed=>"收尾复查时副本已变化或缺失。",
                        CoverageCheck.Unavailable=>"收尾复查无法重新确认副本。",
                        _=>c.Reason
                    },
                    Rechecked=outcome==CoverageCheck.Match,Rehashed=outcome==CoverageCheck.Match && hash,RecheckBytes=bytes
                };
            }
        }
        return true;
    }

    static void CheckCandidate(OutputDirectory directory,CoverageCandidate[] attempts,int index,bool repeat,byte[] buffer,
        Action<int,long> report,CancellationToken cancel,out LocalStamp stamp)
    {
        var c=attempts[index];
        if(c.Record=="folder")
        {
            directory.Visit(c.Path);
            stamp=directory.FolderStamp;
            attempts[index]=c with {Check=CoverageCheck.Match};
            return;
        }
        directory.Visit(Path.GetDirectoryName(c.Path)!);
        string name=Path.GetFileName(c.Path);
        using var held=directory.ReadFile(name);
        var original=stamp=OutputDirectory.CheckStream(held);
        if(original.Length!=c.Size)
        {
            attempts[index]=c with {Check=CoverageCheck.Different,Reason=$"大小不同，实际 {original.Length:N0} 字节，未读取正文。"};
            return;
        }

        // Keep write/delete sharing denied. A second pass reopens the file
        // and hashes every byte even on NTFS, including zero-length files.
        for(int pass=0;pass<(repeat?2:1);pass++)
        {
            cancel.ThrowIfCancellationRequested();
            using var fresh=pass==0?null:directory.ReadFile(name);
            var input=fresh??held;
            if(OutputDirectory.CheckStream(input)!=original)
            {
                attempts[index]=attempts[index] with {Check=CoverageCheck.Changed,Reason="复读时文件身份已变。"};
                return;
            }
            string hash=VerifiedCopy.Transfer(original.Length,(_,_)=>throw new InvalidOperationException(),
                input,null,buffer,n=>report(pass,n),cancel);
            attempts[index]=pass==0?c with {First=hash}:attempts[index] with {Second=hash};
            if(OutputDirectory.CheckStream(input)!=original || OutputDirectory.CheckStream(held)!=original ||
                hash!=attempts[index].First)
            {
                attempts[index]=attempts[index] with {Check=CoverageCheck.Changed,Reason="文件在核对中变化或复读摘要不同。"};
                return;
            }
        }
        bool same=attempts[index].First!.Equals(c.Digest,StringComparison.OrdinalIgnoreCase);
        attempts[index]=attempts[index] with {Check=same?CoverageCheck.Match:CoverageCheck.Different,
            Reason=same?null:"副本 SHA-256 与复制记录不符。"};
    }
}
