using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using static System.Buffers.Binary.BinaryPrimitives;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        internal static void ReadOnlyCopy(string root,bool fold)
        {
            const uint attr=WorkspaceTree.Hidden|WorkspaceTree.ReadOnly;
            const string path=@"\protected";
            string prefix=Path.Combine(root,fold?"fold":"case");
            string input=prefix+"-base.apfs",saved=prefix+"-locked.apfs",cleared=prefix+"-unlocked.apfs";
            string journal=prefix+"-locked.apfswork",next=prefix+"-unlocked.apfswork";
            var original=ExistingFixture(fold);
            string seal;
            using(var owner=new Durable(input,saved))
            using(var lab=new Lab(owner.Binding.Source.View,journal,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var creator=lab.New(path,attr);
                var link=lab.Open(@"\hardlink");
                var other=lab.New(@"\replacement");
                Require(lab.Put(creator,[5,6])==0 && lab.Fs.SetBasicInfo(link.Node,link.Desc,
                    WorkspaceTree.ReadOnly,0,0,0,0,out _)==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                    owner.Xid==5,"creator and shared read-only checkpoint "+lab.Counters.LastError);
                long generation=lab.Log.Generation,bytes=lab.File.Length;
                foreach(string name in new[]{path,@"\hardlink",@"\dir\file"})
                    Require(lab.Fs.Open(name,0,Edit,out _,out _,out _,out _)==STATUS_ACCESS_DENIED,
                        "new writer to protected name");
                Require(lab.Fs.CanDelete(creator.Node,creator.Desc,path)==STATUS_ACCESS_DENIED &&
                    lab.Fs.SetDelete(creator.Node,creator.Desc,path,true)==STATUS_ACCESS_DENIED &&
                    lab.Fs.Rename(other.Node,other.Desc,@"\replacement",path,true)==STATUS_ACCESS_DENIED,
                    "cannot delete or replace read-only target");
                Require(lab.Fs.Create(@"\bad",Directory,Edit,attr,[],0,out _,out _,out _,out _)==
                    STATUS_NOT_SUPPORTED && lab.Log.Generation==generation && lab.File.Length==bytes,
                    "folder permissions refused without a journal append");
                Require(lab.Put(creator,[7,8],2)==0 && lab.Put(link,[99],1)==0,
                    "previously granted handles finish after checkpoint");
                lab.Close(creator,CleanupSetArchiveBit);
                lab.Close(link);
                lab.Close(other,CleanupDelete);
                Require(lab.Fs.Drain() && owner.Xid==6 && lab.Stops==0,"drain read-only copy");
                seal=lab.Log.Fingerprint!;
                owner.Commit();
            }

            static void Check(ExistingVolume copy,bool locked)
            {
                ushort mode=locked?WorkspaceTree.ReadOnlyFileMode:(ushort)0x81a4;
                foreach(string name in new[]{"protected","hardlink","dir/file"})
                    Require(copy.View.Find(name)?.Inode?.Mode==mode,"expected mode on "+name);
                Require(copy.View.Find("protected")!.Inode!.IsHidden &&
                    Contents(copy.View,"protected").SequenceEqual(locked?new byte[]{5,6,7,8}:[5,6,7,8,9]) &&
                    Contents(copy.View,"hardlink")[1]==99 && Contents(copy.View,"dir/file")[1]==99 &&
                    copy.View.Find("replacement")==null,"correct data, hints and names");
            }

            static void Replay(byte[] original,string journal,string seal,bool locked)
            {
                var source=new ExistingVolume(original);
                string id=source.WorkspaceId();
                using var file=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None);
                using var log=new WorkspaceLog(file,id,false);
                var receipt=WorkspaceReceipt.Capture(log,file,id,seal);
                Check(ExistingVolume.Editor.Rebuild(source,log,receipt),locked);
            }

            Replay(original,journal,seal,true);
            byte[] protectedBytes=File.ReadAllBytes(saved);
            using(var owner=new Durable(saved,cleared))
            using(var lab=new Lab(owner.Binding.Source.View,next,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                var source=owner.Binding.Source;
                Check(source,true);
                ulong number=source.View.Find("protected")!.ObjectId;
                Reject<InvalidDataException>(()=>new ExistingVolume.Revision(source,number,[0],ExistingStamp),
                    "unbound ID has no write grant");
                Reject<InvalidDataException>(()=>ExistingVolume.Revision.Delete(source,new(number,2,"protected"),
                    ExistingStamp),"unbound ID has no deletion grant");
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var read=lab.Open(path,R);
                Require(lab.Fs.SetBasicInfo(read.Node,read.Desc,WorkspaceTree.Normal,0,0,0,0,out _)
                    ==STATUS_ACCESS_DENIED && lab.Log.Generation==0,"read handle cannot change permissions");
                lab.Close(read);
                foreach(string name in new[]{path,@"\dir\file"})
                {
                    var handle=lab.Open(name,Attr);
                    uint flags=name==path?WorkspaceTree.Hidden:WorkspaceTree.Normal;
                    Require(lab.Fs.SetBasicInfo(handle.Node,handle.Desc,flags,0,0,0,0,out _)==0,
                        "clear ReadOnly with attribute access");
                    lab.Close(handle);
                }
                var write=lab.Open(path);
                Require(lab.Put(write,[9],end:true)==0,"write after explicit clear before flush");
                lab.Close(write);
                Require(lab.Fs.Drain() && owner.Xid==7 && lab.Stops==0,"drain writable copy");
                seal=lab.Log.Fingerprint!;
                owner.Commit();
            }
            Replay(protectedBytes,next,seal,false);
            Check(new ExistingVolume(File.ReadAllBytes(cleared)),false);
            Require(File.ReadAllBytes(input).SequenceEqual(original) && File.ReadAllBytes(saved).SequenceEqual(protectedBytes),
                "both read-only sources preserved");
        }

        internal static void NonstandardModes(string root)
        {
            foreach(ushort mode in new ushort[]{0x8180,0x81ed,0x81b4,0x816d,0x89a4})
            {
                var data=AttributeSample(17,p=>WriteUInt16LittleEndian(p.AsSpan(80),mode));
                string prefix=Path.Combine(root,"permission-"+mode);
                WriteSeed(prefix+".apfs",data);
                using var owner=new Durable(prefix+".apfs",prefix+"-unused.apfs");
                using var lab=new Lab(owner.Binding.Source.View,prefix+".apfswork",barrier:true,
                    identity:owner.Binding.Identity,imageAttributes:true);
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var file=lab.Open(@"\folder\item",Attr);
                Require(lab.Fs.SetBasicInfo(file.Node,file.Desc,WorkspaceTree.ReadOnly,0,0,0,0,out _)
                    ==STATUS_NOT_SUPPORTED && lab.Log.Generation==0 && owner.Transferred==0 &&
                    owner.Binding.Source.View.Find("folder/item")?.Inode?.Mode==mode,
                    "reject lossy conversion of mode "+mode);
                lab.Close(file);
            }
        }
    }
}
