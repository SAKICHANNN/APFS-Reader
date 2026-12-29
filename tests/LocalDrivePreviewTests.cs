using System.Runtime.InteropServices;
using Apfs.Mount;
using Apfs.Reader;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void PreviewLocalPair(string workspace,string starter,string earlier,string digest,byte[] expected)
    {
        string directory=Path.GetDirectoryName(workspace)!;
        var before=Directory.GetFileSystemEntries(directory).Order().ToArray();
        var stamps=(File.GetLastWriteTimeUtc(workspace),File.GetLastWriteTimeUtc(starter));
        Reject<OperationCanceledException>(()=>LocalDrives.OpenReadOnly(workspace,null,new(true)),"preview cancellation");
        using(var busy=new FileStream(workspace,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>LocalDrives.OpenReadOnly(workspace,digest),"no preview of a live workspace");
        Reject<InvalidDataException>(()=>LocalDrives.OpenReadOnly(workspace,earlier),"stale preview check");
        Reject<ArgumentException>(()=>LocalDrives.OpenReadOnly(workspace,""),"require explicit inspection");
        Reject<ArgumentException>(()=>LocalDrives.OpenReadOnly(workspace,new string('0',64)),"zero check");
        using(var stop=new CancellationTokenSource())
        {
            int steps=0;
            Reject<OperationCanceledException>(()=>LocalDrives.OpenReadOnly(workspace,digest,stop.Token,
                new OnLocalProgress(_=>{if(++steps==3)stop.Cancel();})),"cancel after opening the inputs");
            Require(steps==3,"cancellation reached the open pair");
        }
        foreach(var check in new[]{digest.ToLowerInvariant(),null})
        {
            using var stop=new CancellationTokenSource();
            using var session=LocalDrives.OpenReadOnly(workspace,check,stop.Token);
            stop.Cancel();
            var request=LocalPreviewOpen.Request(workspace,check!=null,null).Validate(false);
            LocalPreviewOpen.CheckSource(request,session,check?.ToUpperInvariant(),false);
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(request,session,earlier,false),
                "different expected digest");
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(request,session,check?.ToUpperInvariant(),true),
                "no volume chooser");
            Reject<InvalidDataException>(()=>LocalPreviewOpen.CheckSource(
                request with{Images=[Path.Combine(directory,"Other.apfswork")]},session,check?.ToUpperInvariant(),false),
                "do not relabel a prepared source");
            Require(session.IsLocalPreview && session.LocalPreviewChecked==(check!=null) && session.Device==null &&
                session.ImageFileBytes==null && session.ImageCheck==null && session.Mount==null &&
                session.Layout.Single().Length==(16L<<20),"preview and check status are distinct from a stored image");
            Reject<IOException>(()=>{using var _=WorkspaceFileGuard.Open(workspace,false);},"edits locked out");
            Reject<IOException>(()=>{using var _=new FileStream(starter,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);},
                "starter stays protected");
            var view=session.Inspect(session.Layout.Single());
            var tree=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent && !tree.NeedsAttention,"projected APFS allocation");
            Reject<NotSupportedException>(()=>session.WorkspaceIdentity(),"preview cannot back new workspace");
            Reject<NotSupportedException>(()=>DriveRequest.FromSession(session),"no ordinary drive request from preview");
            var entry=tree.Root.Children.Single();
            var bytes=new byte[expected.Length];
            tree.Read(entry,0,bytes);
            Require(entry.Name=="Movie.bin" && entry.Length==expected.Length && bytes.SequenceEqual(expected),
                "full preview content including holes");
            Parallel.For(0,24,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
            {
                var part=new byte[65539];
                int at=i%3==0?expected.Length-part.Length:i*167;
                tree.Read(entry,at,part);
                if(!expected.AsSpan(at,part.Length).SequenceEqual(part))throw new IOException("Concurrent preview data");
            });
            var fs=new ReadOnlyFileSystem(tree,75,new MountCounters(),MountRole.Single);
            Require(fs.Open(entry.Path,0,2,out _,out _,out _,out _)==STATUS_MEDIA_WRITE_PROTECTED &&
                fs.Open(entry.Path,0x1000,1,out _,out _,out _,out _)==STATUS_MEDIA_WRITE_PROTECTED,
                "deny writes and delete on close");
            Require(fs.Open(entry.Path,0,1,out var node,out var desc,out var info,out _)==0 &&
                info.FileSize==(ulong)expected.Length && (info.FileAttributes&1)!=0,"read-only Windows callback");
            IntPtr memory=Marshal.AllocHGlobal(8);
            try
            {
                Require(fs.Read(node,desc,memory,(ulong)expected.Length-8,8,out uint n)==0 && n==8,
                    "read tail via read-only Windows callback");
                Marshal.Copy(memory,bytes,0,8);
                Require(bytes.AsSpan(0,8).SequenceEqual(expected.AsSpan(expected.Length-8)),"callback payload");
            }
            finally{Marshal.FreeHGlobal(memory);fs.Close(node,desc);}
            session.Dispose();
            Require(!session.LocalPreviewChecked,"closed preview cannot confirm a check");
        }
        Require(Directory.GetFileSystemEntries(directory).Order().SequenceEqual(before) &&
            stamps==(File.GetLastWriteTimeUtc(workspace),File.GetLastWriteTimeUtc(starter)),
            "no output, receipt or input timestamp changes");
        Console.WriteLine("PASS  checked and inspection-only APFS projection with read-only Windows callbacks");
    }
}
