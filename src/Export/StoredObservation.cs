using Apfs.Core;
using System.Buffers;
namespace Apfs.Export;

// Only paths with a verified observation in this comparison are guarded.
// Volatile metadata stays in memory. It is never deserialized from the ledger.
internal readonly record struct StoredObservation(string Path,bool Folder,LocalStamp Stamp,string Digest)
{
    internal bool NeedsHash(OutputDirectory dir)=>!Folder && (dir.FileSystem!="NTFS" || Stamp.Change==0 || Stamp.Write==0);

    // Pin the observed identity first. Do not read a replacement merely
    // because its size agrees with a previously verified file.
    internal bool CheckPinnedHash(OutputDirectory dir,byte[] buffer,Action<long> update,CancellationToken cancel)
    {
        if(Folder)throw new InvalidOperationException();
        cancel.ThrowIfCancellationRequested();
        dir.Visit(System.IO.Path.GetDirectoryName(Path)!);
        using var proof=dir.CheckLocal(System.IO.Path.GetFileName(Path),out var current);
        return proof!=null && current==Stamp && Check(dir,buffer,update,cancel,true);
    }

    internal bool Check(OutputDirectory dir,byte[] buffer,Action<long> update,CancellationToken cancel,
        bool requireHash=false)
    {
        if(Folder)
        {
            dir.Visit(Path);
            return dir.FolderStamp==Stamp;
        }
        // Use the complete content on coarser file systems or when change
        // timestamps are absent. Metadata is never itself proof of content.
        if(requireHash || NeedsHash(dir))
        {
            var item=new AuditPart(Path,false,false,Stamp.Length,Digest,0,null,null);
            return ArchiveAudit.CheckStoredPart(dir,item,buffer,update,cancel)==Stamp;
        }
        dir.Visit(System.IO.Path.GetDirectoryName(Path)!);
        using var current=dir.CheckLocal(System.IO.Path.GetFileName(Path),out var stamp);
        return current!=null && stamp==Stamp;
    }
}

internal sealed partial class BatchInputs
{
    internal void CheckUsed(CopyPlan plan,IProgress<CopyProgress>? progress,bool finishing,int verified,int failed,
        int skipped,long completedBytes,CancellationToken cancel)
    {
        var guard=plan.Previous!;
        var summary=plan.Comparison!;
        int count=summary.AlreadyMatched+summary.MatchedFolders,done=0;
        if(guard.Inputs.Count!=pins.Count || guard.Inputs.Sum(b=>b.Used.Count)!=count)
            throw new IOException("旧副本的复查范围不完整。请重新核对。");
        if(count==0)return;
        string phase=finishing?"收尾复查旧副本":"开始前复查旧副本";
        long last=-1000;
        var buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            for(int i=0;i<pins.Count;i++)
            {
                var (dir,journal)=pins[i];
                var expected=guard.Inputs[i];
                dir.LocalFolder("");
                if(dir.LocalRoot!=expected.Root || OutputDirectory.CheckStream(journal)!=expected.Journal)
                    throw new IOException($"第 {i+1} 批的目录或记录发生变化，请重新核对。");
                foreach(var part in expected.Used)
                {
                    cancel.ThrowIfCancellationRequested();
                    guard.Check(plan.Catalog);
                    void Report(long offset)
                    {
                        long now=Environment.TickCount64;
                        if(now-last<110)return;
                        last=now;
                        progress?.Report(new($"{phase}  ·  {done+1:N0} / {count:N0}",part.Path,
                            finishing?plan.TotalItems:0,plan.TotalItems,finishing?3*plan.Bytes:0,plan.Bytes,
                            verified,failed,skipped,offset,part.Stamp.Length)
                        {
                            Stage=finishing?CopyStage.CheckPreviousAfter:CopyStage.CheckPreviousBefore,
                            ReviewIndex=done+1,ReviewCount=count,VerifiedBytes=completedBytes
                        });
                    }
                    Report(0);
                    try
                    {
                        if(!part.Check(dir,buffer,Report,cancel))
                            throw new IOException("原来采用的副本已变化或缺失。");
                    }
                    catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        throw new IOException($"第 {i+1} 批的旧副本未通过复查。请保留全部批次并重新核对。\n{part.Path}\n{ex.Message}",ex);
                    }
                    done++;
                }
            }
            cancel.ThrowIfCancellationRequested();
            guard.Check(plan.Catalog);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }
}
