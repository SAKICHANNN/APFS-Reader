using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;

namespace Apfs.Export;

public sealed record SavedReport(string Path,long Length,string Sha256,int Items);

/// A report records observations. It never authorizes a copy, skip or deletion.
public static class ReviewReport
{
    static readonly JsonSerializerOptions Json=new()
    {
        Encoder=ReceiptBudget.Encoder,PropertyNamingPolicy=JsonNamingPolicy.CamelCase
    };

    public static object Item(FileComparison row)=>new
    {
        type="verificationItem",expected=row.Expected,actualPath=row.File?.Path,identityNotice=row.File?.IdentityNotice,
        actualLength=row.File is {Kind:EntryKind.File}?row.File.Length:(long?)null,
        outcome=row.Outcome.ToString(),row.Label,row.First,row.Second,row.Reason,row.CandidateId,row.CandidateExcluded
    };

    public static object Item(CandidateRow row)=>new
    {
        type="independentItem",expected=row.Expected,objectId=row.Id,parentId=row.Record.Parent,
        directoryOutcome=row.Reference.Outcome.ToString(),outcome=row.State.ToString(),row.Label,
        row.First,row.Second,row.Readback,row.SavedName,row.Reason
    };

    public static SavedReport Save(CandidateReview check,string destination,int? sourceDisk=null,
        IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
        =>SaveRows(check.Reference,check,destination,sourceDisk,progress,cancel);

    public static SavedReport Save(DigestReview review,string destination,int? sourceDisk=null,
        IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
        =>SaveRows(review,null,destination,sourceDisk,progress,cancel);

    static SavedReport SaveRows(DigestReview review,CandidateReview? isolated,string destination,int? sourceDisk,
        IProgress<ScanProgress>? progress,CancellationToken cancel)
    {
        var cat=review.Catalog;
        var list=review.List;
        int count=isolated?.Rows.Count??review.Rows.Count;
        object begin;
        if(isolated!=null)
            begin=new {type="independentBegin",format=1,savedUtc=DateTime.UtcNow,algorithm="SHA-256",
                manifest=list.Sha256,list.Pinned,volume=cat.Volume.Uuid,xid=cat.Volume.Xid,snapshot=cat.Snapshot?.Xid,
                cat.Historical,partial=cat.Partial,root=review.Folder.Path,state=isolated.State.ToString(),
                items=count,referenceCount=review.Rows.Count,candidates=review.Totals.Candidates,isolated.Bytes,
                scope="Selected detached content only. No directory entries, original paths or attributes restored."};
        else begin=new {type="verificationBegin",format=1,savedUtc=DateTime.UtcNow,algorithm="SHA-256",
            manifest=list.Sha256,manifestFormat=list.Format.ToString(),list.Pinned,list.ChangedNames,
            volume=cat.Volume.Uuid,xid=cat.Volume.Xid,snapshot=cat.Snapshot?.Xid,cat.Historical,partial=cat.Partial,
            root=review.Folder.Path,state=review.State.ToString(),review.Repeated,
            items=review.Rows.Count,scope="Listed file contents only. No resource forks or unlisted files."};
        object End()
        {
            if(isolated!=null)
                return new{type="independentEnd",state=isolated.State.ToString(),isolated.AllMatched,isolated.StopReason,
                    sourceStoppedAtSave=cat.Faulted,isolated.Pending,isolated.Matches,isolated.Mismatches,isolated.Errors,
                    isolated.MatchingBytes,batchReceipt=isolated.Batch?.ManifestSha256};
            return new{type="verificationEnd",state=review.State.ToString(),review.AllMatched,review.StopReason,
                sourceStoppedAtSave=cat.Faulted,review.Totals};
        }
        return SaveTable(destination,sourceDisk,count,begin,
            i=>isolated!=null?Item(isolated.Rows[i]):Item(review.Rows[i]),End,progress,cancel);
    }

    internal static SavedReport SaveTable(string destination,int? sourceDisk,int count,object begin,
        Func<int,object> item,Func<object> end,IProgress<ScanProgress>? progress,CancellationToken cancel,
        Action<OutputDirectory>? validate=null)
    {
        cancel.ThrowIfCancellationRequested();
        using var output=new OutputDirectory(destination,cancel,sourceDisk);
        validate?.Invoke(output);
        cancel.ThrowIfCancellationRequested();
        using var report=output.NewReport(out string path);
        var file=report.Stream;
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long last=-1000;
        void Write(object line)
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(line,Json);
            if(file.Position+bytes.Length+1>output.Free-1024*1024)
                throw new IOException("目标盘空间不足，尚未保存核对报告。");
            file.Write(bytes);file.WriteByte(10);
            sha.AppendData(bytes);sha.AppendData("\n"u8);
        }
        Write(begin);
        int done=0;
        while(done<count)
        {
            cancel.ThrowIfCancellationRequested();
            Write(item(done));done++;
            long now=Environment.TickCount64;
            if(now-last>=100)
            {
                last=now;
                progress?.Report(new("正在保存逐项核对结果",done,count));
            }
        }
        cancel.ThrowIfCancellationRequested();
        Write(end());
        long length=file.Position;
        byte[] expected=sha.GetHashAndReset();
        file.Flush(true);
        if(length!=file.Length)throw new IOException("报告长度与写入记录不同。");
        file.Position=0;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(1<<20);
        try
        {
            while(file.Position<length)
            {
                cancel.ThrowIfCancellationRequested();
                int size=(int)Math.Min(length-file.Position,buffer.Length);
                file.ReadExactly(buffer,0,size);
                sha.AppendData(buffer,0,size);
                long now=Environment.TickCount64;
                if(now-last>=100 || file.Position==length)
                {
                    last=now;
                    progress?.Report(ScanProgress.Fraction("正在回读核对报告",(double)file.Position/length));
                }
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
        if(file.ReadByte()!=-1 || !sha.GetHashAndReset().AsSpan().SequenceEqual(expected))
            throw new IOException("报告回读不一致，未发布到目标位置。");
        cancel.ThrowIfCancellationRequested();
        report.Publish(null);
        return new(path,length,Convert.ToHexStringLower(expected),done);
    }
}
