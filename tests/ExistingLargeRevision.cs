using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Full-size regular files on NTFS. The only inputs are generated
    // APFS pages. The host, discovery and drive letters are never started.
    public static void LargeRevision(int mib,bool session)
    {
        Require(mib is 1024 or 4096 or 16384 or 65536 &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"checkout test sizes");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch(session?"large-session-":"large-copy-"));
        Require(Path.GetDirectoryName(folder.Folder)==scratch.Folder &&
            !Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"dedicated large test folder");
        Require(new DriveInfo(folder.Folder[..3]).AvailableFreeSpace>2L<<30,"space for two sparse copies");
        MountRuntime.Prepare();
        int before=count;
        WorkspaceCalls.LargeRevision(mib,folder.Folder,session);
        string kind=session?"session":"stored revision";
        Console.WriteLine($"PASS  {count-before} large {kind} checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void LargeRevision(int mib,string root,bool edit)
        {
            string path=Path.Combine(root,"source.apfs"),output=Path.Combine(root,"saved.apfs");
            string edits=Path.Combine(root,"edits.apfswork");
            const string name="source.bin";
            const int at=65535;
            var body=ExistingBody(20,190017);
            var patch=ExistingBody(21,65541);
            var note=ExistingBody(22,919);
            int Read(long offset,Span<byte> span)
            {
                body.AsSpan((int)offset,span.Length).CopyTo(span);
                return span.Length;
            }

            var active=ChunkVolume.Create(mib,Guid.NewGuid(),Guid.NewGuid(),"Large example",ExistingStamp-10000);
            var g=active.Layout;
            Console.WriteLine($"START  {Path.GetFileName(root)} {g.Length}");
            string digest;
            try
            {
                for(int i=2;i<=4;i++)
                {
                    var next=active.Next(ExistingStamp+(ulong)i*1000,
                        [new(16,2,name,body.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                    active.Dispose();
                    active=next;
                }
                byte[] marker=new byte[Bs];
                marker[^1]=0xC7;
                using var view=active.View.Overlay(new Dictionary<int,byte[]>{{g.Blocks-1,marker}});
                var source=ExistingVolume.InspectGenerated(view);
                Require(source.Available(g.Blocks-1),"test marker in free space");
                var first=((ExtentData)source.View.Find(name)!.Data!).Parts[0].Physical;
                Require(first>g.Length/4 && (mib<16384 || first>1L<<32) &&
                    (mib<65536 || first>1L<<34 && g.Chunks==512 && g.Cibs==5),"distant physical data extent");
                Console.WriteLine($"OFFSET  {first}");
                var plan=new CopyLayout(source);
                digest=plan.Digest;
                Require(plan.RequiredBytes<256L*MiB,"source allocation bound");
                using var stage=FreshImageFile.CreateCopy(path,plan);
                var buffer=new byte[CopyLayout.Unit];
                for(long pos=0;pos<view.Length;pos+=buffer.Length)
                {
                    view.Read(pos,buffer);
                    stage.Append(buffer);
                }
                using(var file=stage.Seal())
                {
                    var box=new Container(file);
                    var selected=box.Inspect(box.Latest);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(box.Latest.Xid==4 && stage.Sha256==digest && selected.CheckSpace(tree).Consistent &&
                        Contents(tree,name).SequenceEqual(body),"reopen stored original");
                }
                stage.Commit();
            }
            finally{active.Dispose();}
            Console.WriteLine($"ORIGINAL  {digest} {Allocated(path)}");
            if(edit)
            {
                string journal=NativeVolumes.WorkspacePath(output);
                var end=EditLarge(path,output,digest,g.Length,patch,note);
                VerifyLarge(g,root,digest,journal,end.WorkspaceSha256!,end.NativeSha256!,
                    end.ContainerId,end.VolumeId,body,patch,note,true);
                return;
            }
            string check;
            using(var session=Session.Image(path))
            {
                var view=session.Inspect(session.Layout.Single());
                var tree=session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"session space");
                using var lab=new Lab(tree,edits,identity:session.WorkspaceIdentity(),imageAttributes:true);
                lab.Log.StartFingerprint();
                var file=lab.Open(@"\"+name);
                var doc=lab.New(@"\note",HintsForNote);
                Require(lab.Put(file,patch,at)==0 && lab.Put(doc,note)==0,"journal writes");
                lab.Close(file);lab.Close(doc);
                Require(lab.Fs.Drain() && lab.Stops==0,"journal close");
                check=lab.Log.Fingerprint!;
            }
            Require(check==CopyHash(edits),"sealed journal bytes");
            string last="";
            long written=0;
            var result=NativeImages.SaveRevision(path,edits,output,check,progress:new RevisionWatch(update=>
            {
                if(update.Step!=last)
                {
                    last=update.Step;
                    Console.WriteLine($"STEP  {last} {update.Total}");
                }
                if(update.Step=="Writing the edited copy")written=update.Count;
            }));
            long sourceBytes=Allocated(path),used=Allocated(output);
            Require(result.SourceSha256==digest && result.WorkspaceSha256==check && result.Bytes==g.Length &&
                result.Files==2 && result.Folders==0 && result.DataBytes==body.Length+note.Length &&
                written==g.Length-CopyLayout.Unit && sourceBytes>0 && sourceBytes<256L*MiB &&
                used>0 && used<256L*MiB && File.GetAttributes(output).HasFlag(FileAttributes.SparseFile),
                "large release and independent allocation bounds");
            VerifyLarge(g,root,digest,edits,check,result.Sha256,result.ContainerId,result.VolumeId,body,patch,note,false);
        }

        static void VerifyLarge(ChunkLayout g,string root,string digest,string edits,string check,
            string released,Guid containerId,Guid volumeId,byte[] body,byte[] patch,byte[] note,bool session)
        {
            const string name="source.bin";
            const int at=65535;
            string output=Path.Combine(root,"saved.apfs");
            long used=Allocated(output);
            Require(used>0 && used<256L*MiB && File.GetAttributes(output).HasFlag(FileAttributes.SparseFile) &&
                new FileInfo(output).Length==g.Length && released!=digest,"preserved sparse output");
            ulong last=session?6UL:5UL;
            byte[] edited=body.ToArray();
            patch.CopyTo(edited,at);
            using var saved=new ImageSource(output);
            var container=new Container(saved);
            Require(container.Uuid==containerId && container.Log.IsEmpty &&
                container.Checkpoints.Select(x=>x.Xid).SequenceEqual(new[]{last,last-1,last-2}),"retained checkpoints");
            foreach(var cp in container.Checkpoints)
            {
                var selected=container.Inspect(cp);
                var tree=selected.Read(selected.Volumes.Single());
                var space=selected.CheckSpace(tree);
                Require(space.Consistent && space.Chunks==g.Chunks && space.Groups==g.Cibs &&
                    tree.Volume.Uuid==volumeId && Contents(tree,name).SequenceEqual(cp.Xid>=5?edited:body),
                    "old and current contents and allocation");
                if(cp.Xid==last)
                    Require(Contents(tree,"note").SequenceEqual(note) &&
                        WindowsFileHints.Read(tree,tree.Find("note")!)==HintsForNote,"new item and hint");
                else Require(tree.Find("note")==null,"new name absent in history");
            }
            Span<byte> tail=stackalloc byte[1];
            saved.Read(g.Length-1,tail);
            Require(tail[0]==0xC7 && check==CopyHash(edits),"preserved unallocated marker and journal");
            Console.WriteLine($"LARGE  {Path.GetFileName(root)} {g.Length} {digest} {check} {released} {used}");
        }

        const uint HintsForNote=WindowsFileHints.NotIndexed;
    }
}
