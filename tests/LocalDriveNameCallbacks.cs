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
            var samples=new Dictionary<string,byte[]>
            {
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
                long generation=lab.Tree.Generation;
                string? fingerprint=lab.Log.Fingerprint;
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
