using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Optional. Keeps two regular 512 MiB files in a fresh scratch folder.
    public static void ExistingFlat()
    {
        MountRuntime.Prepare();
        int start=count;
        string scratch=Path.GetFullPath(Path.Combine("artifacts","scratch"));
        Require((File.GetAttributes(scratch)&FileAttributes.ReparsePoint)==0,"ordinary scratch directory");
        string root=System.IO.Directory.CreateDirectory(Path.Combine(scratch,"flat-"+Guid.NewGuid().ToString("N"))).FullName;
        WorkspaceCalls.FlatCopy(root);
        Console.WriteLine($"PASS  {count-start} stored multi-chunk revision checks");
    }

    static partial class WorkspaceCalls
    {
        internal static void FlatCopy(string root)
        {
            const long size=512L<<20;
            const int at=(8<<20)-3;
            string flat=Path.Combine(root,"source.apfs"),journal=Path.Combine(root,"changes.apfswork");
            string destination=Path.Combine(root,"private.apfs");
            var body=ExistingBody(20,(10<<20)+123);
            int Read(long offset,Span<byte> part)
            {
                body.AsSpan((int)offset,part.Length).CopyTo(part);
                return part.Length;
            }
            var active=ChunkVolume.Create(512,Guid.NewGuid(),Guid.NewGuid(),"Flat example",ExistingStamp-10000);
            string digest;
            try
            {
                for(int i=2;i<=4;i++)
                {
                    var next=active.Next(ExistingStamp+(ulong)i*1000,
                        [new(16,2,"movie.bin",body.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                    active.Dispose();
                    active=next;
                }
                Require(active.Layout.Offset(active.Layout.VolumeStart(4))>128L<<20,"data starts in second chunk");
                digest=active.View.Sha256();
                using var stage=FreshImageFile.Create(flat,size);
                var buffer=new byte[1<<20];
                for(long offset=0;offset<size;offset+=buffer.Length)
                {
                    active.View.Read(offset,buffer);
                    stage.Append(buffer);
                }
                using(var file=stage.Seal())
                    Require(stage.Sha256==digest && active.Verify(file)==active.Verification,"full source readback");
                stage.Commit();
            }
            finally{active.Dispose();}

            static string Hash(string path)
            {
                using var file=File.OpenRead(path);
                return Convert.ToHexString(SHA256.HashData(file));
            }
            var patch=ExistingBody(21,65541);
            var note=ExistingBody(22,919);
            string check;
            Guid volume;
            using(var session=Session.Image(flat))
            {
                var selected=session.Inspect(session.Layout.Single());
                var catalog=session.Read(selected.Selection.Volumes.Single());
                session.CheckSpace();
                volume=catalog.Volume.Uuid;
                using var lab=new Lab(catalog,journal,identity:session.WorkspaceIdentity(),imageAttributes:true);
                lab.Log.StartFingerprint();
                var h=lab.Open(@"\movie.bin");
                var dir=lab.New(@"\Photos",options:Directory);
                var doc=lab.New(@"\Photos\notes.txt");
                Require(lab.Put(h,patch,at)==0 && lab.Put(doc,note)==0,"stored workspace edits");
                lab.Close(h);lab.Close(doc);lab.Close(dir);
                Require(lab.Fs.Drain() && lab.Stops==0,"close stored changes");
                check=lab.Log.Fingerprint!;
            }
            Require(Hash(journal)==check && Hash(flat)==digest,"sealed input pair");
            foreach(var phase in new[]{"Checking original image bytes","Checking planned copy bytes"})
            {
                using var stop=new CancellationTokenSource();
                Reject<OperationCanceledException>(()=>NativeImages.SaveRevision(flat,journal,destination,check,
                    stop.Token,new RevisionWatch(update=>
                    {
                        if(update.Step==phase && update.Count>=16<<20)stop.Cancel();
                    })),"cancel "+phase);
                Require(stop.IsCancellationRequested && !File.Exists(destination),"no canceled result");
            }
            using(var held=new ImageSource(flat))
            {
                var source=ExistingVolume.BorrowFlat(held,default);
                Reject<NotSupportedException>(()=>new ExistingVolume.Revision(source,16,new byte[(128<<20)+1],
                    ExistingStamp+5000),"limit changed data before opening an output");
            }
            bool probed=false;
            long written=0;
            var result=NativeImages.SaveRevision(flat,journal,destination,check,progress:new RevisionWatch(update=>
            {
                if(update.Step!="Writing the edited copy")return;
                written=update.Count;
                if(probed)return;
                probed=true;
                foreach(string path in new[]{flat,journal})
                    Reject<IOException>(()=>
                    {
                        using var competing=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);
                    },"both originals held read-only");
            }));
            Require(probed && written==size-(1<<20) && result.Bytes==size && result.VolumeId==volume &&
                result.SourceSha256==digest && result.WorkspaceSha256==check && Hash(destination)==result.Sha256 &&
                result.Files==2 && result.Folders==1 && result.DataBytes==body.Length+note.Length,
                "full-sized copy and receipt");
            var current=body.ToArray();
            patch.CopyTo(current,at);
            using var saved=new ImageSource(destination);
            var box=new Container(saved);
            Require(box.Log.IsEmpty && box.Uuid==result.ContainerId &&
                box.Checkpoints.Select(p=>p.Xid).SequenceEqual(new ulong[]{5,4,3}),"three retained versions");
            foreach(var cp in box.Checkpoints)
            {
                var selected=box.Inspect(cp);
                var catalog=selected.Read(selected.Volumes.Single());
                var review=selected.CheckSpace(catalog);
                Require(review.Consistent && review.Chunks==4 && review.Maps>=(cp.Xid==3?1:2) && catalog.Volume.Uuid==volume,
                    "stored space and identity");
                Require(Contents(catalog,"movie.bin").SequenceEqual(cp.Xid==5?current:body),"retained file contents");
                if(cp.Xid==5)Require(Contents(catalog,"Photos/notes.txt").SequenceEqual(note),"new document");
                else Require(catalog.Find("Photos")==null,"new directory only in new version");
            }
            Require(Hash(journal)==check && Hash(flat)==digest,"both originals unchanged");
            Console.WriteLine($"FLAT  {Path.GetFileName(root)} {digest} {check} {result.Sha256}");
        }
    }
}
