using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader;

internal abstract class WritableImage:IDisposable
{
    internal sealed record Snapshot(int Xid,long Generation,string? WholeDigest)
    {
        internal string Sha256=>WholeDigest??throw new InvalidOperationException("尚未完成整卷校验。");
    }
    internal abstract Snapshot State {get;}
    internal abstract Guid Volume {get;}
    internal abstract Guid ContainerId {get;}
    internal abstract string Name {get;}
    internal virtual NativeDiskLayout? Disk=>null;
    internal virtual string? DiskSha256=>null;
    internal abstract string? HistoryForPublication();
    internal abstract void Flush(bool final);
    internal abstract void Commit();
    public abstract void Dispose();
}

// Each callback runs inside the workspace dispatcher lock. Until both the
// final barrier and a successful WinFsp shutdown, the only output is an
// exclusive, randomly named stage. Never use a mounted path for readback.
internal sealed partial class ActiveImage:WritableImage
{
    readonly object gate=new();
    readonly FreshImageFile file;
    readonly WorkspaceWriter writer;
    readonly VolumeOrigin origin;
    readonly WorkspaceTree tree;
    ISource current;
    bool failed,drained,published,closed;

    Snapshot state;
    internal override Snapshot State=>Volatile.Read(ref state);
    internal override Guid Volume=>origin.Volume;
    internal override Guid ContainerId=>origin.Container;
    internal override string Name {get;}
    internal override NativeDiskLayout? Disk {get;}
    string? diskDigest;
    internal override string? DiskSha256=>Volatile.Read(ref diskDigest);

    static void Need(bool value)
    {
        if(!value)throw new InvalidDataException("写入核对失败，请保留来源镜像和工作区。请勿使用临时镜像。");
    }

    internal static VolumeOrigin Blank(Session session)
    {
        var c=session.Catalog;
        if(session.Device!=null || session.Active is not {} v || c?.Root.Inode==null ||
            c.Capacity is not (4194304 or 16777216 or 67108864 or 134217728) ||
            c.Root.Children.Count!=0 || c.Volume.Xid!=1 || session.ImageFileBytes!=c.Capacity)
            throw new InvalidDataException("连续写入需要本程序新建的 4、16、64 或 128 MiB 空白单卷镜像。");
        int mib=checked((int)(c.Capacity>>20));
        Guid box=v.Container.Uuid,id=c.Volume.Uuid;
        ulong created=c.Root.Inode.Created.Word;
        var blank=mib>16?VolumeOrigin.ForLarge(mib,box,id,c.Volume.Name,created):
            VolumeOrigin.Checked(new(mib,box,id,c.Volume.Name,created));
        Need(session.ImageCheck?.StoredSha256.Equals(VolumeTransaction.BlankSha256(blank),
            StringComparison.OrdinalIgnoreCase)==true);
        return blank;
    }

    internal ActiveImage(string path,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        CancellationToken cancel=default,NativeDiskLayout? disk=null)
    {
        cancel.ThrowIfCancellationRequested();
        this.tree=tree;
        var seed=Blank(session);
        if(disk!=null)
        {
            disk.Check();
            Need(disk.PartitionBytes==((long)seed.MiB<<20) && disk.DiskId!=seed.Container &&
                disk.DiskId!=seed.Volume && disk.PartitionId!=seed.Volume && disk.PartitionId!=seed.Container);
            Disk=disk;
        }
        tree.Bind(new BlankVolumeAdmission(VolumeTransaction.PayloadPages(seed.MiB)));
        origin=seed with {Container=Guid.NewGuid(),Volume=Guid.NewGuid()};
        if(disk!=null)Need(disk.DiskId!=origin.Container && disk.DiskId!=origin.Volume &&
            disk.PartitionId!=origin.Container && disk.PartitionId!=origin.Volume);
        Name=Path.GetFileName(path);
        writer=new(seed,session,tree,guard,origin,cancel);
        var sha=VolumeTransaction.BlankSha256(origin);
        using var blank=new FreshImage(origin.MiB,origin.Container,origin.Volume,origin.Label,origin.Created,[],
            static (_,_,_)=>throw new InvalidDataException("空白镜像不能包含文件。"));
        file=disk==null?FreshImageFile.CreateRevisable(path,blank.Length):FreshImageFile.CreatePartition(path,disk);
        try
        {
            byte[] block=new byte[1<<20];
            while(file.Written<blank.Length)
            {
                cancel.ThrowIfCancellationRequested();
                blank.Read(file.Written,block);
                file.Append(block);
            }
            current=file.Seal(cancel);
            state=new(1,0,sha);
            Check(state,cancel);
            // If an existing log was explicitly resumed, do not expose a
            // writable letter until it also has a verified native checkpoint.
            if(tree.Generation!=0)Synchronize(false,cancel);
        }
        catch
        {
            current?.Dispose();
            file.Dispose();
            throw;
        }
    }

