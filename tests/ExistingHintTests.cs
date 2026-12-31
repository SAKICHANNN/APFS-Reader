using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;
using Hints=Apfs.Mount.WindowsFileHints;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingHintTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string root=ExistingScratch("hints-");
        foreach(bool fold in new[]{false,true})WorkspaceCalls.SaveDraft(root,fold);
        WorkspaceCalls.ForeignHints(root);
        Console.WriteLine($"HINTS  {Path.GetFileName(root)}");
        Console.WriteLine($"PASS  {count-start} detached temporary file checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void SaveDraft(string root,bool fold)
        {
            string prefix=Path.Combine(root,fold?"fold":"case");
            string input=prefix+"-base.apfs",draft=prefix+"-draft.apfs",saved=prefix+"-saved.apfs";
            string journal=prefix+"-draft.apfswork",next=prefix+"-saved.apfswork";
            const string name=@"\work\report.tmp";
            const uint temp=Hints.Temporary|Hints.NotIndexed,system=Hints.SystemFile;
            byte[] raw=ExistingFixture(fold),data=ExistingBody(28,65537);
            WriteSeed(input,raw);
            string seal;
            static void Set(Lab lab,FileContext item,uint attrs)=>
                Require(lab.Fs.SetBasicInfo(item.Node,item.Desc,attrs,0,0,0,0,out _)==0,
                    "set Windows hints "+lab.Counters.LastError);

            using(var owner=new Durable(input,draft))
            using(var lab=new Lab(owner.Binding.Source.View,journal,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                Require(lab.Fs.Create(@"\bad",Directory,Edit,Hints.Temporary,[],0,out _,out _,out _,out _)==
                    STATUS_NOT_SUPPORTED && lab.Log.Generation==0,"temporary applies only to regular files");
                var link=lab.Open(@"\hardlink");
                var target=lab.Open(@"\empty");
                long room=lab.Tree.AdmissionSpace!.Value.RemainingBytes;
                Set(lab,link,Hints.NotIndexed);
                Set(lab,target,system);
                Require(lab.Tree.AdmissionSpace!.Value.RemainingBytes==room-8192,
                    "charge each new inline record once");
                var folder=lab.New(@"\work",system|Hints.NotIndexed,Directory);
                var item=lab.New(name,temp|WorkspaceTree.Hidden);
                Require(lab.Put(item,data)==0 && lab.Fs.Flush(null!,null!,out _)==0 && owner.Xid==5,
                    "flush draft "+lab.Counters.LastError);
                var spare=lab.New(@"\work\spare.tmp",Hints.Temporary);
                lab.Close(spare);
                lab.Close(item);lab.Close(folder);lab.Close(link);lab.Close(target);
                Require(lab.Fs.Drain() && owner.Xid==6 && lab.Stops==0,"temporary alone does not delete a file");
                seal=lab.Log.Fingerprint!;
                owner.Commit();
            }

            void Check(ExistingVolume image,bool done)
            {
                var catalog=image.View;
                uint Bits(string path)
                {
                    var entry=catalog.Find(path)!;
                    var flags=Hints.Read(catalog,entry);
                    Require(entry.Attributes.Count==(flags==0?0:1),"only the exact hint may be present");
                    return flags;
                }
                Require(Bits("work")== (done?Hints.NotIndexed:system|Hints.NotIndexed) &&
                    Bits("hardlink")== (done?0:Hints.NotIndexed) && Bits("dir/file")==Bits("hardlink"),
                    "directory version and shared hint");
                if(!done)
                {
                    Require(Bits("work/report.tmp")==temp && Bits("work/spare.tmp")==Hints.Temporary &&
                        catalog.Find("work/report.tmp")!.Inode!.IsHidden && Bits("empty")==system &&
                        Contents(catalog,"empty").Length==0,"draft and victim attributes");
                }
                else
                    Require(catalog.Find("work/spare.tmp")==null && catalog.Find("work/report.tmp")==null &&
                        Bits("empty")==0 && !catalog.Find("empty")!.Inode!.IsHidden &&
                        catalog.Find("empty")!.ObjectId!=18,"replacement with no stale hints");
                Require(Contents(catalog,done?"empty":"work/report.tmp").SequenceEqual(data),"draft bytes");
            }

            void Replay(byte[] original,string path,string digest,bool done)
            {
                var source=new ExistingVolume(original);
                string id=source.WorkspaceId();
                using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
                using var log=new WorkspaceLog(file,id,false);
                var receipt=WorkspaceReceipt.Capture(log,file,id,digest);
                Check(ExistingVolume.Editor.Rebuild(source,log,receipt),done);
            }
            Replay(raw,journal,seal,false);
            byte[] checkpoint=File.ReadAllBytes(draft);
            using(var owner=new Durable(draft,saved))
            using(var lab=new Lab(owner.Binding.Source.View,next,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                Check(owner.Binding.Source,false);
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var item=lab.Open(name);
                var folder=lab.Open(@"\work");
                var link=lab.Open(@"\dir\file");
                var spare=lab.Open(@"\work\spare.tmp");
                Require(lab.Fs.SetDelete(spare.Node,spare.Desc,@"\work\spare.tmp",true)==0,
                    "explicit removal inside hinted directory");
                lab.Close(spare,CleanupDelete);
                Require(lab.Stops==0 && lab.Put(item,[78,91],65535)==0,"modify already hinted stream");
                data[65535]=78;data[65536]=91;
                Set(lab,folder,Hints.NotIndexed);
                Set(lab,link,WorkspaceTree.Normal);
                Set(lab,item,WorkspaceTree.Normal);
                Require(lab.Fs.Rename(item.Node,item.Desc,name,@"\empty",true)==0,"replace hinted target");
                lab.Close(item);lab.Close(folder);lab.Close(link);
                Require(lab.Fs.Drain() && lab.Stops==0 && owner.Xid==7,"finish replacement "+lab.Counters.LastError);
                seal=lab.Log.Fingerprint!;
                owner.Commit();
            }
            Replay(checkpoint,next,seal,true);
            Check(new ExistingVolume(File.ReadAllBytes(saved)),true);
            Require(File.ReadAllBytes(input).SequenceEqual(raw) && File.ReadAllBytes(draft).SequenceEqual(checkpoint),
                "both inputs intact");
        }

        internal static void ForeignHints(string root)
        {
            foreach(string kind in new[]{"marker","bits","name","extra","owned","tag-owned","tag-bad","tag-other","hint-owned","triple"})
            {
                var row=FreshCatalog.Hint(17,Hints.Temporary,false);
                var other=FreshCatalog.Hint(17,Hints.Temporary,false);
                other.Key[10]=(byte)'B';
                if(kind=="marker")row.Value[11]=(byte)'2';
                if(kind=="bits")row.Value[^1]=1;
                if(kind=="name")row=other;
                var tag=Tag(17,kind=="tag-bad"?[1,2,3]:Labels(true,false),
                    kind=="tag-other"?FinderTags.AttributeName+"X":FinderTags.AttributeName);
                if(kind is "owned" or "hint-owned")row.Value[0]=6;
                if(kind=="tag-owned")tag.Value[0]=6;
                ImageTreeRecord[] extra=kind switch
                {
                    "extra"=>[row,other],
                    "tag-owned" or "tag-other" or "tag-bad" or "hint-owned"=>[row,tag],
                    "triple"=>[row,tag,other],
                    _=>[row]
                };
                var data=AttributeSample(17,_=>{},extra);
                string prefix=Path.Combine(root,"reject-"+kind);
                WriteSeed(prefix+".apfs",data);
                using var owner=new Durable(prefix+".apfs",prefix+"-unused.apfs");
                using var lab=new Lab(owner.Binding.Source.View,prefix+".apfswork",barrier:true,
                    identity:owner.Binding.Identity,imageAttributes:true);
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                const string path=@"\folder\item";
                var read=lab.Open(path,R|Attr|Delete);
                Require(lab.Bytes(read) is [1,2,3] && lab.Fs.GetFileInfo(read.Node,read.Desc,out var info)==0 &&
                    (info.FileAttributes&Hints.Mask)==0,"unknown attributes are not Windows instructions");
                Require(lab.Fs.Open(path,0,Edit,out _,out _,out _,out _)==STATUS_NOT_SUPPORTED &&
                    lab.Fs.Rename(read.Node,read.Desc,path,@"\folder\target",false)==STATUS_NOT_SUPPORTED &&
                    lab.Fs.CanDelete(read.Node,read.Desc,path)==STATUS_NOT_SUPPORTED &&
                    lab.Fs.SetBasicInfo(read.Node,read.Desc,Hints.Temporary,0,0,0,0,out _)==STATUS_NOT_SUPPORTED &&
                    lab.Log.Generation==0 && owner.Transferred==0 && lab.Stops==0,"no change to foreign metadata");
                lab.Close(read);
            }
        }
    }
}
