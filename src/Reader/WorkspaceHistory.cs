using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

/// <summary>
/// One complete workspace commit. A program may issue many writes during one
/// save. The selected state may therefore contain a partially saved document.
/// </summary>
public sealed record WorkspaceVersion(string SourceId,long CurrentGeneration,long Generation,long SourceBytes,
    long TargetBytes,string SourceSha256,string TargetSha256,int Blocks,long PayloadBytes)
{
    public WorkspaceChanges? Changes {get;init;}
}

/// <summary>An earlier name and logical length. Folders have no byte count.</summary>
public sealed record WorkspaceExample(string Path,long? Bytes);

/// <summary>
/// Earlier visible names affected by later name or file record changes.
/// Aliases count separately. Folder metadata and later additions are excluded.
/// A change does not prove the bytes differ or that a path is now absent.
/// </summary>
public sealed record WorkspaceChanges(int Count,WorkspaceExample? First,WorkspaceExample? Second,WorkspaceExample? Third);

/// <summary>The journal needs interrupted recovery or has no earlier step.</summary>
public sealed class WorkspaceHistoryUnavailable:IOException
{
    public bool Interrupted {get;}
    internal WorkspaceHistoryUnavailable(bool interrupted):base(interrupted?
        "The last write was interrupted. Recover a clean copy first.":
        "This workspace has no earlier commits.")=>Interrupted=interrupted;
}

/// <summary>Save a prior state of a closed, clean workspace under a new name.</summary>
public static class WorkspaceHistory
{
    /// <summary>Omit generation to inspect the state immediately before the newest commit.</summary>
    public static WorkspaceVersion Preview(DriveRequest request,string workspace,long? generation=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Inspect(request,workspace,generation,null,null,cancel,progress);

    /// <summary>Review a prior step of a checked local drive. Only the
    /// current full workspace digest is accepted, never a prefix digest.</summary>
    public static WorkspaceVersion PreviewLocal(string workspace,string expectedWorkspace,long? generation=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Inspect(LocalDrives.Connection(workspace),workspace,generation,null,null,cancel,progress,
            ImageWorkspaceOpen.NormalizeDigest(expectedWorkspace));

    /// <summary>Check the entire source again and require the exact result the user reviewed.</summary>
    public static WorkspaceVersion SaveAs(DriveRequest request,string workspace,string destination,
        WorkspaceVersion expected,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        return Inspect(request,workspace,expected.Generation,destination,expected,cancel,progress);
    }

    static WorkspaceVersion Inspect(DriveRequest request,string workspace,long? generation,string? destination,
        WorkspaceVersion? expected,CancellationToken cancel,IProgress<ScanProgress>? progress,string? localCheck=null)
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
        using var earlier=OpenEarlier(pin.Stream,current,generation,localCheck,expected,cancel,progress);
        var version=ReviewEarlier(catalog,pin.Stream,current,earlier,localCheck,expected,cancel,progress,
            localCheck==null?null:tree=>LocalDrives.CheckForExport(workspace,session,tree,cancel));
        pin.VerifyLocalHistory();
        // For SaveAs the publisher repeats the image check immediately
        // before the final rename. Preview has no publisher.
        if(destination==null && session.WorkspaceIdentity(cancel,progress)!=identity)throw Changed();
        cancel.ThrowIfCancellationRequested();
        if(destination!=null)
        {
            WorkspaceFileGuard.PreviewWorkspace(destination,version.TargetBytes);
            FreshImageFile.PublishEarlier(destination,version,session,pin,current,earlier,cancel,progress);
        }
        return version;
    }

    internal static WorkspaceLog OpenEarlier(FileStream source,WorkspaceLog current,long? generation,
        string? fullCheck,WorkspaceVersion? expected,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        string identity=current.SourceIdentity;
        if(current.RecoveredTailBytes!=0)throw new WorkspaceHistoryUnavailable(true);
        if(current.Generation<2)
        {
            if(fullCheck!=null)WorkspaceReceipt.Capture(current,source,identity,fullCheck,cancel,progress);
            throw new WorkspaceHistoryUnavailable(false);
        }
        if(expected!=null && (expected.SourceId!=identity || expected.CurrentGeneration!=current.Generation ||
            expected.SourceBytes!=current.FileBytes))
            throw Changed();
        long number=generation??(current.Generation-1);
        return current.Earlier(number,cancel);
    }

    // The same handle supplies the receipt, both commit chains and all live
    // data. A device caller must also verify its lease and source exclusion.
    internal static WorkspaceVersion ReviewEarlier(Catalog catalog,FileStream source,WorkspaceLog current,
        WorkspaceLog earlier,string? fullCheck,WorkspaceVersion? expected,CancellationToken cancel,
        IProgress<ScanProgress>? progress,Action<WorkspaceTree>? validate=null)
    {
        var (original,prefix)=WorkspaceRecovery.Scan(source,current,current.FileBytes,cancel,progress,earlier);
        if(fullCheck!=null && original!=fullCheck)throw Changed();
        if(expected!=null && (original!=expected.SourceSha256 || prefix!=expected.TargetSha256))throw Changed();

        // A readable old snapshot must never excuse a damaged current one.
        WorkspaceManifest? latest=null;
        WorkspaceChanges? changes=null;
        WorkspaceRecovery.Review(catalog,current,current.FileBytes,cancel,progress,(tree,manifest)=>
        {
            validate?.Invoke(tree);
            latest=manifest;
        });
        var (blocks,payload)=WorkspaceRecovery.Review(catalog,earlier,earlier.FileBytes,cancel,progress,(tree,_)=>
        {
            validate?.Invoke(tree);
            var (total,picks)=tree.EarlierExamples(latest!,cancel);
            WorkspaceExample? At(int n)=>n>=picks.Length?null:
                new(picks[n].Path,picks[n].Folder?null:picks[n].Length);
            changes=new(total,At(0),At(1),At(2));
        });
        var version=new WorkspaceVersion(current.SourceIdentity,current.Generation,earlier.Generation,current.FileBytes,earlier.FileBytes,
            original,prefix,blocks,payload){Changes=changes};
        if(expected!=null && expected!=version)throw Changed();
        return version;
    }

    static InvalidDataException Changed()=>
        new("The workspace or source changed. Review the earlier version again.");
}
