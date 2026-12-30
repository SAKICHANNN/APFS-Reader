using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// This path owns a new exclusive NTFS file. There is deliberately no
// constructor taking an existing image, drive, handle or caller-supplied
// list of ranges. The only writable object is the unpublished stage.
internal sealed partial class FreshImageFile
{
    object? chunkToken;
    ChunkPrimary? chunkPrimary;
    bool confirmingChunk;
    internal (long Compared,long Written,int Runs) LastPayload {get;private set;}

    internal static FreshImageFile StartChunks(string target,ChunkVolume blank,
        out ISource current,CancellationToken cancel=default,NativeDiskLayout? disk=null,
        NativeVolumes.PreparationMeter? meter=null)
    {
        cancel.ThrowIfCancellationRequested();
        CheckRevision(ChunkActiveImage.Supports(blank.Layout.Length) && blank.Xid==1 &&
            blank.Verification is {Mode:ChunkReadMode.Full,Files:0,Directories:0,Checkpoints:1});
        return StartChunkCopy(target,blank,null,out current,cancel,disk,meter);
    }

    internal static FreshImageFile StartChunkContinuation(string target,ReopenSource.ChunkContinuation history,
        out ISource current,CancellationToken cancel,NativeVolumes.PreparationMeter? meter=null)
    {
        cancel.ThrowIfCancellationRequested();
        history.Lease.RequireEditableCopy();
        var p=history.Receipt;
        var previous=history.Previous;
        CheckRevision(p.Disk==null && previous.Verification.Mode==ChunkReadMode.Full && previous.Xid==p.Xid &&
            previous.Layout.Length==p.Bytes && ChunkActiveImage.Supports(p.Bytes) && p.Xid>=2);
        history.Lease.Verify(cancel);
        return StartChunkCopy(target,previous,history,out current,cancel,null,meter);
    }

    // A continuation owns a new file just like a blank. Never transfer a
    // writable source handle, source free-list or unverified delta to a sink.
    static FreshImageFile StartChunkCopy(string target,ChunkVolume model,ReopenSource.ChunkContinuation? history,
        out ISource current,CancellationToken cancel,NativeDiskLayout? disk,NativeVolumes.PreparationMeter? meter)
    {
        if(disk!=null)
        {
            disk.Check();
            CheckRevision(history==null && model.Layout.Length==disk.PartitionBytes);
        }
        var policy=disk!=null?DiskAllocation(disk):
            SparseStage(model.Layout.Length)?ImageAllocation.SparseStage:ImageAllocation.Dense;
        var file=new FreshImageFile(target,model.Layout.Length,allocation:policy,disk:disk);
        var buffer=new byte[MiB];
        try
        {
            file.chunkToken=model.VersionToken;
            file.chunkPrimary=new ChunkPrimary(model);
            file.windowDigests=new byte[checked(32*model.Layout.MiB)];
            var write=meter?.Track(NativePreparationStep.WritingImage);
            write?.Invoke(0,model.Layout.Length);
            while(file.Written<model.Layout.Length)
            {
                cancel.ThrowIfCancellationRequested();
                model.View.Read(file.Written,buffer);
                Digest(buffer,file.Window(checked((int)(file.Written/MiB))));
                file.Append(buffer);
                if(file.Written==model.Layout.Length || file.Written%(16<<20)==0)
                    write?.Invoke(file.Written,model.Layout.Length);
            }
            current=file.Seal(cancel,meter?.Readback());
            CheckRevision(model.Verify(current,cancel:cancel)==model.Verification &&
                model.View.Sha256(cancel,meter?.Track(NativePreparationStep.ComparingImage))==file.Sha256);
            if(history!=null)
            {
                history.Lease.Verify(cancel);
                CheckRevision(history.Receipt.Sha256.Equals(file.Sha256,StringComparison.OrdinalIgnoreCase));
            }
            return file;
        }
        catch{file.Dispose();throw;}
        finally{Array.Clear(buffer);}
    }

