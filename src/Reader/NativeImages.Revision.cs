using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public static partial class NativeImages
{
    /// <summary>
    /// Apply a closed image workspace to a separate, full-size APFS copy.
    /// The output keeps the volume and container IDs, prior checkpoints and
    /// unused space. Keep the copy private. This is not a sanitized export.
    /// The caller must supply the workspace check kept at disconnect.
    /// </summary>
    public static ImageResult SaveRevision(string image,string workspace,string destination,string expectedWorkspace,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        ValidateRevisionTarget(image,destination);
        string expected=ImageWorkspaceOpen.NormalizeDigest(expectedWorkspace);
        return ReadRevision(image,workspace,expected,cancel,progress,
            draft=>WriteRevision(draft,destination,cancel,progress));
    }

    static void ValidateRevisionTarget(string image,string destination)
    {
        WorkspaceFileGuard.CheckImagePath(image);
        WorkspaceFileGuard.CheckImagePath(destination);
        if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new file for the edited copy.");
    }

    static T ReadRevision<T>(string image,string workspace,string? expected,
        CancellationToken cancel,IProgress<ScanProgress>? progress,Func<Draft,T> use)
    {
        cancel.ThrowIfCancellationRequested();
        WorkspaceFileGuard.CheckImagePath(image);
        WorkspaceFileGuard.CheckPath(workspace);
        Report(progress,cancel,"Checking the original APFS image and saved edits");
        using var pin=WorkspaceFileGuard.Examine(workspace);
        using var input=new ImageSource(image,cancel);
        var original=ExistingVolume.BorrowFlat(input,cancel);
        RequireLabel(original.Volume.Name);
        var binding=new ExistingVolume.SourceBinding(original,cancel,
            (at,total)=>Report(progress,cancel,"Checking original image bytes",at,total));
        if(!input.SameFile)throw new IOException("The original image changed while reading.");
        string sourceHash=binding.Sha256,identity=binding.Identity;
        using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
        var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,expected,cancel,progress);
        if(expected==null && receipt.Generation==0)
            throw new InvalidDataException("This journal has no committed edits to review.");
        pin.VerifyLocalHistory();
        Report(progress,cancel,"Applying the saved edits to a private copy");
        var next=ExistingVolume.Editor.BorrowReplay(binding,log,receipt,cancel);
        void Progress(long at,long total)=>Report(progress,cancel,"Checking planned copy bytes",at,total);
        var layout=ExistingVolume.FlatSize(next.Length)?null:new ExistingVolume.CopyLayout(next,cancel,Progress);
        string outputHash=layout?.Digest??next.DigestWithCancellation(cancel,Progress);
        if(!input.SameFile)throw new IOException("The original image changed during replay.");
        cancel.ThrowIfCancellationRequested();

        void Recheck()=>RecheckOriginals(pin,input,log,receipt,sourceHash,cancel,progress);
        return use(new(next,layout,receipt,sourceHash,outputHash,original.Checkpoint.Xid,Recheck));
    }

    static void RecheckOriginals(WorkspaceFileGuard pin,ImageSource input,WorkspaceLog log,
        WorkspaceReceipt receipt,string sourceHash,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        Report(progress,cancel,"Rechecking both originals");
        pin.VerifyLocalHistory();
        var verified=ImageVerification.Run(input,cancel,progress);
        if(!verified.StoredSha256.Equals(sourceHash,StringComparison.OrdinalIgnoreCase) ||
            WorkspaceReceipt.Capture(log,pin.Stream,receipt.SourceId,receipt.Sha256,cancel,progress)!=receipt)
            throw new IOException("The original image or workspace changed during verification.");
        pin.VerifyLocalHistory();
        if(!input.SameFile)throw new IOException("The original image changed during verification.");
        cancel.ThrowIfCancellationRequested();
    }

    static ImageResult WriteRevision(Draft draft,string destination,CancellationToken cancel,
        IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        using var stage=draft.Layout==null?FreshImageFile.Create(destination,draft.Next.Length):
            FreshImageFile.CreateCopy(destination,draft.Layout);
        return PublishRevision(draft,destination,stage,cancel,progress,static result=>result);
    }

    static T PublishRevision<T>(Draft draft,string destination,FreshImageFile stage,CancellationToken cancel,
        IProgress<ScanProgress>? progress,Func<ImageResult,T> check)
    {
        var (next,layout,receipt,sourceHash,outputHash,_,recheck)=draft;
        var buffer=new byte[layout==null?MiB:ExistingVolume.CopyLayout.Unit];
        try
        {
            while(stage.Written<next.Length)
            {
                long at=stage.Written;
                Report(progress,cancel,"Writing the edited copy",at,next.Length);
                var block=buffer.AsSpan(0,(int)Math.Min(buffer.Length,next.Length-at));
                next.CopyTo(at,block);
                stage.Append(block);
            }
            ImageResult result;
            using(var file=stage.Seal(cancel,progress))
            {
                if(stage.Sha256!=outputHash)
                    throw new InvalidDataException("The saved image differs from the checked revision.");
                Report(progress,cancel,"Checking the new APFS volume");
                result=InspectRevision(file,next,destination,outputHash,sourceHash,receipt,cancel);
            }

            var verified=check(result);
            recheck();
            stage.Commit(cancel,progress);
            return verified;
        }
        catch(OperationCanceledException error) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException($"Save canceled. Leave the unfinished file unused. {stage.PartialPath}",
                error,cancel);
        }
        catch(Exception error)
        {
            throw new IOException($"Save failed. Leave the unfinished file unused. {stage.PartialPath} {error.Message}",error);
        }
        finally{Array.Clear(buffer);}
    }

    internal static ImageResult InspectRevision(ISource file,ExistingVolume next,string path,string hash,string sourceHash,
        WorkspaceReceipt? receipt,CancellationToken cancel)
    {
        var box=new Container(file,cancel);
        var view=box.OpenBest(cancel);
        if(box.Latest.Xid!=next.Checkpoint.Xid || view.Checkpoint.Xid!=next.Checkpoint.Xid ||
            !box.Log.IsEmpty || !view.Log.IsEmpty || view.Volumes.Count!=1 || file.Length!=next.Length ||
            view.Volumes.Single().Uuid!=next.Volume.Uuid)
            throw new InvalidDataException("The saved checkpoint or volume changed.");
        var catalog=view.Read(view.Volumes.Single(),cancel);
        var review=view.CheckSpace(catalog,cancel);
        if(review is not {Complete:true,Consistent:true} || review.CountedFreeBytes!=(long)next.FreePages*4096 ||
            catalog.NeedsAttention || !catalog.VolumeSpace.Consistent)
            throw new InvalidDataException("The saved volume did not pass its allocation check.");
        var (files,folders,bytes)=RevisionTotals(catalog,cancel);
        catalog.Verify(true,cancel);
        return new(path,catalog.Volume.Name,file.Length,hash,box.Uuid,catalog.Volume.Uuid,files,folders,bytes,
            review.ReportedFreeBytes,sourceHash,receipt?.Sha256,receipt?.Generation);
    }

    static (int Files,int Folders,long Bytes) RevisionTotals(Catalog catalog,CancellationToken cancel)
    {
        int files=0,folders=0;
        long bytes=0;
        foreach(var entry in catalog.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            if(entry.IsFolder)folders++;
            else if(entry.Kind==EntryKind.File){files++;bytes=checked(bytes+entry.Length);}
        }
        return (files,folders,bytes);
    }
}