    void Check(Snapshot expected,CancellationToken cancel)
    {
        Need(file.Sha256==expected.Sha256);
        CheckRevision(current,origin,expected.Xid,expected.Sha256,cancel);
    }

    // Re-read through the owning stage's read-only view. A continuation
    // additionally requires every byte to match the generated in-memory state.
    internal static void CheckRevision(ISource current,VolumeOrigin origin,int xid,string sha256,
        CancellationToken cancel,ReadOnlySpan<byte> exact=default)
    {
        Need(current.Length==((long)origin.MiB<<20) && (exact.IsEmpty || exact.Length==current.Length));
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[1<<20];
        try
        {
            for(long at=0;at<current.Length;at+=buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                current.Read(at,buffer);
                if(!exact.IsEmpty)Need(exact.Slice(checked((int)at),buffer.Length).SequenceEqual(buffer));
                digest.AppendData(buffer);
            }
            Need(Convert.ToHexString(digest.GetHashAndReset())==sha256);
        }
        finally{Array.Clear(buffer);}
        var box=new Container(current,cancel);
        Need(box.Uuid==origin.Container && box.Capacity==current.Length &&
            box.Latest.Xid==(ulong)xid && box.Checkpoints.Count==Math.Min(3,xid));
        int generation=xid;
        foreach(var cp in box.Checkpoints)
        {
            cancel.ThrowIfCancellationRequested();
            Need(cp.Xid==(ulong)generation--);
            var view=box.Inspect(cp,cancel);
            var c=view.Read(view.Volumes.Single(),cancel);
            Need(WorkspaceProjection.Matches(origin,box,c) && c.Volume.Xid==cp.Xid &&
                c.Historical==(cp.Xid!=box.Latest.Xid) && !c.Partial &&
                view.CheckSpace(c,cancel) is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0});
            if(!c.Historical)WorkspaceProjection.Healthy(c,cp.Xid);
            c.Verify(true,cancel);
        }
    }

    internal static ImageBatch[] OrderedBatches(VolumeTransaction next)
    {
        var batches=next.Plan();
        Need(batches.Count==7 && batches.Select((b,i)=>b.Generation==next.Generation &&
            b.Stage==(PublicationStage)(i+1)).All(x=>x));
        return batches.Select(b=>new ImageBatch(b.Pages
            .Select(p=>new ImagePage(p.Block,p.BeforeSha256,p.After)).ToArray())).ToArray();
    }

    internal override void Flush(bool final)=>Synchronize(final,default);

    void Synchronize(bool final,CancellationToken cancel)
    {
        lock(gate)
        {
            try
            {
                Need(!failed && !closed && !published && !drained);
                var next=writer.Prepare(cancel,fileFlush:!final);
                if(next!=null)
                {
                    Need(next.PreviousSha256==state.Sha256 && next.Generation==checked(state.Xid+1) &&
                        next.Origin==origin && next.ExpectedSize==current.Length);
                    var ordered=OrderedBatches(next);
                    var updated=new Snapshot(next.Generation,tree.Generation,next.FinalSha256);
                    current.Dispose();
                    current=file.Revise(state.Sha256,updated.Sha256,ordered,cancel);
                    Check(updated,cancel);
                    writer.Accept(next,file.Sha256);
                    Need(writer.Generation==updated.Generation);
                    Volatile.Write(ref state,updated);
                }
                else Check(state,cancel);
                Need(writer.Generation==state.Generation && state.Generation==tree.Generation &&
                    !tree.Failed && !tree.Catalog.Faulted);
                if(final && Disk!=null)Volatile.Write(ref diskDigest,file.FinalDiskDigest(cancel));
                drained=final;
            }
            catch{failed=true;throw;}
        }
    }

    // The owner calls this only after a successful drain AND host shutdown,
    // while the source session, log and directory handles remain pinned.
    internal override void Commit()
    {
        lock(gate)
        {
            try
            {
                Need(!failed && !closed && drained && !published && writer.Prepare()==null &&
                    writer.Generation==state.Generation && tree.Generation==state.Generation);
                Check(state,default);
                if(Disk!=null)Need(DiskSha256!=null);
                continuation?.Verify(default);
                current.Dispose();
                file.Commit();
                published=true;
            }
            catch{failed=true;throw;}
        }
    }

    public override void Dispose()
    {
        lock(gate)
        {
            if(closed)return;
            closed=true;
            try{current.Dispose();}finally{file.Dispose();}
        }
    }
}
