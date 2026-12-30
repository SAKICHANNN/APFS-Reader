using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// Owned by the ordinary Windows host. Synchronize is called under the
// workspace dispatcher lock, before releasing a Flush or final drain.
// No caller supplies block addresses, existing destination handles or a
// device. Only a verified continuation can retain a predecessor's UUIDs.
internal sealed partial class ChunkActiveImage:WritableImage
{
    internal sealed record Seed(ChunkLayout Layout,Guid Box,Guid Volume,string Label,ulong Created,string Sha256);
    readonly object gate=new();
    readonly Session session;
    readonly View view;
    readonly WorkspaceTree tree;
    readonly WorkspaceFileGuard guard;
    readonly FreshImageFile file;
    readonly Seed seed;
    ChunkVolume volume;
    ChunkWorkspace? accepted;
    ISource current;
    Snapshot state;
    bool busy,failed,drained,published,closed;
    internal override Snapshot State=>Volatile.Read(ref state);
    internal (long Compared,long Written,int Runs) LastPayload {get{lock(gate)return file.LastPayload;}}
    internal override Guid Volume {get;}
    internal override Guid ContainerId {get;}
    internal override string Name {get;}
    internal override NativeDiskLayout? Disk {get;}
    string? diskDigest;
    internal override string? DiskSha256=>Volatile.Read(ref diskDigest);

    static void Need(bool ok)
    {
        if(!ok)throw new InvalidDataException("可写卷版本或内容核对失败。请保留底本和工作区，不要使用临时镜像。");
    }

    internal static bool Supports(long bytes)=>bytes is (192L<<20) or (512L<<20) or (1024L<<20) or (4096L<<20) or (16384L<<20) or (65536L<<20);

    internal static Seed Blank(Session session,CancellationToken cancel=default,Action<long,long>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        var c=session.Catalog;
        if(session.Device!=null || session.Failed || session.Mount!=null ||
            session.Active is not {} v || c?.Root.Inode==null || !Supports(c.Capacity) ||
            c.Root.Children.Count!=0 || c.Volume.Xid!=1 || session.ImageFileBytes!=c.Capacity ||
            session.Layout.Count!=1 || v.Partition.Start!=0 || v.Partition.Length!=c.Capacity ||
            v.Container.Latest.Xid!=1 || v.Selection.Volumes.Count!=1 || v.Selection.Checkpoint.Xid!=1 ||
            session.ImageCheck is not {} fingerprint || fingerprint.StoredBytes!=c.Capacity)
            throw new InvalidDataException("需要本程序新建且已完整核对的空白单卷镜像。");
        WorkspaceProjection.Healthy(c,1);
        var layout=ChunkLayout.For(checked((int)(c.Capacity>>20)));
        Guid box=v.Container.Uuid,id=c.Volume.Uuid;
        ulong created=c.Root.Inode.Created.Word;
        using var blank=ChunkVolume.Create(layout.MiB,box,id,c.Volume.Name,created,cancel);
        string digest=blank.View.Sha256(cancel,progress);
        Need(digest.Equals(fingerprint.StoredSha256,StringComparison.OrdinalIgnoreCase));
        return new(layout,box,id,c.Volume.Name,created,digest);
    }

    internal ChunkActiveImage(string path,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        CancellationToken cancel=default,NativeDiskLayout? disk=null,NativeVolumes.PreparationMeter? meter=null)
    {
        this.session=session;
        this.tree=tree;
        this.guard=guard;
        seed=Blank(session,cancel,meter?.Track(NativePreparationStep.RecheckingLayout));
        view=session.Active!;
        Name=Path.GetFileName(path);
        ContainerId=Guid.NewGuid();
        Volume=Guid.NewGuid();
        Need(new HashSet<Guid>{Guid.Empty,ContainerId,Volume,seed.Box,seed.Volume}.Count==5);
        if(disk!=null)
        {
            disk.Check();
            Need(disk.PartitionBytes==seed.Layout.Length &&
                new HashSet<Guid>{Guid.Empty,ContainerId,Volume,seed.Box,seed.Volume,disk.DiskId,disk.PartitionId}.Count==7);
            Disk=disk;
        }
        ChunkAdmission.Bind(seed.Layout,tree);
        var snapshot=Capture(false,cancel,meter);
        volume=ChunkVolume.Create(seed.Layout.MiB,ContainerId,Volume,seed.Label,seed.Created,cancel);
        try
        {
            file=FreshImageFile.StartChunks(path,volume,out current,cancel,disk,meter);
            state=new(1,0,file.Sha256);
            Stable(snapshot,cancel);
            // If the committed journal is already populated, it must have
            // its own verified checkpoint before the letter can be served.
            if(snapshot.Generation>0)Advance(snapshot,cancel);
            else accepted=snapshot;
        }
        catch
        {
            current?.Dispose();
            file?.Dispose();
            volume.Dispose();
            throw;
        }
    }

