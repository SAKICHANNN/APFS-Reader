using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabProjectionTests(string root)
    {
        const string pin="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        int start=count;
        string fixture=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
        byte[] source=File.ReadAllBytes(fixture);
        Require(Convert.ToHexString(SHA256.HashData(source))==pin,"pinned lab mother");
        using var session=Session.Image(fixture);
        var view=session.Inspect(session.Layout.Single());
        var original=session.Read(view.Selection.Volumes.Single());
        Require(session.CheckSpace().Consistent,"mother allocation");
        string identity=session.WorkspaceIdentity(),digest=session.ImageCheck!.StoredSha256;
        var slots=original.Root.Descendants().Prepend(original.Root).ToArray();
        Entry Old(ulong id)=>slots.Single(e=>e.ObjectId==id);
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","projection-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("LAB  workspace records "+folder);
        WorkspaceLog Log(string name,bool create=true)=>new(new FileStream(Path.Combine(folder,name),
            create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None,1),identity,create);
        WorkspaceTree Tree(WorkspaceLog log)=>new(original,log,()=>1L<<30);
        static Node At(WorkspaceTree tree,string path)=>tree.Find(path)??throw new Exception(path);
        byte[] Export(WorkspaceTree tree)
        {
            long revision=tree.Generation,length=tree.StoredBytes;
            byte[] result=LabProjection.Export(source,tree,identity,digest);
            Require(result!=source && revision==tree.Generation && length==tree.StoredBytes && !tree.Failed,
                "read-only export of committed revision");
            return result;
        }
        static Catalog Check(byte[] data,ulong xid)
        {
            var container=new Container(new BufferSource(data));
            var selection=container.Inspect(container.Checkpoints.Single(c=>c.Xid==xid));
            var catalog=selection.Read(selection.Volumes.Single());
            Require(selection.CheckSpace(catalog) is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0} && !catalog.Partial &&
                catalog.Volume.Xid==xid && catalog.Historical==(container.Latest.Xid!=xid),"allocation and checkpoint "+xid);
            return catalog;
        }
        static void SameEntry(Catalog a,Entry x,Catalog b,Entry y)
        {
            Require(x.OriginalPath==y.OriginalPath && x.Path==y.Path && x.Kind==y.Kind && x.ObjectId==y.ObjectId &&
                x.Inode==y.Inode && x.Length==y.Length && x.Readable==y.Readable && x.VisibleNames==y.VisibleNames &&
                x.UsesCompression==y.UsesCompression && x.Attributes.Count==y.Attributes.Count,"retained entry "+x.OriginalPath);
            if(x.Readable)Require(a.ComputeHash(x)==b.ComputeHash(y),"retained data "+x.OriginalPath);
            foreach(var (p,q) in x.Attributes.Zip(y.Attributes))
                Require(p.Name==q.Name && p.Length==q.Length && p.Readable==q.Readable &&
                    (!p.Readable || a.ComputeHash(x,attribute:p)==b.ComputeHash(y,attribute:q)),"retained attribute");
        }
        static void SameView(Catalog a,Catalog b)
        {
            var entries=b.Root.Descendants().Prepend(b.Root).ToDictionary(e=>e.OriginalPath);
            foreach(var entry in a.Root.Descendants().Prepend(a.Root))
            {
                Require(entries.Remove(entry.OriginalPath,out var found),"previous path");
                SameEntry(a,entry,b,found!);
            }
            Require(entries.Count==0,"no extra paths");
        }
        using(var log=Log("empty"))
        {
            var tree=Tree(log);
            Require(Old(26).Renamed && Old(26).Name!=Old(26).OriginalName,"fixture contains an NFD alias");
            SameView(original,Check(Export(tree),5));
        }
        Console.WriteLine("PASS  complete unchanged catalog including Windows aliases, compressed data and xattrs");

        byte[] payload=new byte[65549];
        new Random(481).NextBytes(payload);
        var shared=Contents(original,"hardlink");
        "edit"u8.CopyTo(shared.AsSpan(3));
        ulong time=(ulong)new DateTime(2025,7,5,1,3,7,DateTimeKind.Utc).ToFileTimeUtc()+12345;
        using(var log=Log("mixed"))
        {
            var tree=Tree(log);
            Node Source(ulong id)=>At(tree,Old(id).Path);
            var parent=tree.Create(@"\stage",true,WorkspaceTree.Archive);
            tree.Create(@"\stage\空目录",true,0);
            var file=tree.Create(@"\stage\临时",false,0);
            tree.Write(file,0,payload);
            tree.Resize(file,65533);
            tree.Resize(file,payload.Length);
            payload.AsSpan(65533).Clear();
            tree.Rename(file,@"\stage\保存 📝.bin",false);
            tree.Rename(parent,@"\dir\照片",false);
            tree.Create(@"\dir\照片\empty",false,0);
            var empty=Source(18);
            tree.Write(empty,4,[1,2,3]);
            tree.Rename(empty,@"\Empty",false);
            tree.Basic(empty,uint.MaxValue,time,time+1,time+2,time+3);
            tree.Write(At(tree,@"\dir\file"),3,"edit"u8);
            tree.Delete(Source(29));
            var temp=tree.Create(@"\temp",false,0);
            tree.Write(temp,0,"replace"u8);
            tree.Rename(temp,Old(25).Path,true);
            tree.Rename(Source(26),@"\dir\"+Old(26).Name,false);
            var a=Source(27);var b=Source(28);
            tree.Rename(a,@"\swap",false);
            tree.Rename(b,Old(27).Path,false);
            tree.Rename(a,Old(28).Path,false);
            tree.Delete(tree.Create(@"\ephemeral",false,0));
        }
        using(var log=Log("mixed",false))
        {
            var tree=Tree(log);
            byte[] output=Export(tree);
            var catalog=Check(output,5);
            foreach(ulong xid in new ulong[]{4,3})SameView(Check(source,xid),Check(output,xid));
            var final=catalog.Root.Descendants().ToDictionary(e=>e.OriginalPath);
            foreach(var prior in slots.Where(e=>e.ObjectId is not (2 or 18 or 19 or 20 or >=25 and <=29)))
                SameEntry(original,prior,catalog,final[prior.OriginalPath]);
            Require(catalog.Volume is {FileCount:20,DirectoryCount:5} && final.Count==slots.Length+2 &&
                !final.ContainsKey(Old(29).OriginalPath) && final[Old(25).OriginalPath].ObjectId>=66 &&
                Contents(catalog,Old(25).Path).SequenceEqual("replace"u8.ToArray()),"removal, replacement and totals");
            Require(final["/dir/"+Old(26).OriginalName].ObjectId==26 && final[Old(27).OriginalPath].ObjectId==28 &&
                final[Old(28).OriginalPath].ObjectId==27,"original decomposed spelling and swap");
            Require(final["/dir/照片/空目录"] is {IsFolder:true,Children.Count:0} &&
                final["/dir/照片/empty"] is {Readable:true,Length:0} &&
                Contents(catalog,"dir/照片/保存 📝.bin").SequenceEqual(payload),"new children and zero extension");
            Require(final["/Empty"].ObjectId==18 && Contents(catalog,"Empty").SequenceEqual(new byte[]{0,0,0,0,1,2,3}) &&
                final["/Empty"].Inode is {} i && (ulong)i.Created.Utc!.Value.ToFileTimeUtc()==time &&
                (ulong)i.Accessed.Utc!.Value.ToFileTimeUtc()==time+1 && (ulong)i.Modified.Utc!.Value.ToFileTimeUtc()==time+2 &&
                (ulong)i.Changed.Utc!.Value.ToFileTimeUtc()==time+3,"rename, sparse write and four timestamps");
            Require(final["/hardlink"] is {ObjectId:20,VisibleNames:2} && final["/dir/file"].ObjectId==20 &&
                Contents(catalog,"hardlink").SequenceEqual(shared) && Contents(catalog,"dir/file").SequenceEqual(shared),
                "two immutable names, one changed body");
            tree.Overwrite(At(tree,@"\hardlink"),0,true);
            var cleared=Check(Export(tree),5);
            Require(cleared.Find("dir/file") is {Length:0,Readable:true,VisibleNames:2} &&
                cleared.Find("hardlink") is {Length:0,Readable:true},"truncate both names to zero");
        }
        Console.WriteLine("PASS  reopened workspace, full projection, both hard links, XIDs 5/4/3");
        using(var log=Log("source"))
        {
            var tree=Tree(log);
            Reject<InvalidDataException>(()=>LabProjection.Export(source,tree,new string('f',64),digest),"other view");
            Reject<InvalidDataException>(()=>LabProjection.Export(source,tree,identity,new string('1',64)),"other source");
            byte[] forged=source.ToArray();forged[^1]^=1;
            Reject<InvalidDataException>(()=>LabProjection.Export(forged,tree,identity,digest),"changed unused bytes");
            // A matching volume header and every visible inode can coexist
            // with different user data. Force the independent live read.
            byte[] other=source.ToArray();
            other[95*4096]^=1; // pinned inode 20's first data byte
            var changed=Check(other,4);
            Require(changed.Volume==original.Volume && !Contents(changed,"hardlink").SequenceEqual(
                Contents(original,"hardlink")),"same header, different shared stream");
            var foreign=new WorkspaceTree(changed,log,()=>1L<<30);
            Reject<InvalidDataException>(()=>Export(foreign),"same layout but changed source bytes");
            var children=(Entry[])original.Root.Children;
            (children[0],children[1])=(children[1],children[0]);
            try{Reject<InvalidDataException>(()=>Export(tree),"different BFS key ordering");}
            finally{(children[0],children[1])=(children[1],children[0]);}
            var hardlink=At(tree,@"\hardlink");
            var old=hardlink.Info;
            hardlink.Body.Item=old with{Key=At(tree,@"\dir\file").Key};
            Reject<InvalidDataException>(()=>Export(tree),"wrong canonical key");
            hardlink.Body.Item=old;
            var stale=Tree(log);
            tree.Create(@"\fresh",true,0);
            Reject<InvalidDataException>(()=>Export(stale),"not the last committed tree");
            log.Dispose();
            Reject<InvalidDataException>(()=>Export(tree),"closed workspace");
        }
        void Refused(string label,Action<WorkspaceTree> mutate)
        {
            using var log=Log(label);
            var tree=Tree(log);
            var valid=tree.Create(@"\valid",false,0);
            tree.Write(valid,0,[7,6,5]);
            mutate(tree);
            long before=log.FileBytes,generation=tree.Generation;
            Reject<InvalidDataException>(()=>Export(tree),label);
            byte[] buffer=new byte[3];
            Require(before==log.FileBytes && generation==tree.Generation && !tree.Failed &&
                tree.Read(valid,0,buffer)==3 && buffer.SequenceEqual(new byte[]{7,6,5}),
                "cannot lose prior valid edit on refusal "+label);
        }
        Refused("unlink",t=>t.Delete(At(t,@"\hardlink")));
        Refused("move-link",t=>t.Rename(At(t,@"\dir\file"),@"\other",false));
        Refused("original-dir",t=>t.Rename(At(t,@"\dir"),@"\other",false));
        Refused("protected-parent",t=>t.Create(@"\.fseventsd\child",false,0));
        Refused("xattr",t=>t.Write(At(t,Old(32).Path),0,[1]));
        Refused("compressed",t=>t.Write(At(t,Old(39).Path),1,[2]));
        Refused("resource",t=>t.Delete(At(t,Old(30).Path)));
        Refused("hidden",t=>t.Create(@"\hidden",false,2));
        Refused("read-only",t=>t.Basic(At(t,@"\empty"),WorkspaceTree.ReadOnly,0,0,0,0));
        Refused("time",t=>t.Basic(At(t,@"\empty"),uint.MaxValue,1,0,0,0));
        Refused("protected-time",t=>t.Basic(At(t,Old(34).Path),uint.MaxValue,time,0,0,0));
        Refused("hash",t=>{t.Create(@"\13976149490633136",true,0);t.Create(@"\30014987371679333",true,0);});
        Refused("normalization",t=>{t.Create(@"\é",false,0);t.Create("\\e\u0301",false,0);});
        Refused("sparse-huge",t=>t.Resize(t.Create(@"\huge",false,0),long.MaxValue));
        Refused("allocation",t=>t.Resize(t.Create(@"\full",false,0),818*4096));
        Require(Convert.ToHexString(SHA256.HashData(source))==pin && session.WorkspaceIdentity()==identity,
            "mother image, projection and session still intact");
        Console.WriteLine($"PASS  {count-start} projection checks");
    }
}
