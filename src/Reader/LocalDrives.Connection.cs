using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader;

public static partial class LocalDrives
{
    /// <summary>Logical budget for all files, folders and name charges combined.</summary>
    public const long CapacityBytes=(long)WorkspaceData.WideBlocks*WorkspaceData.Page;
    internal const long EarlierCapacityBytes=(long)WorkspaceData.MaxBlocks*WorkspaceData.Page;
    public const int MaxEntries=BlankVolumeAdmission.StandaloneItems;
    public const long MaxFileBytes=CapacityBytes-BlankVolumeAdmission.Page;

    /// <summary>
    /// Select an existing pair for DriveController.ReopenImageWorkspaceAsync.
    /// Pass the initial workspace digest or the last clean disconnect check.
    /// No drive is connected, and no file is opened, by this method.
    /// </summary>
    public static DriveRequest Connection(string workspace,char? letter=null)=>new()
    {
        Images=[StarterPath(workspace)],Workspace=workspace,Partition=1,Letter=letter,CheckSpace=true,LocalDrive=true
    };

    internal static void Validate(DriveRequest request)
    {
        if(request is not {LocalDrive:true,Images:[string starter],Workspace:string workspace,CheckSpace:true,
            Partition:1,Demo:false,Device:null,Volume:null,Checkpoint:null,Snapshot:null,AllowPartial:false,
            ResourceStreams:false,CreateWorkspace:false,PartitionIndex:null,ExpectedIndex:null,ExpectedWorkspace:null,
            NativeTarget:null,NativeBaseSha256:null,Previous:null,NativeDisk:null,HistoryBytes:null,
            ExpectedContainer:null,ExpectedVolumeXid:null} ||
            !StarterPath(workspace).Equals(starter,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select one local workspace with its matching starter.");
    }

    internal static void CheckOpening(DriveRequest request,string? expected)
    {
        if(request.PreviewWithCheck is bool verified)
        {
            LocalPreviewOpen.Validate(request);
            if(verified!=(expected!=null))throw new ArgumentException("Select the matching preview mode and check.");
            return;
        }
        if(!request.LocalDrive)return;
        Validate(request);
        if(expected==null)throw new ArgumentException("Choose the latest saved check for this local drive.");
    }

    // Only the worker owns the source and journal. Confirm the exact
    // canonical empty image before admitting the replayed namespace. No
    // writable APFS target is created while Windows applications edit it.
    internal static void Bind(DriveRequest request,Session session,WorkspaceTree tree,string? opening,
        CancellationToken cancel)
    {
        CheckOpening(request,opening);
        if(opening==null || tree.CommittedLog.Fingerprint!=opening)
            throw new InvalidDataException("The workspace check does not match this drive.");
        CheckPair(request,session,tree,cancel);
    }

    // A copy can be inspected without claiming continuity. It never
    // authorizes the worker to serve the workspace or to append to it.
    internal static void CheckForExport(string workspace,Session session,WorkspaceTree tree,CancellationToken cancel)=>
        CheckPair(Connection(workspace),session,tree,cancel);

    static void CheckPair(DriveRequest request,Session session,WorkspaceTree tree,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var log=tree.CommittedLog;
        var catalog=tree.Catalog;
        if(!request.LocalDrive || tree.Failed ||
            log.RecoveredTailBytes!=0 || session.Failed || session.Device!=null ||
            session.Mount!=null || session.Catalog!=catalog || session.Layout.Count!=1 ||
            session.Active is not {} view || view.Partition.Start!=0 || view.Partition.Length!=starterBytes ||
            view.Container.Latest.Xid!=1 || view.Selection.Checkpoint.Xid!=1 || view.Selection.Volumes.Count!=1 ||
            catalog.Capacity!=starterBytes || catalog.Root.Children.Count!=0 ||
            !session.Location.Equals(request.Images[0],StringComparison.OrdinalIgnoreCase) ||
            session.WorkspaceIdentity(cancel)!=log.SourceIdentity)
            throw new InvalidDataException("This workspace and starter do not form a clean local drive.");
        FreshWorkspace.Healthy(catalog);
        FreshWorkspace.VerifyFormat(catalog,StarterMiB,view.Container.Uuid,session.ImageCheck!.StoredSha256,cancel);
        cancel.ThrowIfCancellationRequested();
        tree.Bind(new BlankVolumeAdmission((int)(CapacityBytes/BlankVolumeAdmission.Page),standalone:true));
    }

    internal static bool Valid(DriveStatus status)
    {
        if(status.LocalCapacityBytes is long limit &&
            (!status.LocalDrive || limit is not (CapacityBytes or EarlierCapacityBytes) || status.WorkspaceFreeBytes>limit))
            return false;
        if(status.LocalPreviewChecked!=null || status.LocalPreviewGeneration!=null)return LocalPreviewOpen.Valid(status);
        if(!status.LocalDrive)return true;
        if(!NativeVolumes.Ordinary(status) || status is not {SourceKind:"image",WorkspaceName:string name,
            ReadOnly:false,DeviceWorkspace:null,PublishedWorkspace:false,ResourceStreams:false,Snapshot:null,
            Partition:1,VolumeXid:1,Checkpoint:1,NeedsAttention:false,RecoveredTailBytes:0,
            WorkspaceGeneration:>=0,WorkspaceBytes:>=4096,WorkspaceFreeBytes:>=0 and <=CapacityBytes} ||
            status.ContainerId==Guid.Empty || status.VolumeId==Guid.Empty || status.ContainerId==status.VolumeId ||
            status.Capacity!=starterBytes || status.WorkspaceBytes%4096!=0 ||
            (status.WorkspaceGeneration==0?status.WorkspaceBytes!=4096:
                status.WorkspaceGeneration>(status.WorkspaceBytes-4096)/8192))
            return false;
        return name.Length>Extension.Length && name.EndsWith(Extension,StringComparison.OrdinalIgnoreCase) &&
            name==Path.GetFileName(name) && status.SourceName==name[..^Extension.Length]+".starter.apfs";
    }

    internal static bool Ready(DriveRequest request,DriveStatus status)=>request.LocalDrive==status.LocalDrive &&
        request.PreviewWithCheck==status.LocalPreviewChecked &&
        request.PreviewGeneration==status.LocalPreviewGeneration &&
        (request.PreviewWithCheck==null || LocalPreviewOpen.Valid(status) &&
            status.SourceName==Path.GetFileName(request.Images[0])) &&
        (!request.LocalDrive || Valid(status) && status.SourceName==Path.GetFileName(request.Images[0]));

    // An ordinary handoff accepts later commits. A fitted local handoff
    // must export exactly the revision used for destination preflight.
    internal static bool SameRevision(DriveStatus offered,DriveStatus current)=>
        offered.LocalDrive==current.LocalDrive && (!offered.LocalDrive ||
        offered.WorkspaceGeneration==current.WorkspaceGeneration && offered.WorkspaceBytes==current.WorkspaceBytes);

    internal static long Remaining(WorkspaceTree tree)
    {
        long free=tree.ReportedFreeBytes;
        return tree.AdmissionSpace is {} quota?Math.Min(free,quota.RemainingBytes):free;
    }
}
