using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader;

/// <summary>Both files are required. This digest describes only the initial empty workspace.</summary>
public sealed record CreatedLocalDrive(ImageResult Starter,string Workspace,string InitialWorkspaceSha256);

/// <summary>Advisory space on the host and on a newly opened local drive.</summary>
public sealed record LocalDriveSpace(long HostFreeBytes,long InitialFreeBytes)
{
    public bool CanCreate=>HostFreeBytes>=LocalDrives.MinimumFreeBytes;
}

/// <summary>
/// A small, immutable APFS starter and a separate growing journal. Keep the
/// pair together. Export a new standalone image to share the current contents.
/// </summary>
public static partial class LocalDrives
{
    internal const int StarterMiB=4;
    const int Header=4096;
    const string Extension=".apfswork";
    static readonly long starterBytes=(long)StarterMiB<<20;

    // At the creation boundary leave room for an empty file commit (two
    // pages), one framed 64 KiB write, and the final publication unit.
    // The live writer applies the same wide snapshot and NTFS reserve.
    internal static long FirstWriteRoom=>WorkspaceTree.SnapshotReserve(wide:true)+
        (3+WorkspaceData.LogPages(WorkspaceData.Page))*Header;

    /// <summary>Minimum available NTFS space for the pair and its first edit.</summary>
    public static long MinimumFreeBytes=>starterBytes+Header+FirstWriteRoom;

    internal static void RequireFirstWrite(long available,bool needsHeader)=>
        FreshImageFile.RequireRoom(available,FirstWriteRoom-FreshImageFile.ReserveBytes+(needsHeader?Header:0));

    /// <summary>Derive the companion name without opening or searching for a file.</summary>
    public static string StarterPath(string workspace)
    {
        WorkspaceFileGuard.CheckPath(workspace);
        string path=workspace[..^Extension.Length]+".starter.apfs";
        WorkspaceFileGuard.CheckImagePath(path);
        return path;
    }

    /// <summary>Check both names and query the selected NTFS folder without creating a file.
    /// An estimate never authorizes a later write. Space may change at any time.</summary>
    public static LocalDriveSpace CheckSpace(string workspace)=>
        EstimateSpace(WorkspaceFileGuard.InspectLocalPair(workspace));

    internal static LocalDriveSpace EstimateSpace(long available)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(available);
        if(available<MinimumFreeBytes)return new(available,0);
        // Match the initial volume query before any names or writes. Leave
        // the starter, journal header, snapshot and publication unit out.
        long room=available-starterBytes-Header-WorkspaceTree.SnapshotReserve(wide:true)-Header;
        return new(available,Math.Min(CapacityBytes,WorkspaceTree.JournalPayload(room)));
    }

    /// <summary>Check two unused local names without creating test files.</summary>
    public static void Preview(string workspace)
    {
        var space=CheckSpace(workspace);
        FreshImageFile.RequireRoom(space.HostFreeBytes,MinimumFreeBytes-FreshImageFile.ReserveBytes);
    }

    /// <summary>
    /// Create two new files. Publish the workspace last, after rereading
    /// the complete starter and journal. Failure may leave a verified empty
    /// starter or a partial file. Never remove or replace an existing name.
    /// </summary>
    public static CreatedLocalDrive Create(string workspace,string label="APFS",
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        Preview(workspace);
        string path=StarterPath(workspace);
        var starter=NativeImages.Create(path,StarterMiB,label,cancel,progress);
        cancel.ThrowIfCancellationRequested();
        using var session=Session.Image(path,cancel);
        var view=session.Inspect(session.Layout.Single(),cancel:cancel,progress:progress);
        var tree=session.Read(view.Selection.Volumes.Single(),cancel:cancel,progress:progress);
        session.CheckSpace(cancel,progress);
        string identity=session.WorkspaceIdentity(cancel,progress);
        void Check()
        {
            cancel.ThrowIfCancellationRequested();
            if(session.Active!=view || session.Catalog!=tree || session.Failed ||
                view.Container.Uuid!=starter.ContainerId || tree.Volume.Uuid!=starter.VolumeId ||
                tree.Volume.Name!=starter.Label || tree.Volume.Xid!=1 || tree.Root.Children.Count!=0 ||
                tree.Capacity!=starterBytes || !starter.Sha256.Equals(session.ImageCheck?.StoredSha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The starter image changed while preparing the drive.");
            FreshWorkspace.Healthy(tree);
        }
        Check();
        void Confirm()
        {
            Check();
            if(session.WorkspaceIdentity(cancel)!=identity)
                throw new InvalidDataException("The starter no longer matches the workspace.");
            Check();
        }
        string digest=WorkspaceFileGuard.PublishEmptyJournal(workspace,identity,Confirm,cancel,progress);
        return new(starter,workspace,digest);
    }
}

internal sealed partial class WorkspaceFileGuard
{
    internal static string PublishEmptyJournal(string path,string identity,Action confirmStarter,
        CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        const int bytes=4096;
        using var stage=new WorkspaceFileGuard(path,true,bytes,recovery:true);
        LocalDrives.RequireFirstWrite(stage.AvailableBytes(),needsHeader:true);
        using var log=new WorkspaceLog(stage.Stream,identity,true,cancel);
        log.StartFingerprint(cancel);
        if(log.Fingerprint is not {} expected || log.Generation!=0 || log.FileBytes!=bytes ||
            log.Metadata!=null || log.RecoveredTailBytes!=0)
            throw new InvalidDataException("The new workspace is incomplete.");
        progress?.Report(new("Checking the new workspace",bytes,bytes));
        confirmStarter();
        var receipt=WorkspaceReceipt.Capture(log,stage.Stream,identity,expected,cancel);
        if(receipt.Generation!=0 || receipt.Bytes!=bytes)
            throw new InvalidDataException("Unexpected initial workspace revision.");
        LocalDrives.RequireFirstWrite(stage.AvailableBytes(),needsHeader:false);
        stage.RenameStage(cancel);
        return receipt.Sha256;
    }
}
