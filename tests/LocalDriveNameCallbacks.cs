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
                long generation=lab.Tree.Generation;
                foreach(uint unsupported in new uint[]{1,4,6,0x102,0x2002})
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
