using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingBacking()
    {
        MountRuntime.Prepare();
        int before=count;
        WorkspaceCalls.Backing(ExistingScratch("backing-"));
        Console.WriteLine($"PASS  {count-before} committed journal backing checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void Backing(string folder)
        {
            string PathFor(string name)=>Path.Combine(folder,name);
            string source=PathFor("original.apfs"),output=PathFor("copy.apfs"),log=PathFor("copy.apfswork");
            WriteSeed(source,ExistingFixture(false));
            static Lab Begin(Durable writer,string path)
            {
                var lab=new Lab(writer.Binding.Source.View,path,barrier:true,
                    identity:writer.Binding.Identity,imageAttributes:true);
                try
                {
                    writer.Attach(lab.Tree,lab.File);
                    lab.Barrier=writer.Flush;
                    return lab;
                }
                catch{lab.Dispose();throw;}
            }

            var versions=new Dictionary<ulong,byte[]>();
            const int size=308547;
            ImageResult result;
            int high=0;
            using(var writer=new Durable(source,output))
            using(var lab=Begin(writer,log))
            {
                var f=lab.Open(@"\empty");
                long last=0;
                for(int i=5;i<=16;i++)
                {
                    var bytes=ExistingBody(i,size);
                    for(int at=0;at<size;at+=65536)
                        Require(lab.Put(f,bytes[at..Math.Min(size,at+65536)],(ulong)at)==0,"journal window");
                    Require(lab.Fs.Flush(f.Node,f.Desc,out _)==0 && writer.Xid==(ulong)i &&
                        writer.Transferred>last && lab.Stops==0,"repeated replacement "+lab.Counters.LastError);
                    last=writer.Transferred;
                    high=Math.Max(high,writer.JournalPages);
                    Require(writer.JournalPages>=Math.Min(i-4,3)*((size+4095)/4096),"live and retired records");
                    if(i==16)versions[16]=bytes;
                }
                Require(high>=4*((size+4095)/4096),"retirement is covered before page reuse");
                var trimmed=versions[16][..70003];
                Array.Resize(ref trimmed,201114);
                trimmed[^1]=109;
                Require(lab.Fs.SetFileSize(f.Node,f.Desc,70003,false,out _)==0 &&
                    lab.Put(f,[109],201113)==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                    writer.Xid==17 && lab.Bytes(f).SequenceEqual(trimmed),"partial record and zero extension");
                versions[17]=trimmed;
                var sparse=new byte[196711];
                sparse[^1]=122;
                Require(lab.Fs.SetFileSize(f.Node,f.Desc,0,false,out _)==0 &&
                    lab.Put(f,[122],196710)==0 && lab.Bytes(f).SequenceEqual(sparse),"new sparse tail");
                lab.Close(f);
                Require(lab.Fs.Drain() && writer.Xid==18 && !File.Exists(output),"journal-backed drain");
                versions[18]=sparse;
                result=writer.Commit();
            }
            Require(CopyHash(source)==result.SourceSha256 && CopyHash(log)==result.WorkspaceSha256 &&
                CopyHash(output)==result.Sha256,"reopen all three files");
            using(var saved=new ImageSource(output))
            {
                var box=new Container(saved);
                Require(box.Checkpoints.Select(x=>x.Xid).SequenceEqual(new ulong[]{18,17,16}),"history rotation");
                foreach(var cp in box.Checkpoints)
                {
                    var selected=box.Inspect(cp);
                    var tree=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(tree).Consistent && Contents(tree,"empty").SequenceEqual(versions[cp.Xid]),
                        "history after closing the journal");
                }
            }

            // Only the returned read buffer is altered. Keep the original
            // journal intact to verify the failure is isolated to this owner.
            string bad=PathFor("fault.apfs"),changes=PathFor("fault.apfswork");
            string partial,receipt;
            using(var writer=new Durable(source,bad))
            using(var lab=Begin(writer,changes))
            {
                partial=writer.PartialPath;
                var item=lab.Open(@"\empty");
                Require(lab.Put(item,ExistingBody(19,65536))==0 && lab.Put(item,[17],65536)==0 &&
                    lab.Fs.Flush(null!,null!,out _)==0,"old log record");
                var node=(WorkspaceTree.Node)item.Node;
                long old=node.Info.Data!.PageIndex[0].Offset;
                Require(lab.Put(item,ExistingBody(20,65536))==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                    old!=node.Info.Data.PageIndex[0].Offset,"superseded record");
                receipt=lab.Log.Fingerprint!;
                long before=writer.Transferred;
                lab.File.DamageRecord=old;
                Reject<InvalidDataException>(()=>writer.Flush(false),"retained record read fault");
                Require(lab.File.Damaged==1 && writer.Transferred==before && lab.Log.Faulted,
                    "digest failure before any transfer");
                Reject<InvalidDataException>(()=>writer.Commit(),"no release after log fault");
                lab.Close(item);
            }
            Require(!File.Exists(bad) && File.Exists(partial) && CopyHash(changes)==receipt &&
                CopyHash(source)==result.SourceSha256,"fault remains private and both recovery inputs survive");
            // Count the actual expired descriptors before this two-page
            // write. Damage only the returned bytes, once at transfer and
            // once during the separate post-flush readback.
            foreach(bool readback in new[]{false,true})
            {
                string phase=readback?"verify":"write";
                string destination=PathFor($"stopped-{phase}.apfs");
                string work=PathFor($"stopped-{phase}.apfswork");
                using(var writer=new Durable(source,destination))
                using(var lab=Begin(writer,work))
                {
                    int expire=writer.Binding.Source.ExpiringDescriptors.Length;
                    Require(expire>0,"distinguish transfer from preparation");
                    long faultAt=(expire+(readback?2:0))*4096L;
                    var handle=lab.Open(@"\empty");
                    Require(lab.Put(handle,ExistingBody(23,7169))==0,"two-page edit");
                    var chunk=((WorkspaceTree.Node)handle.Node).Info.Data!.PageIndex[0];
                    lab.Close(handle);
                    receipt=lab.Log.Fingerprint!;
                    lab.File.BeforeRead=()=>
                    {
                        if(writer.Transferred==faultAt)lab.File.DamageRecord=chunk.Offset;
                    };
                    Reject<InvalidDataException>(()=>writer.Flush(false),"fault at "+phase+" after "+faultAt+" bytes");
                    Require(writer.Transferred==faultAt && lab.File.Damaged==1 && lab.Log.Faulted,
                        "no later stage after a journal mismatch");
                    Reject<InvalidDataException>(()=>writer.Flush(true),"failed copy cannot resume");
                    Reject<InvalidDataException>(()=>writer.Commit(),"no rename of the failed copy");
                }
                Require(!File.Exists(destination) && CopyHash(work)==receipt && CopyHash(source)==result.SourceSha256,
                    "transfer fault preserves both inputs");
            }
            Console.WriteLine($"BACKING  {Path.GetFileName(folder)} {high} {result.SourceSha256} "+
                $"{result.WorkspaceSha256} {result.Sha256}");
        }
    }
}
