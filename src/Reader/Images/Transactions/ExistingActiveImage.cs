using Apfs.Mount;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Reader;

// Adapter for the existing writable-host lifetime. Closing the dispatcher
// and publishing the staged image remain separate operations.
internal sealed class ExistingActiveImage:WritableImage
{
    readonly object gate=new();
    readonly Durable writer;
    readonly WorkspaceTree tree;
    Snapshot state;
    bool failed,closed,committed,busy;
    internal override Snapshot State=>Volatile.Read(ref state);
    internal override Guid Volume {get;}
    internal override Guid ContainerId {get;}
    internal override string Name {get;}
    internal override string? HistoryForPublication()=>null;
    internal string SourceSha256=>writer.Binding.StoredSha256;
    internal Transactions.ReopenDisk? SourceDisk=>writer.Binding.DiskReference;
    internal override NativeDiskLayout? Disk=>writer.Disk;
    internal override string? DiskSha256=>State.WholeDigest==null?null:writer.FinalDiskDigest;

    static void Need(bool ok)
    {
        if(!ok)throw new InvalidDataException("The existing APFS copy could not be confirmed.");
    }

    internal ExistingActiveImage(string destination,Session session,WorkspaceTree tree,
        WorkspaceFileGuard pin,CancellationToken cancel=default,NativeVolumes.PreparationMeter? meter=null,
        FreshImageFile.CopySource? prepared=null)
    {
        cancel.ThrowIfCancellationRequested();
        this.tree=tree;
        var catalog=tree.Catalog;
        Need(ReferenceEquals(session.Catalog,catalog) && !session.Failed && session.Device==null &&
            session.ImageCheck!=null && session.Active!=null && catalog.Volume.Xid is >0 and <int.MaxValue &&
            tree.ImageAttributes && tree.CommittedLog.Owns(pin.Stream) && !tree.Failed && tree.Generation==0);
        Volume=catalog.Volume.Uuid;
        ContainerId=session.Active!.Container.Uuid;
        Name=Path.GetFileName(destination);
        writer=new(session.Location,destination,cancel,session,meter,prepared);
        try
        {
            Need(writer.Binding.Identity==tree.CommittedLog.SourceIdentity);
            writer.Attach(tree,pin.Stream,cancel);
            state=new(checked((int)writer.Xid),0,null);
        }
        catch{writer.Dispose();throw;}
    }

    internal override void Flush(bool final)
    {
        lock(gate)
        {
            try
            {
                Need(!busy && !failed && !closed && !committed && state.WholeDigest==null &&
                    (state.Xid<int.MaxValue || state.Generation==tree.Generation));
                busy=true;
                writer.Flush(final);
                var next=new Snapshot(checked((int)writer.Xid),writer.Generation,writer.FinalDigest);
                Need(!failed && !closed && next.Generation==tree.Generation && next.Generation>=state.Generation &&
                    next.Xid>=state.Xid && (long)next.Xid-state.Xid<=next.Generation-state.Generation &&
                    final==(next.WholeDigest!=null) && (final && Disk!=null)==(writer.FinalDiskDigest!=null));
                Volatile.Write(ref state,next);
            }
            catch{failed=true;throw;}
            finally{busy=false;}
        }
    }

    internal override void Commit()
    {
        lock(gate)
        {
            try
            {
                Need(!busy && !failed && !closed && !committed && state.WholeDigest!=null &&
                    state.Sha256==writer.FinalDigest && (Disk==null)==(DiskSha256==null) &&
                    state.Generation==writer.Generation &&
                    (ulong)state.Xid==writer.Xid && tree.PublicationDrained(state.Generation));
                busy=true;
                _=writer.Commit();
                committed=true;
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
            writer.Dispose();
        }
    }
}
