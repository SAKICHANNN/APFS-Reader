using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingSessionTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string root=ExistingScratch("session-");
        foreach(bool fold in new[]{false,true})WorkspaceCalls.LiveExisting(root,fold);
        Console.WriteLine($"PASS  {count-start} durable existing-volume callback checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void LiveExisting(string root,bool fold)
        {
            string profile=fold?"folded":"sensitive";
            string PathFor(string leaf)=>Path.Combine(root,profile+"-"+leaf);
            string input=PathFor("input.apfs"),output=PathFor("saved.apfs"),journal=PathFor("saved.apfswork");
            byte[] seed=ExistingFixture(fold);
            WriteSeed(input,seed);
            static string Digest(string file)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            static Lab Start(Durable writer,string log)
            {
                var lab=new Lab(writer.Binding.Source.View,log,barrier:true,
                    identity:writer.Binding.Identity,imageAttributes:true);
                try
                {
                    writer.Attach(lab.Tree,lab.File);
                    lab.Barrier=writer.Flush;
                    return lab;
                }
                catch{lab.Dispose();throw;}
            }

            byte[] first=ExistingBody(1,8193),second=first.ToArray();
            second[4095]^=1;
            second[4096]^=1;
            ImageResult result;
            using(var writer=new Durable(input,output))
            using(var lab=Start(writer,journal))
            {
                var linked=lab.Open(@"\hardlink");
                var other=lab.Open(@"\dir\file");
                var folder=lab.New(@"\Reports",options:Directory);
                var item=lab.New(@"\Reports\draft");
                Require(lab.Put(linked,first)==0 && lab.Put(item,[5,8])==0,"write initial pair");
                long generation=lab.Tree.Generation;
                Require(!lab.Fs.Drain() && writer.Transferred==0,"busy drain writes nothing");
                Require(lab.Fs.Flush(linked.Node,linked.Desc,out _)==0 &&
                    writer.Xid==5 && writer.Generation==generation && !File.Exists(output),
                    "file flush stored one private update "+lab.Counters.LastError);
                Require(writer.JournalPages==4,"committed payload stored in pinned journal");
                long before=writer.Transferred;
                Require(before is >0 and <(128<<10) && lab.Fs.Flush(null!,null!,out _)==0 &&
                    writer.Xid==5 && writer.Transferred==before,"unchanged flush verifies without a new checkpoint");
                Require(lab.Put(other,second[4095..4097],4095)==0 && lab.Bytes(linked).SequenceEqual(second),
                    "write across pages through the other link");
                var replacement=lab.New(@"\Reports\replacement");
                Require(lab.Put(replacement,[13,21,34])==0 &&
                    lab.Fs.Rename(replacement.Node,replacement.Desc,@"\Reports\replacement",@"\Reports\draft",true)==0,
                    "save through a temporary name");
                lab.Close(item,CleanupDelete);
                Require(lab.Fs.Flush(null!,null!,out _)==0 && writer.Xid==6 &&
                    writer.Transferred>before && writer.Transferred<before+(128<<10),
                    "volume flush advances checkpoint "+lab.Counters.LastError);
                Require(writer.JournalPages==7,"retained and current data both bound to log records");
                lab.Close(linked);
                lab.Close(other);
                lab.Close(folder);
                Require(lab.Put(replacement,[55],end:true)==0,"late append");
                lab.Close(replacement);
                Require(!lab.Fs.DrainRevision(default,writer.Generation) && !File.Exists(output),"stale drain");
                Require(lab.Fs.Drain() && writer.Xid==7 && lab.Tree.PublicationDrained(writer.Generation) &&
                    lab.Stops==0 && !File.Exists(output),"final native update remains private");
                Require(lab.Fs.Flush(null!,null!,out _)==STATUS_DEVICE_NOT_CONNECTED,
                    "no late callbacks after successful drain");
                result=writer.Commit();
                Require(result.Generation==lab.Tree.Generation && result.WorkspaceSha256==lab.Log.Fingerprint &&
                    result.SourceSha256==writer.Binding.Sha256 && result.VolumeId==writer.Binding.Source.Volume.Uuid,
                    "saved receipt binds all three files");
                Reject<InvalidDataException>(()=>writer.Commit(),"one release only");
            }

            Require(result.Sha256==Digest(output) && result.WorkspaceSha256==Digest(journal) &&
                result.SourceSha256==Digest(input),"independent stored digests");
            using(var file=new ImageSource(output))
            {
                var box=new Container(file);
                Require(box.Log.IsEmpty && box.Checkpoints.Select(p=>p.Xid).SequenceEqual(new ulong[]{7,6,5}),
                    "recover all callback checkpoints");
                foreach(var checkpoint in box.Checkpoints)
                {
                    var selection=box.Inspect(checkpoint);
                    var tree=selection.Read(selection.Volumes.Single());
                    byte[] want=checkpoint.Xid switch{5=>[5,8],6=>[13,21,34],_=>[13,21,34,55]};
                    Require(selection.CheckSpace(tree).Consistent && Contents(tree,"Reports/draft").SequenceEqual(want) &&
                        tree.Find("Reports/replacement")==null,"recover the right publication");
                    foreach(string path in new[]{"hardlink","dir/file"})
                        Require(Contents(tree,path).SequenceEqual(checkpoint.Xid==5?first:second),"both saved aliases");
                }
            }
            Console.WriteLine($"SESSION  {Path.GetFileName(root)} {profile} {result.SourceSha256} "+
                $"{result.WorkspaceSha256} {result.Sha256} {result.Generation}");

            if(fold)return;
            foreach(string kind in new[]{"abandon","failed-close","journal","canceled","source","reenter"})
            {
                string name=PathFor(kind+".apfs"),log=PathFor(kind+".apfswork");
                string partial;
                using(var writer=new Durable(input,name))
                using(var lab=Start(writer,log))
                {
                    partial=writer.PartialPath;
                    var h=lab.Open(@"\empty");
                    Require(lab.Put(h,[7,8,9])==0 && lab.Fs.Flush(h.Node,h.Desc,out _)==0 &&
                        writer.Xid==5,"stable first flush");
                    lab.Close(h);
                    switch(kind)
                    {
                        case "failed-close":
                            lab.Barrier=last=>
                            {
                                writer.Flush(last);
                                if(last)throw new IOException("failure after final native checkpoint");
                            };
                            Reject<IOException>(()=>lab.Fs.Drain(),"failed final barrier");
                            Require(!lab.Tree.PublicationDrained(writer.Generation),"no late drain proof");
                            Reject<InvalidDataException>(()=>writer.Commit(),"failed dispatch cannot publish");
                            break;
                        case "journal":
                            Require(lab.Fs.Drain(),"drain before journal fault");
                            lab.File.FailRead=true;
                            Reject<IOException>(()=>writer.Commit(),"journal cannot be checked");
                            break;
                        case "canceled":
                            Require(lab.Fs.Drain(),"drain before cancellation");
                            Reject<OperationCanceledException>(()=>writer.Commit(new(true)),"canceled release");
                            break;
                        case "source":
                            Require(lab.Fs.Drain(),"drain before source fault");
                            lab.Tree.Catalog.Invalidate(new IOException("synthetic loss"));
                            Reject<InvalidDataException>(()=>writer.Commit(),"lost source cannot publish");
                            break;
                        case "reenter":
                            Require(lab.Fs.Drain(),"drain before recursive check");
                            lab.File.BeforeRead=()=>
                            {
                                lab.File.BeforeRead=null;
                                Reject<InvalidDataException>(()=>writer.Flush(false),"nested flush");
                            };
                            Reject<InvalidOperationException>(()=>writer.Commit(),"nested access stops release");
                            Require(lab.File.BeforeRead==null,"nested callback ran");
                            break;
                    }
                }
                Require(!File.Exists(name) && File.Exists(partial),"private output on "+kind);
                if(kind=="abandon")
                {
                    PublishedHistory(File.ReadAllBytes(partial),5,new(){{5,[7,8,9]}},["empty"]);
                    var recovered=NativeImages.SaveRevision(input,log,PathFor("replayed.apfs"),Digest(log));
                    ReviewAbandoned(input,log,journal,partial,PathFor("reviewed.apfs"),recovered);
                    using var saved=new ImageSource(recovered.Path);
                    Require(Contents(Open(saved),"empty") is [7,8,9],"journal survives abandoned image");
                }
            }
            Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(seed),"source preserved after failure cases");
        }
    }
}
