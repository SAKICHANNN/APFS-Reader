using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingHoleGrowth(bool capacity)
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline hole growth");
        MountRuntime.Prepare();
        int start=count;
        if(capacity)WorkspaceCalls.HoleCapacity(ExistingScratch("hole-capacity-"));
        else WorkspaceCalls.GrowHoles(ExistingScratch("hole-growth-"));
        Console.WriteLine($"PASS  {count-start} sparse growth checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void HoleCapacity(string root)
        {
            const int pages=1024;
            string Leaf(string leaf)=>Path.Combine(root,leaf);
            string input=Leaf("source.apfs"),output=Leaf("saved.apfs"),log=Leaf("saved.apfswork");
            string replay=Leaf("replay.apfs");
            WriteSeed(input,HoleSource(pages:pages));
            string original=CopyHash(input);
            var initial=HoleBody(pages);
            byte[] first=initial.ToArray();
            first[3*Bs+1]=91;
            byte[] final=first.ToArray();
            final[^1]=77;
            ImageResult receipt;
            using(var writer=new Durable(input,output))
            using(var lab=new Lab(writer.Binding.Source.View,log,barrier:true,
                identity:writer.Binding.Identity,imageAttributes:true))
            {
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var file=lab.Open(@"\holes.bin");
                long Room()=>lab.Tree.AdmissionSpace!.Value.RemainingBytes;
                long free=Room();
                Require(writer.Binding.Source.DataPages==1 && free>2<<20 && free<initial.Length,
                    "logical file larger than the available data budget");
                long generation=lab.Tree.Generation;
                Require(lab.Fs.SetFileSize(file.Node,file.Desc,(4UL<<20)+1,false,out _)==
                    Fsp.FileSystemBase.STATUS_DISK_FULL && lab.Tree.Generation==generation &&
                    Room()==free && writer.Transferred==0,"reject growth beyond image capacity before append");
                Require(lab.Put(file,[91],3*Bs+1)==0 && Room()==free-WorkspaceData.Page &&
                    lab.Bytes(file).SequenceEqual(first),"accept a single-window change to a sparse file");
                int status=lab.Fs.Flush(file.Node,file.Desc,out _);
                Require(status==0 && writer.Xid==3 && writer.JournalPages==1 && !File.Exists(output),
                    $"save sparse prefix {status:X8} "+lab.Counters.LastError);
                Require(lab.Put(file,[77],(ulong)(final.Length-1))==0 &&
                    lab.Fs.Rename(file.Node,file.Desc,@"\holes.bin",@"\a.bin",false)==0 &&
                    lab.Bytes(file).SequenceEqual(final),"last byte and rename after the first save");
                lab.Close(file);
                Require(lab.Fs.Drain() && writer.Xid==4 && lab.Stops==0,
                    "release large sparse file "+lab.Counters.LastError);
                receipt=writer.Commit();
            }
            var rebuilt=NativeImages.SaveRevision(input,log,replay,receipt.WorkspaceSha256!);
            Require(original==CopyHash(input) && receipt.SourceSha256==original &&
                receipt.WorkspaceSha256==CopyHash(log) && receipt.Sha256==CopyHash(output) &&
                rebuilt.SourceSha256==original && rebuilt.WorkspaceSha256==receipt.WorkspaceSha256 &&
                rebuilt.Sha256==CopyHash(replay),"capacity test receipts");
            foreach(string path in new[]{output,replay})
            {
                var volume=new ExistingVolume(File.ReadAllBytes(path));
                Require(volume.DataPages==3 && Contents(volume.View,"a.bin").SequenceEqual(final),
                    "only three pages physically allocated");
            }
            using(var image=new ImageSource(output))
            {
                var box=new Container(image);
                foreach(var point in box.Checkpoints)
                {
                    var selected=box.Inspect(point);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(tree).Consistent && Contents(tree,point.Xid==4?"a.bin":HoleFile)
                        .SequenceEqual(point.Xid switch{4=>final,3=>first,2=>initial,_=>[]}),
                        "large sparse history");
                }
            }
            Console.WriteLine($"HOLECAP  {Path.GetFileName(root)} {original} {receipt.WorkspaceSha256} "+
                $"{receipt.Sha256} {rebuilt.Sha256}");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void GrowHoles(string root)
        {
            string Leaf(string name)=>Path.Combine(root,name);
            string source=Leaf("source.apfs"),output=Leaf("saved.apfs"),log=Leaf("saved.apfswork");
            const int cut=Bs+7,length=48*Bs+123;
            var original=ExistingBody(11,20*Bs+29);
            var sourceBytes=new VolumeTransaction(4,[new(2,HoleFile,original)]).Snapshot(PublicationStage.Clean);
            WriteSeed(source,sourceBytes);
            string input=CopyHash(source);
            byte[] intermediate=new byte[length],zeros=new byte[length];
            original.AsSpan(0,cut).CopyTo(intermediate);
            intermediate[32*Bs]=73;
            intermediate[32*Bs+1]=74;
            ImageResult saved;
            using(var writer=new Durable(source,output))
            using(var lab=new Lab(writer.Binding.Source.View,log,barrier:true,
                identity:writer.Binding.Identity,imageAttributes:true))
            {
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var file=lab.Open(@"\holes.bin");
                void Size(int n)
                {
                    Require(lab.Fs.SetFileSize(file.Node,file.Desc,(ulong)n,false,out var info)==0 &&
                        info.FileSize==(ulong)n,"resize sparse file");
                }

                Size(cut);
                Size(length);
                // Keep the explicitly written zero page separate from
                // missing pages and from the inherited partial page.
                Require(lab.Put(file,new byte[Bs],16*Bs)==0 && lab.Put(file,[73,74],32*Bs)==0 &&
                    lab.Bytes(file).SequenceEqual(intermediate) && lab.Fs.Flush(file.Node,file.Desc,out _)==0 &&
                    writer.Xid==3 && !File.Exists(output),"commit a short inherited prefix and new ranges");
                Size(0);
                Size(length);
                Require(lab.Bytes(file).SequenceEqual(zeros),"logical zeros after a second grow");
                lab.Close(file);
                Require(lab.Fs.Drain() && lab.Stops==0 && writer.Xid==4,"commit only holes");
                saved=writer.Commit();
            }

            string replay=Leaf("replay.apfs");
            var copy=NativeImages.SaveRevision(source,log,replay,saved.WorkspaceSha256!);
            Require(copy.WorkspaceSha256==CopyHash(log) && saved.WorkspaceSha256==copy.WorkspaceSha256 &&
                copy.SourceSha256==input && saved.SourceSha256==input && CopyHash(source)==input &&
                saved.Sha256==CopyHash(output) && copy.Sha256==CopyHash(replay),"growth file receipts");

            void Verify(string path,params (ulong Xid,byte[] Body,int[] Pages)[] cases)
            {
                using var image=new ImageSource(path);
                var box=new Container(image);
                Require(box.Log.IsEmpty && box.Checkpoints.Take(cases.Length).Select(p=>p.Xid)
                    .SequenceEqual(cases.Select(x=>x.Xid)),"growth generations");
                foreach(var (point,item) in box.Checkpoints.Zip(cases))
                {
                    var selected=box.Inspect(point);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(tree).Consistent && Contents(tree,HoleFile).SequenceEqual(item.Body),
                        "contents across implicit ranges");
                    var pages=((ExtentData)tree.Find(HoleFile)!.Data!).Parts.ToArray().Where(p=>p.Physical!=0)
                        .SelectMany(p=>Enumerable.Range((int)(p.Logical/Bs),(int)(p.Count/Bs))).ToArray();
                    Require(pages.SequenceEqual(item.Pages),$"XID {item.Xid} expected {item.Pages.Length} "+
                        $"physical pages, found {pages.Length}");
                }
            }

            Verify(output,(4,zeros,[]),(3,intermediate,[0,1,16,32]),(2,original,Enumerable.Range(0,21).ToArray()));
            Verify(replay,(3,zeros,[]),(2,original,Enumerable.Range(0,21).ToArray()));
            Console.WriteLine($"HOLEGROW  {Path.GetFileName(root)} {input} {saved.WorkspaceSha256} "+
                $"{saved.Sha256} {copy.Sha256}");
        }
    }
}
