using Apfs.Mount;
using Apfs.Reader;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void EarlierDeletedFile(string file)
    {
        var pair=LocalDrives.Create(file,"Past");
        Reject<WorkspaceHistoryUnavailable>(()=>WorkspaceHistory.PreviewLocal(file,pair.InitialWorkspaceSha256),
            "empty drive has no earlier step");
        const string name=@"\draft.txt";
        long written,deleted;
        string digest;
        using(var session=Session.Image(pair.Starter.Path))
        {
            var volume=session.Inspect(session.Layout.Single()).Selection.Volumes.Single();
            var catalog=session.Read(volume);
            session.CheckSpace();
            using var pin=WorkspaceFileGuard.Open(file,false);
            using var log=new WorkspaceLog(pin.Stream,session.WorkspaceIdentity(),false);
            var tree=new WorkspaceTree(catalog,log,()=>64L<<30);
            var observed=ImageWorkspaceOpen.Observe(log,pair.InitialWorkspaceSha256,default);
            LocalDrives.Bind(LocalDrives.Connection(file),session,tree,observed,default);
            var item=tree.Create(name,false,0);
            tree.Write(item,0,"earlier"u8);
            written=tree.Generation;
            tree.Delete(item);
            deleted=tree.Generation;
            tree.Write(tree.Create(name,false,0),0,"new"u8);
            digest=log.Fingerprint!;
            log.VerifyCommitted(expectedFingerprint:digest);
        }
        Require(WorkspaceHistory.PreviewLocal(file,digest,written).Changes is {Count:1,First:{Path:name,Bytes:7}},
            "same path with a new file still offers the deleted item");
        using(var prior=LocalDrives.OpenEarlierReadOnly(file,digest,written))
        {
            var volume=prior.Inspect(prior.Layout.Single()).Selection.Volumes.Single();
            var catalog=prior.Read(volume);
            var data=new byte[7];
            var original=catalog.Root.Children.Single();
            catalog.Read(original,0,data);
            Require(original.Path==name && original.Length==7 && data.AsSpan().SequenceEqual("earlier"u8),
                "read original bytes before delete and reuse");
        }
        using(var gap=LocalDrives.OpenEarlierReadOnly(file,digest,deleted))
        {
            var volume=gap.Inspect(gap.Layout.Single()).Selection.Volumes.Single();
            Require(gap.Read(volume).Root.Children.Count==0,"deleted at this step");
        }
        using(var latest=LocalDrives.OpenReadOnly(file,digest))
        {
            var catalog=latest.Read(latest.Inspect(latest.Layout.Single()).Selection.Volumes.Single());
            var data=new byte[3];
            var replacement=catalog.Root.Children.Single();
            catalog.Read(replacement,0,data);
            Require(replacement.Path==name && replacement.Length==3 && data.AsSpan().SequenceEqual("new"u8),
                "new file retained after historical reads");
        }
    }

    static void EarlierLocalPair(string file,string oldCheck,string current,long generation)
    {
        var folder=Path.GetDirectoryName(file)!;
        var files=Directory.GetFileSystemEntries(folder).Order().ToArray();
        var prior=WorkspaceHistory.PreviewLocal(file,current.ToLowerInvariant());
        Require(prior.CurrentGeneration==generation && prior.Generation==generation-1 &&
            prior.SourceSha256==current && prior.TargetBytes<prior.SourceBytes &&
            prior.Changes?.First?.Path==@"\Movie.bin","prior local step bound to all current changes");
        var wide=WorkspaceHistory.PreviewLocal(file,current,generation-2);
        Require(wide.TargetSha256==oldCheck && wide.SourceSha256==current && wide.Generation==generation-2 &&
            wide.Changes?.First?.Bytes==11_318_484_975L,"review the old file before it was truncated");
        Reject<InvalidDataException>(()=>WorkspaceHistory.PreviewLocal(file,oldCheck),"prefix cannot confirm latest");
        Reject<InvalidDataException>(()=>LocalDrives.OpenEarlierReadOnly(file,oldCheck,wide.Generation),
            "an old check cannot authorize an old view");
        Reject<ArgumentException>(()=>LocalDrives.OpenEarlierReadOnly(file,null!,wide.Generation),"no unchecked old view");
        Reject<ArgumentException>(()=>LocalDrives.OpenEarlierReadOnly(file,current,0),"no invented step zero");
        Reject<ArgumentOutOfRangeException>(()=>LocalDrives.OpenEarlierReadOnly(file,current,generation),"not earlier");
        Reject<ArgumentOutOfRangeException>(()=>WorkspaceHistory.PreviewLocal(file,current,generation+1),"future step");
        Reject<OperationCanceledException>(()=>LocalDrives.OpenEarlierReadOnly(file,current,1,new(true)),"canceled view");
        using(var stop=new CancellationTokenSource())
        using(var session=LocalDrives.OpenEarlierReadOnly(file,current.ToLowerInvariant(),wide.Generation,stop.Token))
        {
            stop.Cancel();
            Require(session.LocalPreviewChecked && session.LocalPreviewGeneration==wide.Generation &&
                session.LocalPreviewDigest==current,"checked current source with a distinct earlier step");
            var selected=LocalPreviewOpen.Request(file,true,null,wide.Generation).Validate(false);
            LocalPreviewOpen.CheckSource(selected,session,current,false);
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(selected with{PreviewGeneration=1},
                session,current,false),"cannot change the selected step");
            var latest=LocalPreviewOpen.Request(file,true,null).Validate(false);
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(latest,session,current,false),
                "an earlier view cannot supply a current preview");
            Reject<IOException>(()=>{using var _=WorkspaceFileGuard.Open(file,false);},"no concurrent edits");
            var volume=session.Inspect(session.Layout.Single()).Selection.Volumes.Single();
            var tree=session.Read(volume);
            var entry=tree.Root.Children.Single();
            var tail=new byte[4];
            tree.Read(entry,entry.Length-4,tail);
            Require(entry.Name=="Movie.bin" && entry.Length==11_318_484_975L &&
                tail.AsSpan().SequenceEqual(new byte[]{0,7,8,9}) &&
                session.CheckSpace().Consistent && !tree.NeedsAttention,"read a sparse tail well beyond the current EOF");
            var fs=new ReadOnlyFileSystem(tree,75,new MountCounters(),session.SingleMountRole);
            Require(session.SingleMountRole==MountRole.EarlierLocal && fs.GetVolumeInfo(out var info)==0 &&
                DecodeVolumeLabel(info)==MountLabel.ReadOnly(tree.Volume.Name,MountRole.EarlierLocal,
                    false,false,false,1,MountRuntime.EnglishLabels),"the driver advertises an earlier read-only view");
            Require(fs.Open(entry.Path,0,2,out _,out _,out _,out _)==STATUS_MEDIA_WRITE_PROTECTED,
                "no writes to earlier steps");
            Reject<NotSupportedException>(()=>DriveRequest.FromSession(session),"no editor from a prior step");
        }
        using(var first=LocalDrives.OpenPreviewAsync(file,current,_=>Task.CompletedTask,default,1)
            .GetAwaiter().GetResult())
        {
            LocalPreviewOpen.CheckSource(LocalPreviewOpen.Request(file,true,null,1),first,current,false);
            var view=first.Inspect(first.Layout.Single());
            Require(first.Read(view.Selection.Volumes.Single()).Root.Children.Single().Length==0,
                "the first creation precedes all file writes");
        }
        using(var now=LocalDrives.OpenReadOnly(file,current))
        {
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(
                LocalPreviewOpen.Request(file,true,null,1),now,current,false),"no current fallback on older selection");
            var view=now.Inspect(now.Layout.Single());
            var tree=now.Read(view.Selection.Volumes.Single());
            var entry=tree.Root.Children.Single();
            var last=new byte[3];
            tree.Read(entry,entry.Length-3,last);
            Require(now.LocalPreviewChecked && now.LocalPreviewGeneration==null &&
                now.SingleMountRole==MountRole.Single && entry.Length==(5<<20)+3 &&
                last.AsSpan().SequenceEqual(new byte[]{10,11,12}),"current view remained unchanged");
        }
        Require(Directory.GetFileSystemEntries(folder).Order().SequenceEqual(files),"no staging files or new checks");
        Console.WriteLine("PASS  independent current and earlier views of a checked local drive");
    }
}
