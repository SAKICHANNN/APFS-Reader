using Apfs.Mount;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

/// <summary>
/// Bind an ordinary image workspace to a full-file digest retained from
/// an earlier clean disconnect. Never infer this value from the file that
/// is being opened. Device and native-drive startup have separate proofs.
/// </summary>
internal static class ImageWorkspaceOpen
{
    internal const string Kind="reopen-image-workspace";
    // An older worker has a smaller budget and cannot replay wide
    // manifests. Never negotiate the new drive through its startup verb.
    const string LocalKind="open-local-drive-v2";

    internal static string Normalize(DriveRequest request,string digest)
    {
        if(request.PreviewWithCheck==true)
        {
            LocalPreviewOpen.Validate(request);
            return NormalizeDigest(digest);
        }
        if(request is not {Demo:false,Images:[_],Workspace:not null,CreateWorkspace:false,
            Device:null,Snapshot:null,AllowPartial:false,ResourceStreams:false,PartitionIndex:null,
            ExpectedIndex:null,ExpectedWorkspace:null,NativeTarget:null,NativeBaseSha256:null,
            Previous:null,NativeDisk:null,HistoryBytes:null})
            throw new ArgumentException("Select a single image and an existing workspace.");
        return NormalizeDigest(digest);
    }

    internal static string NormalizeDigest(string digest)
    {
        if(digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit) || digest.All(c=>c=='0'))
            throw new ArgumentException("Select a valid saved workspace check.");
        return digest.ToUpperInvariant();
    }

    internal static Message Begin(Guid nonce,DriveRequest request,bool choose,string? expected)
    {
        LocalDrives.CheckOpening(request,expected);
        if(request.PreviewWithCheck!=null)
        {
            if(choose)throw new ArgumentException("A local preview has exactly one volume.");
            return new(LocalPreviewOpen.Kind(request),nonce,Request:request,
                Text:expected==null?null:Normalize(request,expected));
        }
        if(expected==null)return new(choose?"open-current":"start",nonce,Request:request);
        if(choose)throw new ArgumentException("An editable workspace cannot open in read-only mode.");
        return new(request.LocalDrive?LocalKind:Kind,nonce,Request:request,Text:Normalize(request,expected));
    }

    // The distinct startup verb forces an older host to refuse the request.
    // An ordinary start must not silently discard an unexpected digest.
    internal static DriveRequest Parse(Message hello,Guid nonce,out string? expected)
    {
        if(hello.Kind is not ("start" or "open-current" or Kind or LocalKind or
            LocalPreviewOpen.Checked or LocalPreviewOpen.Inspect or LocalPreviewOpen.Earlier) ||
            hello.Id!=nonce || hello.Request==null ||
            hello.Offer!=null || hello.Selected!=null || hello.Key!=null || hello.Status!=null ||
            (hello.Kind is Kind or LocalKind or LocalPreviewOpen.Checked or LocalPreviewOpen.Earlier)!=(hello.Text!=null) ||
            (hello.Kind==LocalPreviewOpen.Earlier)!=(hello.Request.PreviewGeneration!=null) ||
            (hello.Kind==LocalKind)!=hello.Request.LocalDrive ||
            LocalPreviewOpen.Mode(hello.Kind)!=hello.Request.PreviewWithCheck)
            throw new InvalidDataException("后台启动请求无效。");
        var request=hello.Request.Validate(true);
        expected=hello.Text==null?null:Normalize(request,hello.Text);
        return request;
    }

    // Called on the exclusively held log before any WinFsp mount. Read
    // the same bytes once for the opening check and the running digest.
    internal static string? Observe(WorkspaceLog log,string? expected,CancellationToken cancel,
        Action<long,long>? publishBytes=null)
    {
        log.StartFingerprint(cancel,publishBytes);
        if(expected==null)return null;
        string? observed=log.Fingerprint;
        if(log.RecoveredTailBytes!=0 || observed==null || !string.Equals(expected,observed,StringComparison.Ordinal))
            throw new InvalidDataException(MountRuntime.EnglishLabels?
                "This workspace differs from the saved version. Keep both copies and select the matching file.":
                "工作区与上次保存的版本不符。请保留两份文件，并选择与记录匹配的工作区。");
        return observed;
    }

    internal static bool Confirmed(Message reply,string? expected,bool? previewWithCheck=null,long? generation=null)=>
        reply is {Kind:"prepared",Status:{} s,Request:null,Key:null,Selected:null,Offer:null} &&
        reply.Id==s.SessionId && reply.Text==expected && s.LocalPreviewChecked==previewWithCheck &&
        s.LocalPreviewGeneration==generation && (generation==null || previewWithCheck==true) &&
        (previewWithCheck!=null?previewWithCheck==(expected!=null) && s.Errors==0 && LocalPreviewOpen.Valid(s):
        expected==null ||
        s is {SourceKind:"image",WorkspaceName:{Length:>0},ReadOnly:false,RecoveredTailBytes:0,Errors:0,
            NeedsAttention:false,DeviceWorkspace:null,NativeTargetName:null,Snapshot:null,WorkspaceSha256:null});
}
