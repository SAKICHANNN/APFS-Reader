using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using System.Text;
using static Fsp.FileSystemBase;
using static System.Buffers.Binary.BinaryPrimitives;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;
using Hints=Apfs.Mount.WindowsFileHints;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingTagTests(bool mixed=false)
    {
        MountRuntime.Prepare();
        int start=count;
        string root=ExistingScratch(mixed?"finder-hints-":"finder-tags-");
        foreach(bool binary in new[]{false,true})WorkspaceCalls.TaggedCopy(root,binary,mixed);
        WorkspaceCalls.ProtectedTags();
        Console.WriteLine($"PASS  {count-start} retained Finder tag checks");
    }

    static partial class WorkspaceCalls
    {
        static ImageTreeRecord Tag(ulong id,byte[] data,string name=FinderTags.AttributeName)
        {
            int size=Encoding.UTF8.GetByteCount(name)+1;
            var key=new byte[10+size];
            WriteUInt64LittleEndian(key,(4UL<<60)|id);
            WriteUInt16LittleEndian(key.AsSpan(8),checked((ushort)size));
            Encoding.UTF8.GetBytes(name,key.AsSpan(10));
            var value=new byte[4+data.Length];
            WriteUInt16LittleEndian(value,2);
            WriteUInt16LittleEndian(value.AsSpan(2),checked((ushort)data.Length));
            data.CopyTo(value,4);
            return new(key,value);
        }

        static byte[] Labels(bool binary,bool folder)
        {
            // Independent binary plist samples from Python plistlib.
            if(binary)return Convert.FromHexString(folder?
                "62706C6973743030A10158466F6C6465720A35080A0000000000000101000000000000000200000000000000000000000000000013":
                "62706C6973743030A20102554963650A346465C5884C000A0032080B11000000000000010100000000000000030000000000000000000000000000001A");
            string body=folder?"<string>Folder\n5</string>":"<string>Ice\n4</string><string>旅行\n2</string>";
            return Encoding.UTF8.GetBytes($"<plist version=\"1.0\"><array>{body}</array></plist>");
        }

        internal static void ProtectedTags()
        {
            var sample=Labels(true,false);
            var name=new ExistingVolume.Location(17,16,"item");
            foreach(var other in new[]{
                Tag(17,[1,2,3]),Tag(17,sample[..^1]),Tag(17,"<plist/>"u8.ToArray()),
                Tag(17,sample,FinderTags.AttributeName+"X"),Tag(17,sample,"com.apple.ResourceFork"),
                Tag(17,sample,"com.apple.quarantine")})
            {
                var source=new ExistingVolume(AttributeSample(17,_=>{},other));
                Reject<InvalidDataException>(()=>new ExistingVolume.Revision(source,17,[8],ExistingStamp),
                    "unknown or malformed attribute forbids data changes");
                Reject<InvalidDataException>(()=>ExistingVolume.Revision.Move(source,name,2,"other",ExistingStamp),
                    "unknown or malformed attribute forbids rename");
                Reject<InvalidDataException>(()=>ExistingVolume.Revision.Delete(source,name,ExistingStamp),
                    "unknown or malformed attribute forbids deletion");
                Require(Contents(source.View,"folder/item") is [1,2,3],"unchanged protected file");
            }
            var extra=Tag(17,sample,"org.example.extra");
            var mixed=new ExistingVolume(AttributeSample(17,_=>{},Tag(17,sample),extra));
            Reject<InvalidDataException>(()=>new ExistingVolume.Revision(mixed,17,[9],ExistingStamp),
                "tag does not authorize a second attribute");
            var valid=new ExistingVolume(AttributeSample(17,_=>{},Tag(17,sample)));
            Reject<InvalidDataException>(()=>ExistingVolume.Revision.Delete(valid,name,ExistingStamp),
                "tagged inode cannot be dropped by a numeric edit");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void TaggedCopy(string root,bool binary,bool mixed)
        {
            var parent=Labels(!binary,true);
            var labels=Labels(binary,false);
            byte[] raw=AttributeSample(17,_=>{},Tag(16,parent),Tag(17,labels));
            string kind=binary?"binary":"xml",prefix=Path.Combine(root,kind);
            string input=prefix+"-source.apfs",output=prefix+"-saved.apfs",journal=prefix+".apfswork";
            string replay=prefix+"-replayed.apfs";
            WriteSeed(input,raw);
            string original=CopyHash(input);
            const string from=@"\folder\item",to=@"\film.bin";
            var body=ExistingBody(31,65539);
            string digest;
            ulong first;
            using(var owner=new Durable(input,output))
            using(var lab=new Lab(owner.Binding.Source.View,journal,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                first=owner.Xid;
                var file=lab.Open(from);
                Require(lab.Fs.Open(from,OnClose,Edit,out _,out _,out _,out _)==STATUS_NOT_SUPPORTED &&
                    lab.Fs.CanDelete(file.Node,file.Desc,from)==STATUS_NOT_SUPPORTED &&
                    lab.Log.Generation==0 && owner.Transferred==0,"refuse deletion before append");
                var folder=lab.Open(@"\folder");
                void Set(FileContext item,uint value)
                {
                    Require(lab.Fs.SetBasicInfo(item.Node,item.Desc,value,0,0,0,0,out var info)==0 &&
                        (info.FileAttributes&Hints.Mask)==(value&Hints.Mask),"update hints beside Finder tags");
                }
                if(mixed)
                {
                    long initial=lab.Tree.AdmissionSpace!.Value.RemainingBytes;
                    Set(folder,Hints.SystemFile|Hints.NotIndexed);
                    Set(file,Hints.Temporary|Hints.NotIndexed);
                    Require(lab.Tree.AdmissionSpace!.Value.RemainingBytes==initial-8192,"both records charged");
                }
                Require(lab.Put(file,body)==0 && lab.Fs.Flush(file.Node,file.Desc,out _)==0 &&
                    owner.Xid==first+1,"save new data with original labels "+lab.Counters.LastError);
                long generation=lab.Log.Generation;
                Set(file,Hints.NotIndexed);
                Set(mixed?folder:file,WorkspaceTree.Normal);
                Require(lab.Log.Generation==generation+2 &&
                    lab.Fs.CanDelete(file.Node,file.Desc,from)==STATUS_NOT_SUPPORTED,
                    "changing a hint does not permit dropping Finder tags");
                Require(lab.Fs.Rename(file.Node,file.Desc,from,to,false)==0,"move tagged file");
                lab.Close(file);
                Require(lab.Fs.CanDelete(folder.Node,folder.Desc,@"\folder")==STATUS_NOT_SUPPORTED &&
                    lab.Fs.Rename(folder.Node,folder.Desc,@"\folder",@"\photos",false)==0,
                    "keep empty tagged directory and permit rename");
                lab.Close(folder);
                var temp=lab.New(@"\draft");
                generation=lab.Log.Generation;
                Require(lab.Fs.Rename(temp.Node,temp.Desc,@"\draft",to,true)==STATUS_NOT_SUPPORTED &&
                    generation==lab.Log.Generation,"block a temporary replacement of tagged data");
                lab.Close(temp,CleanupDelete);
                Require(lab.Fs.Drain() && lab.Stops==0 && owner.Xid==first+2,"final tagged checkpoint");
                digest=lab.Log.Fingerprint!;
                owner.Commit();
            }

            void Verify(Catalog view,bool moved,bool written)
            {
                string folder=moved?"photos":"folder",name=moved?"film.bin":"folder/item";
                foreach(string path in new[]{folder,name})
                {
                    var item=view.Find(path)!;
                    var attr=item.Attributes.Single(a=>a.Name==FinderTags.AttributeName);
                    var data=new byte[checked((int)attr.Length)];
                    view.Read(item,0,data,attr);
                    var tags=FinderTags.Read(view,item)!;
                    bool directory=path==folder;
                    uint expected=!mixed || !written?0:directory?
                        (moved?0:Hints.SystemFile|Hints.NotIndexed):moved?Hints.NotIndexed:Hints.NotIndexed|Hints.Temporary;
                    Require(item.Attributes.Count==(expected==0?1:2) && item.Attributes.All(a=>a.IsPlainEmbedded) &&
                        Hints.ReadExisting(view,item)==expected && Hints.Read(view,item)==0,
                        "existing hints and strict standalone projection");
                    Reject<OperationCanceledException>(()=>Hints.ReadExisting(view,item,new(true)),"cancel paired read");
                    Require(item.ObjectId==(directory?16UL:17UL) && attr.Name==FinderTags.AttributeName &&
                        data.SequenceEqual(directory?parent:labels) && tags.Select(t=>t.Raw).SequenceEqual(
                            directory?new[]{"Folder\n5"}:new[]{"Ice\n4","旅行\n2"}),"exact label bytes and names");
                }
                Require(Contents(view,name).SequenceEqual(written?body:new byte[]{1,2,3}) &&
                    view.Root.Descendants().Count()==2,"tagged data and paths");
            }

            using(var file=new ImageSource(output))
            {
                var box=new Container(file);
                Require(box.Checkpoints.Take(3).Select(x=>x.Xid).SequenceEqual(new[]{first+2,first+1,first}),
                    "three versions of the tagged file");
                foreach(var point in box.Checkpoints.Take(3))
                {
                    var selected=box.Inspect(point);
                    var view=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(view).Consistent,"tag allocation");
                    Verify(view,point.Xid==first+2,point.Xid!=first);
                }
            }
            var result=NativeImages.SaveRevision(input,journal,replay,digest);
            Verify(new ExistingVolume(File.ReadAllBytes(replay)).View,true,true);
            Require(result.SourceSha256==original && result.WorkspaceSha256==digest && original==CopyHash(input) &&
                CopyHash(journal)==digest && CopyHash(replay)==result.Sha256,"tagged replay receipts");
            string more="";
            if(mixed)
            {
                ImageResult receipt;
                using(var next=new Durable(output,prefix+"-cleared.apfs"))
                using(var lab=new Lab(next.Binding.Source.View,prefix+"-clear.apfswork",barrier:true,
                    identity:next.Binding.Identity,imageAttributes:true))
                {
                    next.Attach(lab.Tree,lab.File);
                    lab.Barrier=next.Flush;
                    var item=lab.Open(to);
                    Require(lab.Fs.GetFileInfo(item.Node,item.Desc,out var info)==0 &&
                        (info.FileAttributes&Hints.Mask)==Hints.NotIndexed &&
                        lab.Fs.SetBasicInfo(item.Node,item.Desc,WorkspaceTree.Normal,0,0,0,0,out _)==0 &&
                        lab.Fs.CanDelete(item.Node,item.Desc,to)==STATUS_NOT_SUPPORTED,"reopen and clear hint only");
                    lab.Close(item);
                    Require(lab.Fs.Drain() && next.Xid==first+3 && lab.Stops==0,"clear after reopening");
                    receipt=next.Commit();
                }
                Require(receipt.WorkspaceSha256==CopyHash(prefix+"-clear.apfswork") &&
                    receipt.Sha256==CopyHash(prefix+"-cleared.apfs") && receipt.SourceSha256==CopyHash(output),
                    "reopened copy and second journal receipts");
                more=$" {receipt.WorkspaceSha256} {receipt.Sha256}";
                var clear=new ExistingVolume(File.ReadAllBytes(prefix+"-cleared.apfs")).View;
                var entry=clear.Find("film.bin")!;
                Require(entry.Attributes is [{Name:FinderTags.AttributeName}] &&
                    FinderTags.Read(clear,entry)!.Count==2 && Contents(clear,"film.bin").SequenceEqual(body),
                    "only the two original labels remain");
            }
            Console.WriteLine($"TAGS  {Path.GetFileName(root)} {kind} {first} {original} {digest} {CopyHash(output)} {result.Sha256}{more}");
        }
    }
}
