using Apfs.Mount;

namespace Apfs.Reader;

// Distinct startup verbs and status kinds keep checked preview, inspection,
// ordinary read-only images and editing from silently replacing one another.
internal static class LocalPreviewOpen
{
    internal const string Checked="local-preview-checked",Inspect="local-preview-inspect";
    internal static bool? Mode(string kind)=>kind switch{Checked=>true,Inspect=>false,_=>null};

    internal static string Checking=>MountRuntime.EnglishLabels?
        "Checking the local drive and preparing a read-only view…":"正在核对本机盘并准备只读预览…";
    internal static string Unverified=>MountRuntime.EnglishLabels?
        "No saved check. You may be viewing an earlier version.":"没有提供核对记录，看到的内容可能来自较早的版本。";

    internal static DriveRequest Request(string workspace,bool verified,char? letter)=>new()
    {
        Images=[workspace],PreviewWithCheck=verified,CheckSpace=true,Partition=1,Letter=letter
    };

    internal static void Validate(DriveRequest request)
    {
        if(request is not {PreviewWithCheck:not null,Images:[{Length:>0} file],LocalDrive:false,CheckSpace:true,
            Partition:1,Demo:false,Device:null,Volume:null,Checkpoint:null,Snapshot:null,AllowPartial:false,
            ResourceStreams:false,Workspace:null,CreateWorkspace:false,PartitionIndex:null,ExpectedIndex:null,
            ExpectedWorkspace:null,NativeTarget:null,NativeBaseSha256:null,Previous:null,NativeDisk:null,
            HistoryBytes:null,ExpectedContainer:null,ExpectedVolumeXid:null})
            throw new ArgumentException("A preview needs a single closed local drive.");
        _=LocalDrives.StarterPath(file);
    }

    internal static void CheckSource(DriveRequest request,Session session,string? expected,bool selecting)
    {
        if(request.PreviewWithCheck==null && !session.IsLocalPreview)return;
        Validate(request);
        if(!session.IsLocalPreview || session.LocalPreviewGeneration!=null || selecting || session.Device!=null || session.Failed ||
            !string.Equals(session.Location,request.Images[0],StringComparison.OrdinalIgnoreCase) ||
            session.LocalPreviewChecked!=request.PreviewWithCheck || session.LocalPreviewDigest!=expected)
            throw new InvalidDataException("The prepared view does not match this preview request.");
    }

    internal static bool Same(DriveStatus a,DriveStatus b)=>
        a.LocalPreviewChecked==null && b.LocalPreviewChecked==null ||
        a.LocalPreviewChecked==b.LocalPreviewChecked && Valid(a) && Valid(b) &&
        a.StartedUtc==b.StartedUtc && a.SourceName==b.SourceName && a.VolumeName==b.VolumeName &&
        a.Capacity==b.Capacity && a.Partition==b.Partition;

    internal static bool Valid(DriveStatus s)=>
        s is {LocalPreviewChecked:not null,LocalDrive:false,ReadOnly:true,WorkspaceName:null,
            WorkspaceSha256:null,WorkspaceGeneration:0,WorkspaceBytes:0,WorkspaceFreeBytes:null,
            RecoveredTailBytes:0,PublishedWorkspace:false,DeviceWorkspace:null,LocalItemCount:null,LocalCapacityBytes:null,
            ResourceStreams:false,Snapshot:null,Partition:1,VolumeXid:1,Checkpoint:1,NeedsAttention:false,
            SourceName:{Length:>0} file} && file.Length>".apfswork".Length &&
        file.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase) &&
        file==Path.GetFileName(file) && NativeVolumes.Ordinary(s) && s.VolumeId!=Guid.Empty &&
        s.ContainerId!=Guid.Empty && s.VolumeId!=s.ContainerId && (s.LocalPreviewChecked==true || !string.IsNullOrWhiteSpace(s.Warning)) &&
        NativeImages.SizesMiB.Any(mib=>s.Capacity==((long)mib<<20));
}