    internal ISource ReviseChunks(ChunkVolume before,ChunkVolume next,CancellationToken cancel=default)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                cancel.ThrowIfCancellationRequested();
                CheckRevision(!chunksFinal && !revisable && inspected && chunkPrimary!=null &&
                    chunkToken==before.VersionToken &&
                    next.Follows(chunkToken) && next.Layout.Length==length && before.Layout.Length==length &&
                    next.Xid==before.Xid+1 && windowDigests?.Length==32*before.Layout.MiB);
                stage=Stage.Revising;
                current=null;
                inspected=false;
                hash=null;

                CheckStage();
                if(allocation==ImageAllocation.SparseStage)
                {
                    // Reserve for one entire main slot and all metadata even
                    // when no physical ranges have yet been allocated there.
                    var g=next.Layout;
                    RequireRoom(guard.AvailableBytes(),checked((long)(g.First+g.VolumeWidth)*PageBytes));
                }
                using var windows=new WindowAudit(this,cancel);
                var file=guard.Stream;
                int barriers=0;
                void Check(AccessKind kind,PublicationStage part,long at,int count)
                {
                    Require(Stage.Revising);
                    cancel.ThrowIfCancellationRequested();
                    CheckRevision((int)part==barriers+(kind==AccessKind.Read?0:1) &&
                        part is >=PublicationStage.Retired and <=PublicationStage.Checkpoint &&
                        at>=PageBytes && count>0 && count<=length-at && at%PageBytes==0 && count%PageBytes==0 &&
                        file.Length==StoredBytes);
                }
                long compared=0,writtenBytes=0;
                int runs=0;
                void Store(long at,ReadOnlySpan<byte> bytes)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(allocation==ImageAllocation.SparseStage)RequireRoom(guard.AvailableBytes(),bytes.Length);
                    file.Position=Position(at,bytes.Length);
                    file.Write(bytes);
                }
                int Write(PublicationStage part,long at,ReadOnlySpan<byte> bytes)
                {
                    Check(AccessKind.Write,part,at,bytes.Length);
                    bool payload=part==PublicationStage.Payload;
                    var before=windows.Before(at,bytes.Length,payload);
                    if(!payload)Store(at,bytes);
                    else
                    {
                        compared+=bytes.Length;
                        foreach(var (start,size) in new ChangedPages(before,bytes))
                        {
                            Store(at+start,bytes.Slice(start,size));
                            writtenBytes+=size;
                            runs++;
                        }
                    }
                    // The sink still flushes and reads every proposed byte.
                    return bytes.Length;
                }
                void Flush(PublicationStage part)
                {
                    Require(Stage.Revising);
                    cancel.ThrowIfCancellationRequested();
                    CheckRevision((int)part==barriers+1 && barriers<(int)PublicationStage.Checkpoint);
                    file.Flush(true);
                    CheckStage();
                    barriers++;
                }
                int Read(PublicationStage part,long at,Span<byte> bytes)
                {
                    Check(AccessKind.Read,part,at,bytes.Length);
                    file.Position=Position(at,bytes.Length);
                    file.ReadExactly(bytes);
                    return bytes.Length;
                }
                var sink=new ChunkSink(length,Write,Flush,Read,keepPrimary:true);
                long changed=next.Apply(sink,cancel);
                Require(Stage.Revising);
                CheckRevision(barriers==(int)PublicationStage.Checkpoint && changed>0 && changed<=length);
                windows.After(next);
                CheckStage();
                Require(Stage.Revising);
                chunkToken=next.VersionToken;
                stage=Stage.Sealed;
                var output=current=new Reader(this);
                chunkPrimary!.Verify(next,output,cancel);
                Require(Stage.Sealed);
                cancel.ThrowIfCancellationRequested();
                LastPayload=(compared,writtenBytes,runs);
                return output;
            }
            catch{Fail();throw;}
        }
    }

    enum AccessKind { Read,Write }

    internal void CommitChunks(ChunkVolume latest,string expected,CancellationToken cancel=default)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                CheckRevision(chunksFinal && !revisable && inspected && chunkToken==latest.VersionToken &&
                    ValidDigest(expected) && hash==expected && latest.Verification.Mode==ChunkReadMode.Full);
                CheckWhole(expected,cancel);
                Require(Stage.Sealed);
                confirmingChunk=true;
                Commit(cancel);
            }
            catch{Fail();throw;}
            finally{confirmingChunk=false;}
        }
    }
}
