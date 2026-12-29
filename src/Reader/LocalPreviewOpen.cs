using Apfs.Mount;

namespace Apfs.Reader;

// Distinct startup verbs and status kinds keep checked preview, inspection,
// earlier views, ordinary read-only images and editing from silently replacing one another.
internal static class LocalPreviewOpen
{
    internal const string Checked="local-preview-checked",Inspect="local-preview-inspect";
    internal const string Earlier="local-preview-earlier";
    internal static bool? Mode(string kind)=>kind switch{Checked or Earlier=>true,Inspect=>false,_=>null};
    internal static string Kind(DriveRequest request)=>request.PreviewGeneration!=null?
        Earlier:request.PreviewWithCheck==true?Checked:Inspect;

    internal static string EarlierNotice(long step)=>MountRuntime.EnglishLabels?
        $"Earlier step {step}. Later changes are not shown.":$"正在查看早期版本（第 {step} 步），不含之后的改动。";

    internal static string Checking=>MountRuntime.EnglishLabels?
        "Checking the local drive and preparing a read-only view…":"正在核对本机盘并准备只读预览…";
    internal static string Unverified=>MountRuntime.EnglishLabels?
        "No saved check. You may be viewing an earlier version.":"没有提供核对记录，看到的内容可能来自较早的版本。";

    internal static DriveRequest Request(string workspace,bool verified,char? letter,long? generation=null)=>new()
    {
        Images=[workspace],PreviewWithCheck=verified,PreviewGeneration=generation,CheckSpace=true,Partition=1,Letter=letter
    };

    internal static void Validate(DriveRequest request)
    {
        if(request is not {PreviewWithCheck:not null,Images:[{Length:>0} file],LocalDrive:false,CheckSpace:true,
            Partition:1,Demo:false,Device:null,Volume:null,Checkpoint:null,Snapshot:null,AllowPartial:false,
            ResourceStreams:false,Workspace:null,CreateWorkspace:false,PartitionIndex:null,ExpectedIndex:null,
            ExpectedWorkspace:null,NativeTarget:null,NativeBaseSha256:null,Previous:null,NativeDisk:null,
            HistoryBytes:null,ExpectedContainer:null,ExpectedVolumeXid:null})
            throw new ArgumentException("A preview needs a single closed local drive.");
        if(request.PreviewGeneration!=null && (request.PreviewGeneration<1 || request.PreviewWithCheck!=true))
            throw new ArgumentException("An earlier local preview requires a saved check and a positive step.");
        _=LocalDrives.StarterPath(file);
    }

    internal static void CheckSource(DriveRequest request,Session session,string? expected,bool selecting)
    {
        if(request.PreviewWithCheck==null && request.PreviewGeneration==null && !session.IsLocalPreview)return;
        Validate(request);
        if(!session.IsLocalPreview || selecting || session.Device!=null || session.Failed ||
            session.LocalPreviewGeneration!=request.PreviewGeneration ||
            !string.Equals(session.Location,request.Images[0],StringComparison.OrdinalIgnoreCase) ||
            session.LocalPreviewChecked!=request.PreviewWithCheck || session.LocalPreviewDigest!=expected)
            throw new InvalidDataException("The prepared view does not match this preview request.");
    }

    internal static bool Same(DriveStatus a,DriveStatus b)=>
        a.LocalPreviewChecked==null && b.LocalPreviewChecked==null &&
        a.LocalPreviewGeneration==null && b.LocalPreviewGeneration==null ||
        a.LocalPreviewChecked==b.LocalPreviewChecked && a.LocalPreviewGeneration==b.LocalPreviewGeneration &&
        Valid(a) && Valid(b) &&
        a.StartedUtc==b.StartedUtc && a.SourceName==b.SourceName && a.VolumeName==b.VolumeName &&
        a.Capacity==b.Capacity && a.Partition==b.Partition;

    internal static bool Valid(DriveStatus s)=>
        (s.SourceKind==Earlier?s.LocalPreviewGeneration is >0 && !string.IsNullOrWhiteSpace(s.Warning):
            s.LocalPreviewGeneration==null) &&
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
