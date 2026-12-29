using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void RejectFresh(Action operation,string reason,params string[] expected)
    {
        Reject<InvalidDataException>(()=>
        {
            try{operation();}
            catch(InvalidDataException error)
            {
                string text=Display.Error(error);
                Require(text.Length<=256 && !WindowsNames.HasDisplayControl(text) &&
                    expected.All(word=>text.Contains(word,StringComparison.Ordinal)),reason+" message: "+text);
                throw;
            }
        },reason);
    }

    public static void LabFreshWorkspaceTests(string root)
    {
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-copy-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("FRESH WORKSPACE  "+folder);
        string Local(string name)=>Path.Combine(folder,name);
        FileStream Stream(string name,bool create=true)=>new(Local(name),create?FileMode.CreateNew:FileMode.Open,
            FileAccess.ReadWrite,FileShare.None,1);
        WorkspaceLog Log(string id,string name,bool create=true)=>new(Stream(name,create),id,create);
        static WorkspaceTree Tree(Session s,WorkspaceLog log)=>new(s.Catalog!,log,()=>1L<<30);
        static string OpenVolume(Session s)
        {
            var view=s.Inspect(s.Layout.Single());
            s.Read(view.Selection.Volumes.Single());
            Require(s.CheckSpace().Consistent,"fresh workspace source allocation");
            return s.WorkspaceIdentity();
        }
        string Store(FreshImage image,string name)
        {
            string digest=Materialize(image,Local(name));
            image.VerifyWorkspace();
            Console.WriteLine(name+"  "+digest);
            return digest;
        }
        static int NoData(ulong id,long at,Span<byte> destination)=>throw new Exception("unexpected payload");
        using var empty=Fresh(4,[],NoData);
        string seed=Materialize(empty,Local("empty.apfs"));
        string first;
        byte[] original=new byte[196701];
        new Random(4501).NextBytes(original);
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc(),stamp=epoch+FreshTime/100;
        const string path=@"\相册\2026 📷\Café.bin";
        using(var s=Session.Image(Local("empty.apfs")))
        {
            string id=OpenVolume(s);
            string untrusted=FreshCatalog.Shown("测试\r\n\u202e\u2066\u2028\u001b”📷");
            Require(!WindowsNames.HasDisplayControl(untrusted) && untrusted.StartsWith("“测试",StringComparison.Ordinal) &&
                untrusted.EndsWith("📷”",StringComparison.Ordinal) && untrusted.Count(c=>c=='”')==1,
                "displayed leaf cannot inject a new line, direction override or closing quote");
            using(var log=Log(id,"naming"))
            {
                var tree=Tree(s,log);
                string prefix=new('字',63);
                var file=tree.Create("\\"+prefix+"📷"+new string('x',180),false,0);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"safe clipping",prefix+"…”","缩短","240");
                tree.Rename(file,@"\13976149490633136",false);
                tree.Create(@"\30014987371679333",false,0);
                using var exported=FreshWorkspace.Export(s,tree);
                var siblings=InspectFresh(exported);
                Require(siblings.Root.Children.Select(e=>e.Name).SequenceEqual(
                    new[]{"13976149490633136","30014987371679333"}),"both distinct colliding names survive export");
            }
            using(var log=Log(id,"folder-flags"))
            {
                var tree=Tree(s,log);
                var dir=tree.Create(@"\照片",true,0);
                tree.Basic(dir,2|4|0x100,0,0,0,0);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"multiple flags on a directory","照片","隐藏","系统","临时","工作区");
                tree.Basic(dir,2|4,0,0,0,0);
                tree.Basic(tree.Root,1,0,0,0,0);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"root attributes","根目录","只读");
            }
            using(var log=Log(id,"first"))
            {
                var tree=Tree(s,log);
                using(var plain=FreshWorkspace.Export(s,tree))
                    Require(InspectFresh(plain).Root.Children.Count==0 && tree.Generation==0,"fresh empty source");
                var stale=Tree(s,log);
                tree.Create(@"\相册",true,0);
                tree.Create(@"\相册\2026 📷",true,WorkspaceTree.Archive);
                tree.Create(@"\空目录",true,0);
                tree.Create(@"\空文件",false,0);
                tree.Create(path,false,0);
                var temp=tree.Create(@"\~save.tmp",false,0);
                tree.Write(temp,0,original);
                tree.Rename(temp,path,true);
                tree.Basic(temp,uint.MaxValue,stamp,stamp+1,stamp+2,stamp+3);
                tree.Delete(tree.Create(@"\gone",false,0));
                Reject<InvalidDataException>(()=>FreshWorkspace.Export(s,stale),"stale tree");
                temp.DeletePending=true;
                Reject<InvalidDataException>(()=>FreshWorkspace.Export(s,tree),"pending deletion");
                temp.DeletePending=false;
                var item=temp.Info;
                temp.Body.Item=item with{Access=stamp+99};
                Reject<InvalidDataException>(()=>FreshWorkspace.Export(s,tree),"live metadata not committed");
                temp.Body.Item=item;
                Reject<OperationCanceledException>(()=>FreshWorkspace.Export(s,tree,cancel:new(true)),"cancel export");
            }
            using(var log=Log(id,"first",false))
            {
                var tree=Tree(s,log);
                long generation=tree.Generation,bytes=tree.StoredBytes;
                using var image=FreshWorkspace.Export(s,tree);
                first=Store(image,"first.apfs");
                Require(tree.Generation==generation && tree.StoredBytes==bytes && !tree.Failed &&
                    s.ImageCheck!.StoredSha256.Equals(seed,StringComparison.OrdinalIgnoreCase),"read-only input");
                tree.Create(@"\later",false,0);
                Reject<InvalidDataException>(()=>image.VerifyWorkspace(),"commit changed after planning");
                var buffer=new byte[4<<20];
                buffer.AsSpan().Fill(0xff);
                Reject<InvalidDataException>(()=>image.Read(0,buffer),"provider rejects changed revision");
                Require(!buffer.AsSpan().ContainsAnyExcept((byte)0),"failed image read cleared");
            }
            using(var log=Log(new string('A',64),"foreign"))
                RejectFresh(()=>FreshWorkspace.Export(s,Tree(s,log)),"different workspace source","不匹配","原镜像");
            using(var log=Log(id,"flags"))
            {
                var tree=Tree(s,log);
                var n=tree.Create(@"\flags",false,0);
                foreach(uint flag in new uint[]{1|4,2|4,4,0x104,0x2004})
                {
                    tree.Basic(n,flag,0,0,0,0);
                    using var flagged=FreshWorkspace.Export(s,tree);
                    var view=InspectFresh(flagged);
                    var item=view.Find("flags")!;
                    Require(WindowsFileHints.Read(view,item)==(flag&0x2104) && item.Inode!.IsHidden==((flag&2)!=0) &&
                        item.Inode.Permissions==((flag&1)!=0?"0444":"0644"),"separate DOS attributes "+flag);
                    flagged.VerifyWorkspace();
                }
                tree.Basic(n,0,0,0,0,0);
                var folderFlag=tree.Create(@"\locked-dir",true,1);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"unsupported ReadOnly folder","locked-dir","只读");
                tree.Basic(folderFlag,0,0,0,0,0);
                tree.Basic(n,0,epoch,0,0,0);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"unrepresentable date","flags","创建时间","UTC");
                tree.Basic(n,0,stamp,0,0,0);
                tree.Rename(n,"\\Cafe\u0301",false);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"Windows normalizes name","Cafe\u0301","改名","NFC");
                tree.Rename(n,@"\large",false);
                tree.Resize(n,4L<<20);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"no capacity","4 MiB","新镜像容量不足","更大");
            }
            using(var log=Log(id,"hidden-source"))
            {
                var tree=Tree(s,log);
                var folderItem=tree.Create(@"\Private",true,2);
                var child=tree.Create(@"\Private\document",false,2);
                tree.Write(child,0,[17,12,9]);
                tree.Create(@"\Visible",false,0);
                tree.Basic(child,0x2127,0,0,0,0);
                tree.Basic(folderItem,0x2006,0,0,0,0);
                tree.Create(@"\ReadOnly",false,1);
                tree.Basic(tree.Root,2,0,0,0,0);
                RejectFresh(()=>FreshWorkspace.Export(s,tree),"hidden root","根目录","隐藏");
                tree.Basic(tree.Root,0,0,0,0,0);
                using var image=FreshWorkspace.Export(s,tree);
                var copy=InspectFresh(image);
                var hidden=copy.Find("Private")!;
                Require(hidden.Inode!.BsdFlags==0x8000 && hidden.Children.Single().Inode!.BsdFlags==0x8000 &&
                    copy.Find("Visible")!.Inode!.BsdFlags==0 && copy.Root.Inode!.BsdFlags==0 &&
                    folderItem.Info.Attributes==0x2016 && child.Info.Attributes==0x2127 &&
                    hidden.Children.Single().Inode!.Permissions=="0444" && copy.Find("ReadOnly")!.Inode!.Mode==0x8124 &&
                    copy.Find("Visible")!.Inode!.Mode==0x81a4,"independent Hidden and ReadOnly flags");
                Reject<InvalidDataException>(()=>FreshWorkspace.Describe(copy.Find("ReadOnly")!),
                    "transaction source refuses ReadOnly mode");
                Require(WindowsFileHints.Read(copy,hidden)==0x2004 &&
                    WindowsFileHints.Read(copy,hidden.Children.Single())==0x2104,"folder and child have separate hints");
                Reject<InvalidDataException>(()=>FreshWorkspace.Describe(hidden),"transaction source still strict");
                Store(image,"hidden.apfs");
            }
            using(var changed=Session.Image(Local("hidden.apfs")))
            using(var log=Log(OpenVolume(changed),"hidden-edit"))
            {
                var c=changed.Catalog!;
                var recovery=new WorkspaceTree(c,log,()=>1L<<30);
                Require(recovery.Find(@"\Private")!.Info.Attributes==0x10 &&
                    recovery.Find(@"\Private\document")!.Info.Attributes==0x20,"recovery still exposes every item");
                Reject<InvalidDataException>(()=>FreshWorkspace.Export(changed,recovery),"cannot silently drop source flags");
                var editor=new WorkspaceTree(c,log,()=>1L<<30,imageAttributes:true);
                var file=editor.Find(@"\Private\document")!;
                Require(editor.Find(@"\Private")!.Info.Attributes==0x2016 && file.Info.Attributes==0x2127 &&
                    !file.CanEdit && editor.Find(@"\ReadOnly")!.Info.Attributes==0x21,
                    "reopen hidden folder and read-only files from standalone APFS");
                editor.Basic(file,0x80,0,0,0,0);
                editor.Rename(file,@"\Private\renamed",false);
                editor.Write(file,1,[54]);
                using var next=FreshWorkspace.Export(changed,editor);
                var view=InspectFresh(next);
                var parent=view.Find("Private")!;
                var entry=parent.Children.Single();
                byte[] content=new byte[3];
                view.Read(entry,0,content);
                Require(parent.Inode!.IsHidden && entry.Name=="renamed" && entry.Inode!.BsdFlags==0 &&
                    entry.Attributes.Count==0 && WindowsFileHints.Read(view,parent)==0x2004 &&
                    entry.Inode.Permissions=="0644" && view.Find("ReadOnly")!.Inode!.Mode==0x8124 &&
                    content.AsSpan().SequenceEqual(new byte[]{17,54,9}),"clear one child, retain parent and content");
                next.VerifyWorkspace();
            }
            using(var log=Log(id,"tail"))
            {
                var tree=Tree(s,log);
                tree.Create(@"\old",false,0);
                log.Append("not committed"u8);
                Reject<InvalidDataException>(()=>FreshWorkspace.Export(s,tree),"uncommitted append");
            }
            using(var log=Log(id,"tail",false))
            {
                Require(log.RecoveredTailBytes>0,"torn log recovered");
                RejectFresh(()=>FreshWorkspace.Export(s,Tree(s,log)),"no fallback to earlier commit","未提交","保留","日志");
            }
            static void Flip(FileStream stream,long offset)
            {
                stream.Position=offset;
                int value=stream.ReadByte();
                Require(value>=0,"fault injection inside synthetic log");
                stream.Position=offset;
                stream.WriteByte((byte)(value^1));
                stream.Flush(true);
            }
            foreach(string failure in new[]{"corrupt","late-block","late-seal"})
            {
                using var stream=Stream(failure);
                using var log=new WorkspaceLog(stream,id,true);
                var tree=Tree(s,log);
                var file=tree.Create(@"\corrupt",false,0);
                tree.Write(file,0,original);
                long offset=file.Info.Data!.Blocks[0].Offset+100;
                if(failure=="corrupt")
                {
                    Flip(stream,offset);
                    RejectFresh(()=>FreshWorkspace.Export(s,tree),"corrupt data block","corrupt","工作区数据块","保留");
                }
                else
                {
                    using var planned=FreshWorkspace.Export(s,tree);
                    planned.Read(0,new byte[planned.Length]);
                    Flip(stream,failure=="late-block"?offset:stream.Length-13);
                    RejectFresh(()=>planned.VerifyWorkspace(),"invalid after last read "+failure,
                        failure=="late-block"?"corrupt":"最新完整提交","保留","日志");
                }
                Require(log.Faulted,"log stopped after corrupt data "+failure);
            }
        }

        using(var s=Session.Image(Local("first.apfs")))
        {
            string id=OpenVolume(s);
            var c=s.Catalog!;
            Require(s.ImageCheck!.StoredSha256.Equals(first,StringComparison.OrdinalIgnoreCase) &&
                c.Root.Descendants().Count()==5 && c.Find(@"\空目录")!.IsFolder && c.Find(@"\空文件")!.Length==0 &&
                Contents(c,path).SequenceEqual(original),"materialized first volume");
            var before=c.Find(path)!.Inode!;
            Require(before.Created.Word==FreshTime && before.Accessed.Word==FreshTime+100 &&
                before.Modified.Word==FreshTime+200 && before.Changed.Word==FreshTime+300,"all four file dates");
            using var log=Log(id,"second");
            var tree=Tree(s,log);
            var edited=tree.Find(path)!;
            tree.Write(edited,65535,"XYZ"u8);
            tree.Resize(edited,160000);
            tree.Resize(edited,185000);
            tree.Rename(tree.Find(@"\相册")!,@"\Archived",false);
            tree.Delete(tree.Find(@"\空文件")!);
            tree.Delete(tree.Find(@"\空目录")!);
            tree.Write(tree.Create(@"\说明.txt",false,0),3,"ok"u8);
            using var image=FreshWorkspace.Export(s,tree,16);
            Store(image,"second.apfs");
            var result=InspectFresh(image);
            var expected=new byte[185000];
            original.AsSpan(0,160000).CopyTo(expected);
            "XYZ"u8.CopyTo(expected.AsSpan(65535));
            Require(result.Capacity==16L<<20 && result.Volume.Uuid!=c.Volume.Uuid &&
                result.Root.Descendants().Count()==4 && Contents(result,@"\Archived\2026 📷\Café.bin").SequenceEqual(expected) &&
                Contents(result,@"\说明.txt").SequenceEqual(new byte[]{0,0,0,111,107}) &&
                Contents(c,path).SequenceEqual(original),"second edit, inherited pages, sparse bytes and names");
        }
        using(var s=Session.Image(Local("second.apfs")))
        {
            using var log=Log(OpenVolume(s),"third");
            using var image=FreshWorkspace.Export(s,Tree(s,log),4);
            Require(InspectFresh(image).Root.Descendants().Count()==4,"reopen and resize second result");
        }

        var dated=NewItem(16,2,"file",0) with{Created=FreshTime+57,Accessed=FreshTime+321};
        using(var image=Fresh(4,[dated],NoData))Materialize(image,Local("dates.apfs"));
        using(var s=Session.Image(Local("dates.apfs")))
        {
            using var log=Log(OpenVolume(s),"preserve");
            var tree=Tree(s,log);
            tree.Rename(tree.Find(@"\file")!,@"\renamed",false);
            using var image=FreshWorkspace.Export(s,tree);
            var inode=InspectFresh(image).Find("renamed")!.Inode!;
            Require(inode.Created.Word==dated.Created && inode.Accessed.Word==dated.Accessed,"sub-FILETIME dates");
        }
        using(var image=Fresh(4,[dated with{Name="alias."}],NoData))Materialize(image,Local("alias.apfs"));
        using(var s=Session.Image(Local("alias.apfs")))
        {
            using var log=Log(OpenVolume(s),"alias");
            Require(s.Catalog!.Root.Children.Single().Renamed,"projection alias present");
            Reject<InvalidDataException>(()=>FreshWorkspace.Export(s,Tree(s,log)),"aliased source");
        }
        using(var stream=Stream("changed.apfs"))
        {
            var data=new byte[empty.Length];
            empty.Read(0,data);
            data[^1]=0x44;
            stream.Write(data);
        }
        using(var s=Session.Image(Local("changed.apfs")))
        {
            using var log=Log(OpenVolume(s),"changed");
            RejectFresh(()=>FreshWorkspace.Export(s,Tree(s,log)),"noncanonical unused bytes","标准单卷格式","原始","保留");
        }
        Console.WriteLine("PASS  fresh workspace checks "+(count-start));
    }
}
