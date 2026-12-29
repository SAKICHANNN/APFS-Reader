using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader.Transactions;

// Require an independent digest binding, never the candidate alone. This can
// be the original publication receipt or, only for a fresh offline export,
// a checked workspace receipt covering the log's complete source identity.
// Bytes is the APFS length. Sha256 always refers to the complete input file.
internal sealed record ReopenReceipt(long Bytes,Guid ContainerId,Guid VolumeId,string Label,int Xid,string Sha256,
    ReopenDisk? Disk=null);

// A read-only lease for copying the latest visible tree to a separate volume.
// Keep this lease alive through the last provider read, then Verify again
// before accepting the copy. Never resume the source allocation history.
internal sealed partial class ReopenSource:IDisposable
{
    readonly ImageSource file;
    readonly ISource volumeData;
    readonly ReopenReceipt proof;
    readonly bool reviewOnly;
    readonly SpaceReview review;
    readonly ChunkItem[] entries;
    readonly ulong publicationTime;
    bool disposed;
    internal Selection Selection {get;}
    internal Catalog Catalog {get;}

    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS reopen: "+why);
    }

    // An authenticated history can describe the next revision in memory.
    // That does not make it a source for an editable workspace or a new file.
    // Keep this decision independent of the sizes offered by the application.
    internal void RequireEditableCopy()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        Need(!reviewOnly,"review-only history cannot start an editable copy");
    }

    internal static ReopenSource Open(string path,ReopenReceipt expected,CancellationToken cancel=default)=>
        OpenVerified(path,expected,false,cancel);

    // Offline history review admits flat multi-chunk images only. It does
    // not grant admission to native drive creation, import or publication.
    internal static ReopenSource ReviewHistory(string path,ReopenReceipt expected,CancellationToken cancel=default)=>
        OpenVerified(path,expected,true,cancel);

    static ReopenSource OpenVerified(string path,ReopenReceipt expected,bool review,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(expected);
        Need(expected.ContainerId!=Guid.Empty && expected.VolumeId!=Guid.Empty &&
            expected.ContainerId!=expected.VolumeId && !string.IsNullOrWhiteSpace(expected.Label) &&
            expected.Xid>=2 && expected.Sha256 is {Length:64} && expected.Sha256.All(char.IsAsciiHexDigit) &&
            (review?expected.Disk==null && ChunkVolume.SupportsHistory(expected.Bytes):
                expected.Bytes is (4L<<20) or (16L<<20) or (64L<<20) or (128L<<20) ||
                ChunkActiveImage.Supports(expected.Bytes)),"missing or unsupported publication receipt");
        // Validate the literal path before any filesystem access. ImageSource
        // pins each parent and opens one local, single-link, read-only handle
        // which denies writes and deletion. Never probe a device or a bundle.
        if(expected.Disk is {} disk)
        {
            WorkspaceFileGuard.CheckDiskPath(path);
            Need(disk.Matches(expected),"wrong disk receipt");
        }
        else WorkspaceFileGuard.CheckImagePath(path);
        Need(OperatingSystem.IsWindows() && new DriveInfo(path[..3]).DriveType==DriveType.Fixed,"not a local fixed drive");
        var source=new ImageSource(path,cancel);
        try{return new(source,expected,cancel,review);}
        catch{source.Dispose();throw;}
    }

    // The external digest binds ALL bytes, including both UUIDs, volume
    // geometry and the latest XID. Do not interpret any filesystem structures
    // before that comparison. The ordinary receipt path then enforces the
    // same exact layout, metadata, time and visible-content restrictions.
    internal static NativeResumePlan InspectPrevious(string path,string expected,CancellationToken cancel)
    {
        WorkspaceFileGuard.CheckImagePath(path);
        Need(OperatingSystem.IsWindows() && new DriveInfo(path[..3]).DriveType==DriveType.Fixed,
            "not a local fixed drive");
        using var verified=InspectPinned(path,expected,cancel);
        return verified.Plan(path);
    }

    NativeResumePlan Plan(string path)
    {
        int files=entries.Count(row=>row.Read!=null);
        long bytes=entries.Sum(row=>row.Length);
        long pages=entries.Sum(row=>1+checked(row.Length+4095)/4096);
        long remaining=checked(NativeVolumes.CapacityBytes((int)(proof.Bytes>>20))-pages*4096);
        Need(remaining>=0,"visible content exceeds writable space");
        return new(new(path,proof),files,entries.Length-files,bytes,remaining);
    }

    static ReopenSource InspectPinned(string path,string expected,CancellationToken cancel)
    {
        var source=new ImageSource(path,cancel);
        try{return new(source,ReadReceipt(source,expected,cancel),cancel);}
        catch{source.Dispose();throw;}
    }

    static ReopenReceipt ReadReceipt(ImageSource file,string expected,CancellationToken cancel)
    {
        if(!NativeVolumes.SizesMiB.Any(size=>file.Length==((long)size<<20)) || !file.SameFile ||
            expected is not {Length:64} || !expected.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("请选择受支持的可写卷成品，并提供卸载时保存的摘要。");
        CheckFile(file,expected,cancel);
        return ReadVolume(file,expected,cancel);
    }

    static ReopenReceipt ReadVolume(ISource file,string expected,CancellationToken cancel)
    {
        var box=new Container(file,cancel);
        if(box.Latest.Xid is <2 or >int.MaxValue ||
            box.Inspect(box.Latest,cancel).Volumes is not [var volume])
            throw new InvalidDataException("需要本程序已提交改动的单卷镜像。");
        return new ReopenReceipt(file.Length,box.Uuid,volume.Uuid,volume.Name,
            checked((int)box.Latest.Xid),expected.ToUpperInvariant());
    }

    void Digest(CancellationToken cancel)
    {
        if(proof.Disk is {} disk){CheckDisk(disk,cancel);return;}
        Need(file.Length==proof.Bytes && file.SameFile,"image size or identity changed");
        var observed=ImageVerification.Run(file,cancel,null);
        Need(observed.StoredBytes==proof.Bytes &&
            observed.StoredSha256.Equals(proof.Sha256,StringComparison.OrdinalIgnoreCase),"wrong image SHA-256");
    }

    // Pure preflight for a live Windows drive. Do not scan a potentially
    // large file while holding the detach handshake. Save() opens both inputs
    // again and performs the complete hash, tree and layout checks.
    internal static bool PublicationProfile(Session session)
    {
        if(session.Device!=null || session.Failed || session.Active is not {} view ||
            session.Catalog is not {} catalog || session.ImageCheck is not {} digest ||
            session.Layout is not [{Start:0,SectorSize:0} part] || view.Partition!=part ||
            session.ImageFileBytes!=part.Length || part.Length!=digest.StoredBytes ||
            !NativeVolumes.SizesMiB.Any(size=>((long)size<<20)==part.Length) ||
            catalog.Historical || catalog.Snapshot!=null || !catalog.Log.IsEmpty || catalog.Faulted ||
            catalog.Partial || catalog.NeedsAttention || catalog.Allocations.Shared!=0 ||
            catalog.Stats is not {Unavailable:0,MultiNameFiles:0,AdditionalNames:0,LocatedBranches:0} ||
            catalog.DetachedSummary is not {Considered:0,BudgetExceeded:false})return false;
        var box=view.Container;
        ulong xid=box.Latest.Xid;
        return xid is >=2 and <=int.MaxValue && box.BlockSize==4096 && box.Capacity==part.Length &&
            box.Log.IsEmpty && Sequential(box,(int)xid) && CurrentVolume(view.Selection,xid) &&
            ReferenceEquals(view.Selection.Volumes[0],catalog.Volume);
    }

    static bool Sequential(Container box,int xid)
    {
        if(box.Checkpoints.Count!=Math.Min(xid,3))return false;
        for(int age=0;age<box.Checkpoints.Count;age++)
        {
            var cp=box.Checkpoints[age];
            if(cp.Xid!=(ulong)(xid-age) || cp.VolumeIds is not [1026])return false;
        }
        return true;
    }

    static bool CurrentVolume(Selection selection,ulong xid)=>
        !selection.Historical && selection.Checkpoint.Xid==xid && selection.Log.IsEmpty &&
        selection.Volumes is [{Id:1026,RootId:1027,Flags:1,Incompatible:8,Role:0,Unsupported:null,Snapshots:0,
            QuotaBlocks:0,ReservedBlocks:0,SnapshotTreeType:0x40000002,ExtentTreeType:0x40000002} v] &&
        v.GroupId==Guid.Empty && v.Xid==xid;

    ReopenSource(ImageSource file,ReopenReceipt proof,CancellationToken cancel,bool reviewOnly=false)
    {
        this.reviewOnly=reviewOnly;
        this.file=file;
        this.proof=proof;
        volumeData=proof.Disk is {} d?new Slice(file,d.Layout.PartitionStart,proof.Bytes):file;
        Digest(cancel);
        Need(DiskLayout.Read(volumeData) is [{Start:0,SectorSize:0} part] && part.Length==proof.Bytes,
            "expected a single APFS container");
        var box=new Container(volumeData,cancel);
        Need(box.Log.IsEmpty && box.BlockSize==4096 && box.Capacity==proof.Bytes && box.Uuid==proof.ContainerId &&
            Sequential(box,proof.Xid),"unexpected container or retained history");
        // Deliberately select Latest. The recovery reader's fallback to an
        // older usable volume is inappropriate for a new editable copy.
        Selection=box.Inspect(box.Latest,cancel);
        if(!CurrentVolume(Selection,(ulong)proof.Xid) || Selection.Volumes is not [var v] ||
            v.Uuid!=proof.VolumeId || v.Name!=proof.Label)
            throw new InvalidDataException("APFS reopen: expected a current, unencrypted native publication.");
        Catalog=Selection.Read(v,cancel);
        review=Selection.CheckSpace(Catalog,cancel);
        Healthy();
        entries=reviewOnly?ReopenEntries.ExtractHistory(Selection,Catalog,cancel):
            ReopenEntries.Extract(Selection,Catalog,cancel);
        publicationTime=InspectLayout(cancel);
        Catalog.Verify(true,cancel);
        cancel.ThrowIfCancellationRequested();
    }

    void Healthy()
    {
        WorkspaceProjection.Healthy(Catalog,(ulong)proof.Xid);
        Need(ReferenceEquals(Catalog.SpaceReview,review) && Catalog.Log.IsEmpty && Catalog.Allocations.Shared==0 &&
            Catalog.Stats is {Unavailable:0,MultiNameFiles:0,AdditionalNames:0,LocatedBranches:0} &&
            Catalog.DetachedSummary is {Considered:0,BudgetExceeded:false},"ambiguous files or changed allocation check");
    }

    internal void Verify(CancellationToken cancel=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        try
        {
            Catalog.Verify(true,cancel);
            Healthy();
            Digest(cancel);
            Catalog.Verify(true,cancel);
            Healthy();
            cancel.ThrowIfCancellationRequested();
        }
        catch{Dispose();throw;}
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        try{Catalog.Invalidate(new ObjectDisposedException(nameof(ReopenSource)));}
        finally{file.Dispose();}
    }
}
