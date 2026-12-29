using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        internal static void LocalNames(Session session,DriveRequest request,string id,string before)
        {
            Lab OpenChecked(string digest)
            {
                var lab=new Lab(session.Catalog!,request.Workspace!,false,identity:id);
                try
                {
                    string? observed=ImageWorkspaceOpen.Observe(lab.Log,digest,default);
                    LocalDrives.Bind(request,session,lab.Tree,observed,default);
                    return lab;
                }
                catch{lab.Dispose();throw;}
            }
            string after;
            string longest=new string('画',240);
            string longer=longest+"x";
            var samples=new Dictionary<string,byte[]>
            {
                [longest]=[23,55],[new string('a',234)+"🌍.jpg"]=[94,56,29],
                [FirstPeer]=[1,9,3],[LastPeer]=[5,9,0,11],[AlbumPeer]=[0,5],[FilmPeer]=[7,1,2,4,5]
            };
            using(var lab=OpenChecked(before))
            {
                foreach(var (name,payload) in samples)
                {
                    string temp=@"\temporary.bin";
                    var opened=lab.New(temp);
                    Require(lab.Put(opened,payload)==0 &&
                        lab.Fs.Rename(opened.Node,opened.Desc,temp,"\\"+name,false)==0,
                        "save via temporary file and rename "+name);
                    lab.Close(opened);
                }
                var folder=lab.New(@"\Backups",2,Directory);
                var hidden=lab.New(@"\Backups\save.tmp",2);
                Require(lab.Fs.GetFileInfo(folder.Node,folder.Desc,out var info)==0 && info.FileAttributes==0x12 &&
                    lab.Fs.GetFileInfo(hidden.Node,hidden.Desc,out var file)==0 && file.FileAttributes==2,
                    "hidden file and folder at creation");
                Require(lab.Put(hidden,[17,9,23])==0 &&
                    lab.Fs.Rename(hidden.Node,hidden.Desc,@"\Backups\save.tmp",@"\Backups\previous.bin",false)==0 &&
                    lab.Fs.GetFileInfo(hidden.Node,hidden.Desc,out file)==0 && file.FileAttributes==0x22,
                    "write and rename keep Hidden with Archive");
                Require(lab.Fs.SetBasicInfo(hidden.Node,hidden.Desc,0x80,0,0,0,0,out file)==0 &&
                    file.FileAttributes==0x80 &&
                    lab.Fs.SetBasicInfo(hidden.Node,hidden.Desc,2,0,0,0,0,out file)==0 && file.FileAttributes==2,
                    "clear and reapply Hidden");
                const string locked=@"\locked.jpg";
                var fresh=lab.New(locked,1);
                Require(lab.Put(fresh,[5,3,4])==0 && lab.Fs.GetFileInfo(fresh.Node,fresh.Desc,out file)==0 &&
                    file.FileAttributes==0x21,"the creating handle can finish copying a ReadOnly file");
                lab.Close(fresh);
                var attrs=lab.Open(locked,Attr|Delete);
                var tempFile=lab.New(@"\replace.tmp");
                long frozen=lab.Tree.Generation;
                Require(lab.Fs.Open(locked,0,W,out _,out _,out _,out _)==STATUS_ACCESS_DENIED &&
                    lab.Fs.Open(locked,OnClose,Delete,out _,out _,out _,out _)==STATUS_ACCESS_DENIED &&
                    lab.Fs.SetDelete(attrs.Node,attrs.Desc,locked,true)==STATUS_ACCESS_DENIED &&
                    lab.Fs.Rename(tempFile.Node,tempFile.Desc,@"\replace.tmp",locked,true)==STATUS_ACCESS_DENIED &&
                    lab.Tree.Generation==frozen,"new writes, deletion and replacement fail without a commit");
                Require(lab.Fs.SetBasicInfo(attrs.Node,attrs.Desc,0x80,0,0,0,0,out file)==0 &&
                    file.FileAttributes==0x80,"remove ReadOnly with write attributes access");
                lab.Close(attrs);
                lab.Close(tempFile);
                var edit=lab.Open(locked);
                Require(lab.Put(edit,[6,4,2])==0 &&
                    lab.Fs.SetBasicInfo(edit.Node,edit.Desc,3,0,0,0,0,out file)==0 && file.FileAttributes==3,
                    "edit then combine Hidden with ReadOnly");
                lab.Close(edit);
                var disposable=lab.New(@"\scratch.tmp",0x100,OnClose);
                Require(lab.Put(disposable,[12,18])==0 &&
                    lab.Fs.GetFileInfo(disposable.Node,disposable.Desc,out file)==0 && file.FileAttributes==0x120,
                    "temporary copy with a separate delete request");
                lab.Close(disposable,CleanupDelete);
                Require(lab.Tree.Find(@"\scratch.tmp")==null,"delete-on-close completed");
                var prior=lab.New(@"\document.txt");
                Require(lab.Put(prior,[1,2,3])==0,"starting document");
                lab.Close(prior);
                var draft=lab.New(@"\draft.tmp",0x102);
                Require(lab.Put(draft,[9,8,7,6])==0 && lab.Fs.Flush(draft.Node,draft.Desc,out _)==0 &&
                    lab.Fs.SetBasicInfo(draft.Node,draft.Desc,0x80,0,0,0,0,out _)==0 &&
                    lab.Fs.Rename(draft.Node,draft.Desc,@"\draft.tmp",@"\document.txt",true)==0,
                    "clear temporary status and replace a document");
                lab.Close(draft);
                var retained=lab.New(@"\keep.tmp",0x2102);
                Require(lab.Put(retained,[7,5,3])==0 && lab.Fs.Flush(retained.Node,retained.Desc,out _)==0,
                    "flush a retained temporary file");
                lab.Close(retained);
                var folderHint=lab.New(@"\offline",0x2000,Directory);
                lab.Close(folderHint);
                var systemFolder=lab.New(@"\Library",4,Directory);
                var ini=lab.New(@"\Library\desktop.ini",6);
                Require(lab.Put(ini,[255,254,59,0])==0 && lab.Fs.GetFileInfo(ini.Node,ini.Desc,out file)==0 &&
                    file.FileAttributes==0x26,"hidden system file keeps its attributes on write");
                Require(lab.Fs.SetBasicInfo(ini.Node,ini.Desc,2,0,0,0,0,out file)==0 && file.FileAttributes==2 &&
                    lab.Fs.SetBasicInfo(ini.Node,ini.Desc,6,0,0,0,0,out file)==0 && file.FileAttributes==6,
                    "clear and restore System independently of Hidden");
                lab.Close(ini);
                lab.Close(systemFolder);
                long generation=lab.Tree.Generation;
                Require(lab.Fs.SetBasicInfo(folder.Node,folder.Desc,0x110,0,0,0,0,out _)==STATUS_NOT_SUPPORTED,
                    "temporary applies only to regular files");
                Require(lab.Fs.SetBasicInfo(folder.Node,folder.Desc,0x13,0,0,0,0,out _)==STATUS_NOT_SUPPORTED,
                    "ReadOnly directories are outside the local image format");
                foreach(uint unsupported in new uint[]{8,0x400,0x806,0x1004,0x4006,0x80000006})
                    Require(lab.Fs.SetBasicInfo(hidden.Node,hidden.Desc,unsupported,0,0,0,0,out _)==STATUS_NOT_SUPPORTED,
                        "other flags cannot piggyback on Hidden");
                lab.Close(hidden);
                lab.Close(folder);
                string? fingerprint=lab.Log.Fingerprint;
                Require(lab.Tree.ComponentLimit==240 &&
                    lab.Fs.Create("\\"+longer,0,Edit,0,[],0,out _,out _,out _,out _)==STATUS_NAME_TOO_LONG,
                    "overlong component refused on create");
                var original=lab.Open("\\"+longest);
                Require(lab.Fs.Rename(original.Node,original.Desc,"\\"+longest,"\\"+longer,false)==STATUS_NAME_TOO_LONG,
                    "overlong rename retains original");
                lab.Close(original);
                Require(lab.Fs.Create("\\"+AlbumPeer.ToUpperInvariant(),0,Edit,0,[],0,out _,out _,out _,out _)==
                    STATUS_OBJECT_NAME_COLLISION,"Windows case alias stays blocked");
                Require(lab.Fs.Create("\\Cafe\u0301.jpg",0,Edit,0,[],0,out _,out _,out _,out _)==
                    STATUS_OBJECT_NAME_INVALID,"normalization refusal");
                Require(generation==lab.Tree.Generation && lab.Log.Fingerprint==fingerprint &&
                    lab.Stops==0,"no mutation for rejected aliases");
                after=lab.Log.Fingerprint!;
                Require(after!=before && FreshWorkspace.MeasureLocal(lab.Tree,generation,lab.Log.FileBytes,default).Length==
                    16L<<20,"measurement can include peers");
                // Simulate losing the application before the cleanup callback.
                // There is no committed deletion to replay. This is an internal
                // journal observation, never a clean disconnect receipt.
                var interrupted=lab.New(@"\interrupted.tmp",0x100,OnClose);
                Require(lab.Put(interrupted,[0,17,33,71])==0 &&
                    lab.Fs.Flush(interrupted.Node,interrupted.Desc,out _)==0 &&
                    lab.Tree.Find(@"\interrupted.tmp")!.DeletePending,"application did not reach cleanup");
                after=lab.Log.Fingerprint!;
            }
            using(var saved=OpenChecked(after))
            {
                using var copy=FreshWorkspace.Export(session,saved.Tree,fit:true);
                var catalog=InspectFresh(copy);
                var dir=catalog.Find("Backups")!;
                var child=dir.Children.Single();
                var item=saved.Open(@"\Backups\previous.bin",R);
                Require(dir.Inode!.BsdFlags==0x8000 && child.Inode!.BsdFlags==0x8000 &&
                    child.Name=="previous.bin" && saved.Fs.GetFileInfo(item.Node,item.Desc,out var file)==0 &&
                    file.FileAttributes==2 && saved.Bytes(item).SequenceEqual(new byte[]{17,9,23}),
                    "replayed journal and standalone catalog agree on Hidden");
                saved.Close(item);
                var locked=saved.Open(@"\locked.jpg",R);
                Require(saved.Bytes(locked).SequenceEqual(new byte[]{6,4,2}) &&
                    saved.Fs.GetFileInfo(locked.Node,locked.Desc,out file)==0 && file.FileAttributes==3 &&
                    saved.Fs.Open(@"\locked.jpg",0,W,out _,out _,out _,out _)==STATUS_ACCESS_DENIED &&
                    catalog.Find("locked.jpg")!.Inode is {Mode:0x8124,IsHidden:true},"replay and export protected file");
                saved.Close(locked);
                var temp=saved.Open(@"\keep.tmp",R);
                var doc=saved.Open(@"\document.txt",R);
                Require(saved.Fs.GetFileInfo(temp.Node,temp.Desc,out file)==0 && file.FileAttributes==0x2122 &&
                    saved.Bytes(temp).SequenceEqual(new byte[]{7,5,3}) &&
                    saved.Bytes(doc).SequenceEqual(new byte[]{9,8,7,6}) &&
                    saved.Tree.Find(@"\offline")!.Info.Attributes==0x2010 &&
                    catalog.Find("draft.tmp")==null && catalog.Find("scratch.tmp")==null &&
                    catalog.Find("keep.tmp")!.Attributes.Count==1 && catalog.Find("offline")!.Attributes.Count==1 &&
                    catalog.Find("document.txt")!.Attributes.Count==0,
                    "temporary does not imply deletion and cleared hints leave no metadata");
                saved.Close(temp);
                saved.Close(doc);
                var ini=saved.Open(@"\Library\desktop.ini",R);
                var library=catalog.Find("Library")!;
                Require(saved.Tree.Find(@"\Library")!.Info.Attributes==0x14 &&
                    saved.Fs.GetFileInfo(ini.Node,ini.Desc,out file)==0 && file.FileAttributes==6 &&
                    saved.Bytes(ini).SequenceEqual(new byte[]{255,254,59,0}) &&
                    WindowsFileHints.Read(catalog,library)==4 && WindowsFileHints.Read(catalog,library.Children.Single())==4 &&
                    library.Children.Single().Inode!.IsHidden,"System survives journal replay and APFS export");
                saved.Close(ini);
                var retained=saved.Open(@"\interrupted.tmp",R);
                Require(saved.Fs.GetFileInfo(retained.Node,retained.Desc,out file)==0 && file.FileAttributes==0x120 &&
                    saved.Bytes(retained).SequenceEqual(new byte[]{0,17,33,71}) &&
                    WindowsFileHints.Read(catalog,catalog.Find("interrupted.tmp")!)==0x100,
                    "uncommitted delete intent must not remove a flushed temporary file on replay");
                saved.Close(retained);
                foreach(var (name,payload) in samples)
                {
                    var h=saved.Open("\\"+name,R);
                    var read=new byte[payload.Length];
                    Require(saved.Get(h,read,out uint n)==0 && n==read.Length && read.SequenceEqual(payload),
                        "reopen by exact name "+name);
                    saved.Close(h);
                    var entry=catalog.Find(name)!;
                    Array.Clear(read);
                    catalog.Read(entry,0,read);
                    Require(entry.Name==name && entry.Length==payload.Length && read.SequenceEqual(payload),
                        "fresh copy retains separate names and bytes "+name);
                }
                copy.VerifyWorkspace();
                Require(saved.Log.Fingerprint==after && saved.Stops==0,"readback does not change the journal");
            }
            Console.WriteLine("PASS  local Windows file callbacks retained directory peers after replay and export");
        }
    }
}
