using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingHoleSession()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline hole session");
        MountRuntime.Prepare();
        int start=count;
        WorkspaceCalls.EditHoles(ExistingScratch("hole-session-"));
        Console.WriteLine($"PASS  {count-start} sparse callback checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void EditHoles(string root)
        {
            string Leaf(string name)=>Path.Combine(root,name);
            const string from=@"\holes.bin",to=@"\a.bin";
            string source=Leaf("source.apfs"),output=Leaf("saved.apfs"),log=Leaf("first.apfswork");
            string clean=Leaf("removed.apfs"),second=Leaf("second.apfswork");
            WriteSeed(source,HoleSource());
            string original=CopyHash(source);
            byte[] body=HoleBody(),patch=body.ToArray();
            byte[] first=[71,72,73],last=[81,82];
            const int edge=WorkspaceData.Page-1,cut=HoleBefore*Bs+5;
            first.CopyTo(patch,edge);
            byte[] final=patch.ToArray();
            Array.Clear(final,cut,final.Length-cut);
            last.CopyTo(final,edge+WorkspaceData.Page);
            final[^1]=68;
            byte[] trim=new byte[2*Bs+31];

            static void Check(Lab lab,FileContext file,byte[] want)
            {
                var bytes=new byte[want.Length];
                Require(lab.Get(file,bytes,out uint got)==0 && got==want.Length &&
                    bytes.SequenceEqual(want),"sparse callback bytes");
            }

            ImageResult saved;
            using(var writer=new Durable(source,output))
            using(var lab=new Lab(writer.Binding.Source.View,log,barrier:true,
                identity:writer.Binding.Identity,imageAttributes:true))
            {
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var file=lab.Open(from);
                Check(lab,file,body);
                Require(lab.Put(file,first,edge)==0 && lab.Fs.Flush(file.Node,file.Desc,out _)==0 &&
                    writer.Xid==3 && writer.JournalPages==2 && !File.Exists(output),
                    "write across two hole windows "+lab.Counters.LastError);
                Check(lab,file,patch);
                Require(lab.Fs.SetFileSize(file.Node,file.Desc,cut,false,out _)==0 &&
                    lab.Fs.SetFileSize(file.Node,file.Desc,HoleLength,false,out _)==0,
                    "truncate inside data and grow back into holes");
                Check(lab,file,patch[..cut].Concat(new byte[HoleLength-cut]).ToArray());
                Require(lab.Put(file,last,edge+WorkspaceData.Page)==0 && lab.Put(file,[68],HoleLength-1)==0 &&
                    lab.Fs.Rename(file.Node,file.Desc,from,to,false)==0,"write and rename sparse file");
                Check(lab,file,final);
                lab.Close(file);
                var renamed=lab.Open(to);
                Check(lab,renamed,final);
                lab.Close(renamed);
                Require(lab.Fs.Drain() && writer.Xid==4 && lab.Stops==0,
                    "release sparse edit "+lab.Counters.LastError);
                saved=writer.Commit();
            }
            var replay=Replay(saved,source,log,output,"replay.apfs");
            Require(saved.SourceSha256==original && new ExistingVolume(File.ReadAllBytes(output)).DataPages==6 &&
                new ExistingVolume(File.ReadAllBytes(Leaf("replay.apfs"))).DataPages==6,
                "back only the six data pages");
            Verify(output,(4,"a.bin",final),(3,HoleFile,patch),(2,HoleFile,body));
            Verify(Leaf("replay.apfs"),(3,"a.bin",final),(2,HoleFile,body));

            ImageResult removed;
            using(var writer=new Durable(output,clean))
            using(var lab=new Lab(writer.Binding.Source.View,second,barrier:true,
                identity:writer.Binding.Identity,imageAttributes:true))
            {
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var file=lab.Open(to);
                Check(lab,file,final);
                Require(lab.Fs.SetFileSize(file.Node,file.Desc,(ulong)trim.Length,false,out _)==0 &&
                    lab.Fs.Flush(null!,null!,out _)==0 && writer.Xid==5 && writer.JournalPages==0,
                    "release all real pages and keep a hole "+lab.Counters.LastError);
                Check(lab,file,trim);
                Require(lab.Fs.CanDelete(file.Node,file.Desc,to)==0,"delete all-hole stream");
                lab.Close(file,CleanupDelete);
                Require(lab.Fs.Drain() && writer.Xid==6 && lab.Stops==0,"remove final hole");
                removed=writer.Commit();
            }
            var dropped=Replay(removed,output,second,clean,"dropped.apfs");
            Verify(clean,(6,"a.bin",null),(5,"a.bin",trim),(4,"a.bin",final));
            Verify(Leaf("dropped.apfs"),(5,"a.bin",null),(4,"a.bin",final));
            Require(original==CopyHash(source) && saved.Sha256==CopyHash(output),"prior inputs unchanged");
            Console.WriteLine($"HOLESESSION  {Path.GetFileName(root)} {original} {saved.WorkspaceSha256} "+
                $"{saved.Sha256} {replay.Sha256} {removed.WorkspaceSha256} {removed.Sha256} {dropped.Sha256}");

            ImageResult Replay(ImageResult receipt,string input,string journal,string published,string target)
            {
                var copy=NativeImages.SaveRevision(input,journal,Leaf(target),receipt.WorkspaceSha256!);
                Require(receipt.WorkspaceSha256==CopyHash(journal) && receipt.SourceSha256==CopyHash(input) &&
                    receipt.Sha256==CopyHash(published) && copy.SourceSha256==receipt.SourceSha256 &&
                    copy.WorkspaceSha256==receipt.WorkspaceSha256 && copy.Sha256==CopyHash(Leaf(target)),
                    "saved and replayed sparse file digests");
                return copy;
            }

            static void Verify(string path,params (ulong Xid,string Name,byte[]? Bytes)[] expected)
            {
                using var source=new ImageSource(path);
                var box=new Container(source);
                Require(box.Log.IsEmpty && box.Checkpoints.Take(expected.Length).Select(p=>p.Xid)
                    .SequenceEqual(expected.Select(x=>x.Xid)),"sparse checkpoints");
                foreach(var (point,item) in box.Checkpoints.Zip(expected))
                {
                    var selected=box.Inspect(point);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(tree).Consistent && tree.Find(item.Name==HoleFile?"a.bin":HoleFile)==null &&
                        (item.Bytes==null?tree.Find(item.Name)==null:tree.Find(item.Name)?.ObjectId==16 &&
                         Contents(tree,item.Name).SequenceEqual(item.Bytes)),"sparse history "+point.Xid);
                }
            }
        }
    }
}
