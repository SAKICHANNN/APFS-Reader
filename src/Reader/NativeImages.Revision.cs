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
        WorkspaceFileGuard.CheckImagePath(image);
        WorkspaceFileGuard.CheckPath(workspace);
        WorkspaceFileGuard.CheckImagePath(destination);
        if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new file for the edited copy.");
        string expected=ImageWorkspaceOpen.NormalizeDigest(expectedWorkspace);

        Report(progress,cancel,"Checking the original APFS image and saved edits");
        using var pin=WorkspaceFileGuard.Examine(workspace);
        using var input=new ImageSource(image,cancel);
        var original=ReadRevisionSource(input,cancel);
        RequireLabel(original.Volume.Name);
        string sourceHash=original.DigestWithCancellation(cancel);
        string identity=original.WorkspaceId(cancel);
        using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
        var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,expected,cancel,progress);
        pin.VerifyLocalHistory();
        Report(progress,cancel,"Applying the saved edits to a private copy");
        var next=ExistingVolume.Editor.Rebuild(original,log,receipt,cancel);
        string outputHash=next.DigestWithCancellation(cancel);
        cancel.ThrowIfCancellationRequested();

        using var stage=FreshImageFile.Create(destination,next.Length);
        var buffer=new byte[MiB];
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

            Report(progress,cancel,"Rechecking both originals");
            pin.VerifyLocalHistory();
            var verified=ImageVerification.Run(input,cancel,progress);
            if(!verified.StoredSha256.Equals(sourceHash,StringComparison.OrdinalIgnoreCase) ||
                WorkspaceReceipt.Capture(log,pin.Stream,identity,expected,cancel,progress)!=receipt)
                throw new IOException("The original image or workspace changed while saving.");
            pin.VerifyLocalHistory();
            if(!input.SameFile)throw new IOException("The original image changed while saving.");
            stage.Commit(cancel);
            return result;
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

    static ExistingVolume ReadRevisionSource(ImageSource input,CancellationToken cancel)
    {
        if(input.Length is <(4L<<20) or >(128L<<20) || input.Length%4096!=0)
            throw new NotSupportedException("This save mode requires a 4 to 128 MiB flat APFS image.");
        var bytes=new byte[(int)input.Length];
        try
        {
            for(int at=0;at<bytes.Length;at+=MiB)
            {
                cancel.ThrowIfCancellationRequested();
                input.Read(at,bytes.AsSpan(at,Math.Min(MiB,bytes.Length-at)));
            }
            if(!input.SameFile)throw new IOException("The original image changed while reading.");
            return new ExistingVolume(bytes,cancel);
        }
        finally{Array.Clear(bytes);}
    }

    static ImageResult InspectRevision(ISource file,ExistingVolume next,string path,string hash,string sourceHash,
        WorkspaceReceipt receipt,CancellationToken cancel)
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
        int files=0,folders=0;
        long bytes=0;
        foreach(var entry in catalog.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            if(entry.IsFolder)folders++;
            else if(entry.Kind==EntryKind.File){files++;bytes=checked(bytes+entry.Length);}
        }
        catalog.Verify(true,cancel);
        return new(path,catalog.Volume.Name,file.Length,hash,box.Uuid,catalog.Volume.Uuid,files,folders,bytes,
            review.ReportedFreeBytes,sourceHash,receipt.Sha256,receipt.Generation);
    }
}
