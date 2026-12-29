using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabFreshAdversarialTests(string root)
    {
        int start=count;
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-limits-"+Guid.NewGuid().ToString("N"))).FullName;
        FreshLimits.Run(dir);
        Console.WriteLine($"PASS  {count-start} fresh export boundary checks");
    }

    // All host files are new test fixtures. Windows/APFS names below are
    // resolved only by the workspace or by reading the output catalog.
    static class FreshLimits
    {
        const int Block=4096,Page=65536;
        static readonly ulong Epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc();
        static readonly ulong Stamp=Epoch+FreshTime/100;
        const string Payload=@"\raw.bin";
        static readonly FreshItem Folder=new(16,2,"Dates",true,0,1,FreshTime+721,FreshTime+842,FreshTime+59);
        static readonly FreshItem FileItem=new(17,2,"raw.bin",false,Page+2*Block+37,
            FreshTime+13,FreshTime+217,FreshTime+333,(ulong)long.MaxValue);
        static readonly FreshItem Nested=new(18,16,"child",true,0,FreshTime+9,FreshTime+102,FreshTime+207,FreshTime+301);

        static string Bind(Session s)
        {
            s.Read(s.Inspect(s.Layout.Single()).Selection.Volumes.Single());
            Require(s.CheckSpace().Consistent,"test input allocation");
            return s.WorkspaceIdentity();
        }

        static WorkspaceTree Tree(Session s,WorkspaceLog log)=>new(s.Catalog!,log,()=>1L<<30);

        static void Refuse(Session s,WorkspaceTree t,string why)
        {
            long generation=t.Generation,length=t.StoredBytes;
            Reject<InvalidDataException>(()=>{using var unexpected=FreshWorkspace.Export(s,t);},why);
            Require(!t.Failed && !s.Failed && t.Generation==generation && t.StoredBytes==length,"non-mutating refusal: "+why);
        }

        static void Dates(Catalog c,string path,FreshItem expected)
        {
            var n=c.Find(path)!;
            var i=n.Inode!;
            Require(n.IsFolder==expected.Folder && n.Path==path && !n.Renamed && i.Created.Word==expected.Created &&
                i.Accessed.Word==expected.Accessed && i.Modified.Word==expected.Modified && i.Changed.Word==expected.Changed,
                "all four raw inode times: "+path+" "+i+" expected "+expected);
        }

        static void Metadata(Session s,WorkspaceLog log,byte[] source)
        {
            var t=Tree(s,log);
            var d=t.Find(@"\Dates")!;
            var f=t.Find(Payload)!;
            t.Rename(d,@"\MOVED",false);
            t.Rename(f,@"\RAW.BIN",false);
            Require(d.Info.Change!=Epoch+Folder.Changed/100 && f.Info.Change!=Epoch+FileItem.Changed/100,
                "renames change inode status time");
            using(var image=FreshWorkspace.Export(s,t))
            {
                var c=InspectFresh(image);
                Dates(c,@"\MOVED",Folder with{Changed=(d.Info.Change-Epoch)*100});
                Dates(c,@"\RAW.BIN",FileItem with{Changed=(f.Info.Change-Epoch)*100});
                Dates(c,@"\MOVED\child",Nested);
                Require(c.Find(@"\Dates")==null && Contents(c,@"\RAW.BIN").SequenceEqual(source),"rename, case and bytes");
                image.VerifyWorkspace();
            }

            t.Basic(f,WorkspaceTree.ReadOnly|WorkspaceTree.Archive,0,0,0,0);
            long before=t.Generation;
            Reject<WorkspaceRefused>(()=>t.Write(f,0,[1]),"read-only write");
            Reject<WorkspaceRefused>(()=>t.Resize(f,0),"read-only truncation");
            Require(t.Generation==before,"read-only operations cannot commit");
            using(var locked=FreshWorkspace.Export(s,t))
            {
                var c=InspectFresh(locked);
                Require(c.Find(@"\RAW.BIN")!.Inode!.Mode==0x8124 && Contents(c,@"\RAW.BIN").SequenceEqual(source),
                    "read-only and archive retain permissions and content");
                locked.VerifyWorkspace();
            }
            t.Basic(f,WorkspaceTree.Archive,0,0,0,0);
            foreach(var node in new[]{d,t.Root})
            {
                foreach(uint flags in new uint[]{1,1|2|4,0x100|0x2000})
                {
                    t.Basic(node,flags|WorkspaceTree.Archive,0,0,0,0);
                    Refuse(s,t,"directory attributes "+node.Path+" "+flags);
                }
                t.Basic(node,2|4|WorkspaceTree.Archive,0,0,0,0);
                if(node==t.Root)Refuse(s,t,"system attributes on root");
                else
                {
                    using var system=FreshWorkspace.Export(s,t);
                    var view=InspectFresh(system);
                    var folder=view.Find(node.Path)!;
                    Require(folder.Inode!.IsHidden && WindowsFileHints.Read(view,folder)==4,
                        "non-root folder retains Hidden and System");
                    system.VerifyWorkspace();
                }
                t.Basic(node,WorkspaceTree.Archive,0,0,0,0);
            }
            ulong latest=Epoch+(ulong)long.MaxValue/100;
            // +7 ticks is the same Windows value as the inherited mtime.
            // Preserve its original 21 ns remainder, even when changing ctime.
            t.Basic(d,uint.MaxValue,Epoch+1,latest+1,Stamp+7,Stamp+9);
            Refuse(s,t,"one FILETIME tick beyond the signed nanosecond limit");
            t.Basic(d,uint.MaxValue,0,latest,0,0);
            using var output=FreshWorkspace.Export(s,t);
            Dates(InspectFresh(output),@"\MOVED",Folder with
                {Created=100,Modified=Folder.Modified,Changed=FreshTime+900,Accessed=(latest-Epoch)*100});
            output.VerifyWorkspace();
        }

        static void Names(Session s,WorkspaceLog log)
        {
            var t=Tree(s,log);
            var file=t.Create(@"\Café",false,0);
            var other=t.Create("\\Cafe\u0301",false,0);
            t.Write(file,0,[11]);
            t.Write(other,0,[22]);
            Refuse(s,t,"cannot collapse distinct workspace nodes into one normalized APFS name");
            Reject<WorkspaceRefused>(()=>t.Create(@"\CAFÉ",false,0),"case collision");
            Reject<WorkspaceRefused>(()=>t.Create(@"\COM¹.txt",false,0),"reserved Windows superscript device name");
            string exact="\\"+new string('界',238)+"📝";
            t.Rename(other,exact+"x",false);
            Refuse(s,t,"241 UTF-16 units would be projected as an alias");
            t.Rename(other,exact,false);
            using var output=FreshWorkspace.Export(s,t);
            var c=InspectFresh(output);
            Require(c.Find(exact)!.OriginalName==exact[1..] && Contents(c,exact).SequenceEqual(new byte[]{22}) &&
                Contents(c,@"\Café").SequenceEqual(new byte[]{11}),"240 UTF-16 units and distinct content survive");
            output.VerifyWorkspace();
        }

        static void LongPath(Session s,WorkspaceLog log)
        {
            // Build the synthetic committed manifest once. 132 components
            // plus the file cover 32,000 UTF-16 units including separators.
            var names=new List<WorkspaceName>();
            var items=new List<WorkspaceContent>();
            ulong id=WorkspaceTree.FirstNew,parent=1;
            string path="";
            for(int i=0;i<=132;i++,id++)
            {
                bool folder=i<132;
                string name=folder?new string('a',240):new string('b',187);
                path+="\\"+name;
                names.Add(new(id,parent,name,folder,false));
                items.Add(new(id,folder?WorkspaceTree.Directory:WorkspaceTree.Normal,
                    Stamp,Stamp,Stamp,Stamp,folder?null:WorkspaceData.Original(0)));
                parent=id;
            }
            log.Commit(new WorkspaceManifest(id,names.ToArray(),items.ToArray()).Encode());
            var t=Tree(s,log);
            var f=t.Find(path)!;
            t.Write(f,0,[36]);
            using(var output=FreshWorkspace.Export(s,t))
            {
                var c=InspectFresh(output);
                Require(path.Length==32000 && c.Find(path)?.Path==path && Contents(c,path).Single()==36,
                    "last fully readable path");
                output.VerifyWorkspace();
            }
            t.Rename(f,path+"x",false);
            Refuse(s,t,"workspace path of length 32,001 would disappear in the output catalog");
            byte[] one=[0];
            Require(t.Read(f,0,one)==1 && one[0]==36,"rejected path still readable");
        }

        static void Sparse(Session s,WorkspaceLog log,byte[] source,int max)
        {
            const int prefix=Block+1;
            var t=Tree(s,log);
            var f=t.Find(Payload)!;
            t.Resize(f,prefix);
            t.Resize(f,max+1);
            t.Write(f,Page-2,"cross"u8);
            t.Write(f,max-3,"end!"u8);
            Require(f.Info.Data!.BlockCount==3,"holes do not become local data blocks");
            Refuse(s,t,"one byte consumes the first reserved block");
            t.Resize(f,max);
            var expected=new byte[max];
            source.AsSpan(0,prefix).CopyTo(expected);
            "cross"u8.CopyTo(expected.AsSpan(Page-2));
            "end"u8.CopyTo(expected.AsSpan(max-3));
            using var output=FreshWorkspace.Export(s,t);
            var c=InspectFresh(output);
            Require(output.Length-output.UsedBytes==16*Block && Contents(c,Payload).SequenceEqual(expected),
                "exact fresh reserve, inherited prefix, cleared gaps and partial tail");
            Require(c.ComputeHash(c.Find(Payload)!).Equals(Convert.ToHexString(SHA256.HashData(expected)),StringComparison.OrdinalIgnoreCase),
                "sparse data digest");
            byte[] free=new byte[16*Block];
            free.AsSpan().Fill(0xce);
            output.Read(output.UsedBytes,free);
            Require(!free.AsSpan().ContainsAnyExcept((byte)0),"no copied bytes in free blocks");
            output.VerifyWorkspace();
        }

        static void Tail(Session s,string identity,string path,byte[] source)
        {
            WorkspaceLog OpenLog(bool create)=>new(new FileStream(path,create?FileMode.CreateNew:FileMode.Open,
                FileAccess.ReadWrite,FileShare.None,1),identity,create);
            using(var log=OpenLog(true))
            {
                var t=Tree(s,log);
                t.Write(t.Find(Payload)!,2,"ok"u8);
            }
            // Emulate loss of power just before the last byte of a page.
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
            {
                file.Position=file.Length;
                var partial=new byte[Block-1];
                "COMMIT01"u8.CopyTo(partial);
                file.Write(partial);
                file.Flush(true);
            }
            using(var log=OpenLog(false))
            {
                var t=Tree(s,log);
                Require(log.RecoveredTailBytes==Block-1 && t.Generation==1,"partial seal isolated");
                Refuse(s,t,"recovered tail must not be exported");
                t.Write(t.Find(Payload)!,Page-1,"++"u8);
            }
            using(var log=OpenLog(false))
            {
                var t=Tree(s,log);
                Require(log.RecoveredTailBytes==0 && t.Generation==2,"fresh seal after isolation");
                using var output=FreshWorkspace.Export(s,t);
                var expected=(byte[])source.Clone();
                "ok"u8.CopyTo(expected.AsSpan(2));
                "++"u8.CopyTo(expected.AsSpan(Page-1));
                Require(Contents(InspectFresh(output),Payload).SequenceEqual(expected),"recovered prefix and later commit");
                output.VerifyWorkspace();
            }
        }

        internal static void Run(string dir)
        {
            string Local(string name)=>Path.Combine(dir,name);
            WorkspaceLog NewLog(string name,string id)=>new(new FileStream(Local(name),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None,1),id,true);
            var data=new byte[FileItem.Length];
            new Random(16271).NextBytes(data);
            int Read(ulong id,long offset,Span<byte> dest)
            {
                data.AsSpan((int)offset,dest.Length).CopyTo(dest);
                return dest.Length;
            }
            using(var seed=Fresh(4,[Folder,FileItem,Nested],Read))
            {
                string hash=Materialize(seed,Local("input.apfs"));
                using var s=Session.Image(Local("input.apfs"));
                string id=Bind(s);
                using(var log=NewLog("dates",id))Metadata(s,log,data);
                using(var log=NewLog("names",id))Names(s,log);
                using(var log=NewLog("paths",id))LongPath(s,log);
                int metadata=checked((int)seed.UsedBytes)-(data.Length+Block-1)/Block*Block;
                using(var log=NewLog("sparse",id))Sparse(s,log,data,(int)seed.Length-metadata-16*Block);
                Tail(s,id,Local("tail"),data);
                Require(s.WorkspaceIdentity()==id && s.ImageCheck!.StoredSha256.Equals(hash,StringComparison.OrdinalIgnoreCase) &&
                    Contents(s.Catalog!,Payload).SequenceEqual(data),"unchanged input image and source data");
            }
            using(var pair=Fresh(4,[NewItem(16,2,"Case",3),NewItem(17,2,"case",4)],Read))
            {
                Materialize(pair,Local("collision.apfs"));
                using var s=Session.Image(Local("collision.apfs"));
                using var log=NewLog("collision",Bind(s));
                var entries=s.Catalog!.Root.Children;
                Require(entries.Count==2 && entries.Count(e=>e.Renamed)==1 &&
                    entries.Select(e=>e.Length).Order().SequenceEqual(new long[]{3,4}),"two distinct APFS case variants");
                Refuse(s,Tree(s,log),"case collision with a Windows alias");
            }
        }
    }
}