    void Stable(ChunkWorkspace snapshot,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var log=tree.CommittedLog;
        Need(!closed && !failed && !published && !tree.Failed && !log.Faulted &&
            !session.Failed && session.Catalog==tree.Catalog && session.Active==view &&
            session.Device==null && session.Mount==null &&
            (continuation==null?tree.Catalog.Root.Children.Count==0 && tree.Catalog.Volume.Xid==1:
                tree.Catalog.Volume.Xid==(ulong)continuation.Receipt.Xid) &&
            tree.Catalog.Volume.Uuid==seed.Volume && view.Container.Uuid==seed.Box &&
            session.ImageCheck is {} check && check.StoredBytes==seed.Layout.Length &&
            check.StoredSha256.Equals(seed.Sha256,StringComparison.OrdinalIgnoreCase) &&
            tree.Generation==snapshot.Generation && tree.StoredBytes==snapshot.Receipt.Bytes &&
            log.Owns(guard.Stream) && log.Fingerprint==snapshot.Receipt.Sha256 &&
            log.SourceIdentity==snapshot.Receipt.SourceId && guard.Stream.Length==tree.StoredBytes);
        tree.Catalog.Verify(true,cancel);
    }

    ChunkWorkspace Capture(bool fileFlush,CancellationToken cancel,NativeVolumes.PreparationMeter? meter=null)
    {
        if(continuation!=null)
        {
            var captured=ChunkWorkspace.CaptureHistory(continuation,session,tree,guard,accepted,cancel,fileFlush,meter);
            Stable(captured,cancel);
            return captured;
        }
        // An ordinary Flush can reuse the binding established by the full
        // initial scan. Both end-of-session captures re-read the whole seed.
        var snapshot=fileFlush && accepted is {} verified?
            ChunkWorkspace.CaptureVerified(seed.Layout,tree.Catalog,verified.Receipt.SourceId,
                tree,guard,verified,cancel,true):
            ChunkWorkspace.Capture(seed.Layout,session,tree,guard,accepted,cancel,fileFlush,meter);
        Stable(snapshot,cancel);
        return snapshot;
    }

    void Advance(ChunkWorkspace snapshot,CancellationToken cancel)
    {
        int xid=checked(state.Xid+1);
        Need(snapshot.Generation>state.Generation && volume.Xid==state.Xid);
        ulong now=checked((ulong)(DateTime.UtcNow-DateTime.UnixEpoch).Ticks*100);
        var next=volume.Next(Math.Max(now,volume.Modified),snapshot.Items,cancel:cancel);
        try
        {
            Need(next.Xid==xid && next.NextObjectId==snapshot.NextObjectId && next.Follows(volume.VersionToken));
            Stable(snapshot,cancel);
            current.Dispose();
            current=file.ReviseChunks(volume,next,cancel);
            Stable(snapshot,cancel);
            var updated=new Snapshot(xid,snapshot.Generation,null);
            volume.Dispose();
            volume=next;
            accepted=snapshot;
            Volatile.Write(ref state,updated);
        }
        catch{next.Dispose();throw;}
    }

    internal override void Flush(bool final)
    {
        lock(gate)
        {
            try
            {
                Need(!busy && !failed && !closed && !published && !drained);
                busy=true;
                var snapshot=Capture(!final,default);
                if(snapshot.Generation!=state.Generation)Advance(snapshot,default);
                else
                {
                    Need(accepted!.Receipt==snapshot.Receipt && snapshot.NextObjectId==volume.NextObjectId &&
                        state.Xid==volume.Xid);
                    if(!final)file.InspectChunks(volume,current);
                }
                if(final)
                {
                    Volatile.Write(ref state,state with {WholeDigest=file.FinishChunks(volume,current)});
                    if(Disk!=null)Volatile.Write(ref diskDigest,file.FinalDiskDigest());
                }
                Stable(snapshot,default);
                drained=final;
            }
            catch{failed=true;throw;}
            finally{busy=false;}
        }
    }

    // Only after the host has confirmed successful WinFsp shutdown.
    internal override void Commit()
    {
        lock(gate)
        {
            try
            {
                Need(!busy && !failed && !closed && drained && !published);
                busy=true;
                var snapshot=Capture(false,default);
                Need(snapshot.Receipt==accepted!.Receipt && snapshot.Generation==state.Generation &&
                    volume.Xid==state.Xid && state.Sha256==file.Sha256 &&
                    volume.Verify(current)==volume.Verification);
                Stable(snapshot,default);
                Need((Disk==null)==(DiskSha256==null));
                current.Dispose();
                file.CommitChunks(volume,state.Sha256);
                published=true;
            }
            catch{failed=true;throw;}
            finally{busy=false;}
        }
    }

    public override void Dispose()
    {
        lock(gate)
        {
            if(closed)return;
            closed=true;
            try{current.Dispose();}
            finally
            {
                try{file.Dispose();}
                finally{volume.Dispose();}
            }
        }
    }
}
