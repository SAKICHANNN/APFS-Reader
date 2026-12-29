using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

/// <summary>
/// One complete workspace commit. A program may issue many writes during one
/// save. The selected state may therefore contain a partially saved document.
/// </summary>
public sealed record WorkspaceVersion(string SourceId,long CurrentGeneration,long Generation,long SourceBytes,
    long TargetBytes,string SourceSha256,string TargetSha256,int Blocks,long PayloadBytes);

/// <summary>Save a prior state of a closed, clean workspace under a new name.</summary>
public static class WorkspaceHistory
{
    /// <summary>Omit generation to inspect the state immediately before the newest commit.</summary>
    public static WorkspaceVersion Preview(DriveRequest request,string workspace,long? generation=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Inspect(request,workspace,generation,null,null,cancel,progress);

    /// <summary>Check the entire source again and require the exact result the user reviewed.</summary>
    public static WorkspaceVersion SaveAs(DriveRequest request,string workspace,string destination,
        WorkspaceVersion expected,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        return Inspect(request,workspace,expected.Generation,destination,expected,cancel,progress);
    }

    static WorkspaceVersion Inspect(DriveRequest request,string workspace,long? generation,string? destination,
        WorkspaceVersion? expected,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        var choice=WorkspaceRecovery.Offline(request,workspace,cancel);
        if(destination!=null)
        {
            WorkspaceFileGuard.CheckPath(destination);
            if(destination.Equals(workspace,StringComparison.OrdinalIgnoreCase) ||
                choice.Images.Contains(destination,StringComparer.OrdinalIgnoreCase))
                throw new IOException("Save the earlier version under a new name.");
        }

        using var pin=WorkspaceFileGuard.Examine(workspace);
        pin.VerifyLocalHistory();
        using var session=choice.Demo?Session.Demo(cancel):Session.Image(choice.Images.Single(),cancel);
        var catalog=WorkspaceRecovery.CheckSource(choice,session,cancel,progress);
        string identity=session.WorkspaceIdentity(cancel,progress);
        using var current=new WorkspaceLog(pin.Stream,identity,false,cancel);
        if(current.RecoveredTailBytes!=0)
            throw new InvalidDataException("The last write was interrupted. Recover a clean copy first.");
        if(current.Generation<2)
            throw new InvalidDataException("This workspace has no earlier commits.");
        if(expected!=null && (expected.SourceId!=identity || expected.CurrentGeneration!=current.Generation ||
            expected.SourceBytes!=current.FileBytes))
            throw Changed();
        long number=generation??(current.Generation-1);
        using var earlier=current.Earlier(number,cancel);
        var (original,prefix)=WorkspaceRecovery.Scan(pin.Stream,current,current.FileBytes,cancel,progress,earlier);
        if(expected!=null && (original!=expected.SourceSha256 || prefix!=expected.TargetSha256))throw Changed();

        // A readable old snapshot must never excuse a damaged current one.
        WorkspaceRecovery.Review(catalog,current,current.FileBytes,cancel,progress);
        var (blocks,payload)=WorkspaceRecovery.Review(catalog,earlier,earlier.FileBytes,cancel,progress);
        var version=new WorkspaceVersion(identity,current.Generation,number,current.FileBytes,earlier.FileBytes,
            original,prefix,blocks,payload);
        pin.VerifyLocalHistory();
        // For SaveAs the publisher repeats the image check immediately
        // before the final rename. Preview has no publisher.
        if(expected!=null && expected!=version ||
            destination==null && session.WorkspaceIdentity(cancel,progress)!=identity)throw Changed();
        cancel.ThrowIfCancellationRequested();
        if(destination!=null)
        {
            WorkspaceFileGuard.PreviewWorkspace(destination,version.TargetBytes);
            FreshImageFile.PublishEarlier(destination,version,session,pin,current,earlier,cancel,progress);
        }
        return version;
    }

    static InvalidDataException Changed()=>
        new("The workspace or source changed. Review the earlier version again.");
}
