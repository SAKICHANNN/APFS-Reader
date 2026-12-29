using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Core;
namespace Apfs.Export;

/// No destination name becomes visible before two source reads, a flushed
/// destination readback and matching SHA-256 digests. Never resumes by size.
public static class VerifiedCopy
{
    internal static string RawPath(Entry entry)=>entry.OriginalPath;
    internal sealed class Mismatch(string message):IOException(message);
    internal static string HashSource(Catalog catalog,CopyPart part,byte[] buffer,Action<long> report,CancellationToken cancel)
        =>Hash(catalog,part,null,null,buffer,report,cancel);
    internal delegate void Reader(long offset,Span<byte> bytes);
    static string Hash(Catalog catalog,CopyPart entry,Stream? input,Stream? output,byte[] buffer,Action<long> report,
        CancellationToken cancel)
        =>Transfer(entry.Length,(offset,data)=>catalog.ReadCancellable(entry.Entry,offset,data,cancel,entry.Attribute),
            input,output,buffer,report,cancel);
    internal static string Transfer(long length,Reader read,Stream? input,Stream? output,byte[] buffer,
        Action<long> report,CancellationToken cancel)
    {
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if(input!=null && input.Length!=length)throw new Mismatch("目标文件长度与源端不符。");
        long offset=0;
        while(offset<length)
        {
            cancel.ThrowIfCancellationRequested();
            int n=(int)Math.Min(buffer.Length,length-offset);
            var data=buffer.AsSpan(0,n);
            if(input==null)read(offset,data);else input.ReadExactly(data);
            sha.AppendData(data);output?.Write(data);
            offset+=n;
            report(offset);
        }
        if(input!=null && input.ReadByte()!=-1)throw new Mismatch("目标文件出现多余数据。");
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
    public static CopyResult Run(CopyPlan plan,string destination,IProgress<CopyProgress>? progress=null,
        CancellationToken cancel=default,bool allowUncertain=false)
    {
        cancel.ThrowIfCancellationRequested();
        Catalog catalog=plan.Catalog;
        plan.Local?.Check(destination);
        if(plan.Previous is { } previous)
        {
            if(plan.Empty)throw new InvalidOperationException("所选项目均与旧副本一致，未创建新批次。");
            previous.RequireOutside(destination);
            previous.Check(catalog);
        }
        plan.Guard.Check();
        if(catalog.NeedsAttention && !allowUncertain)
            throw new InvalidOperationException("请先确认历史目录或部分目录的内容风险。");
        var receipt=ReceiptBudget.Measure(plan,cancel);
        long reserve=AuditReceipt.MaxBytes-receipt.Bytes;
        catalog.Verify(true,cancel);
        using var output=new OutputDirectory(destination,cancel,plan.PhysicalSource);
        plan.Local?.Review.ExcludeRoot(output);
        using var previousPins=BatchInputs.Hold(plan,output,cancel);
        previousPins?.CheckUsed(plan,progress,false,0,0,0,0,cancel);
        long budget=checked(plan.Bytes+receipt.Bytes+(plan.Items.Count+plan.ExtraCount)*8192L+1024*1024);
        if(output.Free<budget)throw new IOException($"目标盘可用空间不足。预计需要至少 {budget:N0} 字节。");
        cancel.ThrowIfCancellationRequested();
        plan.Local?.Check(destination);
        plan.Previous?.Check(catalog);
        plan.Guard.Check();
        output.Begin(receipt.LongestTarget);
        using var journal=new ReceiptWriter(output);
        string job=output.Job;
        int verified=0,attrs=0,skipped=0,failed=0,done=0;
        int differences=0,identityWarnings=0;
        bool stable=false,cancelled=false;
        long completedBytes=0,walked=0,lastUpdate=0;
        string? error=null;
        void Write(object record,bool sync=false)=>journal.Write(record,sync);
        Write(ReceiptWriter.BeginRecord(plan,output.FileSystem),true);
        var buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            foreach(var part in plan.Parts)
            {
                cancel.ThrowIfCancellationRequested();
                plan.Previous?.Check(catalog);
                plan.Guard.Check();
                var e=part.Entry;
                var attribute=part.Attribute?.Name;
                string source=RawPath(e);
                string relative=part.Relative;
                string? first=null,second=null,readback=null;
                var prior=plan.Prior?.GetValueOrDefault(part);
                void Report(CopyStage stage,string phase,int pass,long offset,bool force=false)
                {
                    long now=Environment.TickCount64;
                    if(!force && now-lastUpdate<100)return;
                    lastUpdate=now;
                    long work=checked(walked*3+(part.Readable?(pass*part.Length+offset):0));
                    progress?.Report(new(phase,e.Path+(attribute!=null?"  ·  附加数据":""),done,plan.TotalItems,work,plan.Bytes,
                        verified,failed,skipped,offset,part.Length){Stage=stage,VerifiedBytes=completedBytes});
                }
                if(part.Folder)
                {
                    output.Enter(relative);
                    Write(new {type="folder",source,relative,id=e.ObjectId});
                    continue;
                }
                if(!part.Readable)
                {
                    skipped++;done++;
                    Write(new {type="skipped",source,relative,id=e.ObjectId,attribute,reason=part.Problem});
                    Report(CopyStage.Skipped,"已跳过不可读项",0,0,done==plan.TotalItems);
                    continue;
                }
                try
                {
                    Report(CopyStage.Copying,"正在复制",0,0,done==0);
                    plan.Local?.DuringCopy();
                    catalog.Verify(false,cancel);
                    if(attribute!=null)output.Enter(e.ObjectId.ToString("X16"),true);
                    else output.Enter(e.Parent!.Path);
                    using(var target=output.Create(part.Name))
                    {
                        var stream=target.Stream;
                        first=Hash(catalog,part,null,stream,buffer,n=>Report(CopyStage.Copying,"正在复制",0,n),cancel);
                        if(plan.Local?.EarlierRead(part) is {} seen && !catalog.ConfirmReads(seen,first))
                            throw new Mismatch(catalog.Failure!);
                        if(prior?.Current!=null && !catalog.ConfirmReads(prior.Current,first))
                            throw new Mismatch(catalog.Failure!);
                        cancel.ThrowIfCancellationRequested();
                        stream.Flush(true);
                        second=Hash(catalog,part,null,null,buffer,n=>Report(CopyStage.Rereading,"复读源文件",1,n),cancel);
                        if(!catalog.ConfirmReads(first,second))throw new Mismatch(catalog.Failure!);
                        stream.Position=0;
                        readback=Hash(catalog,part,stream,null,buffer,n=>Report(CopyStage.CheckingTarget,"核对目标副本",2,n),cancel);
                        if(first!=readback)throw new Mismatch("目标副本回读与源端不一致，已停止本批复制。");
                        catalog.Verify(false,cancel);
                        cancel.ThrowIfCancellationRequested();
                        plan.Local?.DuringCopy();
                        plan.Previous?.Check(catalog);
                        target.Publish(e.ModifiedUtc,plan.Guard,cancel);
                    }
                }
                catch(OperationCanceledException)
                {
                    Write(new {type="interrupted",source,relative,id=e.ObjectId,attribute,first,second,readback},true);
                    throw;
                }
                catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                {
                    failed++;done++;walked+=part.Length;
                    var reason=ReceiptBudget.Reason(ex.Message,ref reserve);
                    Write(new {type="failed",source,relative,id=e.ObjectId,attribute,size=part.Length,first,second,readback,reason},true);
                    Report(CopyStage.Failed,"文件未通过",0,0,failed==1 || done==plan.TotalItems);
                    if(catalog.Faulted || ex is Mismatch || !FileSpecific(ex))throw;
                    continue;
                }
                verified++;done++;walked+=part.Length;completedBytes+=part.Length;
                if(prior!=null && !prior.Previous.Equals(first,StringComparison.OrdinalIgnoreCase))differences++;
                if(attribute!=null)attrs++;
                if(e.IdentityNotice!=null)identityWarnings++;
                Write(new {type="verified",source,relative,id=e.ObjectId,attribute,size=part.Length,first,second,readback,
                    modifiedUtc=e.ModifiedUtc,previous=prior?.Previous,localObservation=plan.Local?.Reason(part),identityNotice=e.IdentityNotice},verified%32==0);
                Report(CopyStage.Verified,"已核对",0,0,done==plan.TotalItems);
            }
            previousPins?.CheckUsed(plan,progress,true,verified,failed,skipped,completedBytes,cancel);
            progress?.Report(new("收尾检查与保存记录","",done,plan.TotalItems,walked*3,plan.Bytes,verified,failed,skipped,0,0)
                {Stage=CopyStage.Finalizing,VerifiedBytes=completedBytes});
            cancel.ThrowIfCancellationRequested();
            catalog.Verify(true,cancel);
            plan.Previous?.Check(catalog);
            plan.Guard.Check();
            cancel.ThrowIfCancellationRequested();
            stable=true;
        }
        catch(OperationCanceledException){cancelled=true;}
        catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {error=ex.Message;}
        finally {ArrayPool<byte>.Shared.Return(buffer,true);}
        var result=new CopyResult(job,journal.Name,plan.TotalItems,verified,failed,skipped,completedBytes,
            cancelled,stable,error,attrs){Comparison=plan.Comparison,PreviousDifferences=differences,IdentityWarnings=identityWarnings};
        return journal.End(result);
    }

    static bool FileSpecific(Exception ex)=>ex is InvalidDataException or NotSupportedException ||
        ex is IOException && (ex.HResult&0xffff) is 80 or 183;
}
