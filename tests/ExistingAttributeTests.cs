using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using static System.Buffers.Binary.BinaryPrimitives;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Modify one field in the root leaf of a generated single-leaf
    // catalog. Re-encode the whole page, including its checksum.
    static byte[] AttributeSample(ulong id,Action<byte[]> edit,params ImageTreeRecord[] extra)
    {
        const int B=4096;
        var fixture=new VolumeTransaction(4,[new(2,"folder",null),new(16,"item",[1,2,3])]);
        var data=fixture.Snapshot(PublicationStage.Clean);
        var source=new ExistingVolume(data);
        ulong root=source.Volume.RootId;
        int block=source.Metadata.Single(i=>ReadUInt64LittleEndian(data.AsSpan(i*B+8))==root);
        var rows=source.Catalog.Records;
        edit(rows.Single(r=>ExistingKey(r)==((3UL<<60)|id)).Value);
        var tree=ImageTree.Plan(ImageTreeKind.Catalog,rows.Concat(extra),source.Catalog.LongestKey,
            source.Catalog.LongestValue,names:source.Names);
        Require(source.CatalogPages==1 && tree.PageCount==1,"single attribute sample leaf");
        tree.Encode(source.Checkpoint.Xid,[root])[root].CopyTo(data,block*B);
        return data;
    }

    static partial class WorkspaceCalls
    {
        internal static void ExistingAttributeCases(string root)
        {
            foreach(bool fold in new[]{false,true})
            {
                Visibility(root,fold);
                ReadOnlyCopy(root,fold);
            }
            NonstandardModes(root);
            foreach(ulong id in new ulong[]{16,17})
            foreach(uint extra in new uint[]{2,4,0x20000,0x80000000})
            {
                uint flags=InodeInfo.HiddenFlag|extra;
                var data=AttributeSample(id,bytes=>WriteUInt32LittleEndian(bytes.AsSpan(68),flags));
                var volume=new ExistingVolume(data);
                var view=volume.View.Find(id==16?"folder":"folder/item")!.Inode!;
                Require(view.BsdFlags==flags,"complete flags in control");
                Reject<InvalidDataException>(()=>new ExistingVolume.Revision(volume,17,[2],ExistingStamp),
                    "ancestor or file has a second BSD flag");
                Reject<InvalidDataException>(()=>ExistingVolume.Revision.Delete(volume,new(17,16,"item"),ExistingStamp),
                    "protected removal");
                Require(Contents(volume.View,"folder/item") is [1,2,3] && view.BsdFlags==flags,
                    "rejected edit keeps data and flags");
            }
        }

        static void Visibility(string root,bool fold)
        {
            const uint hidden=WorkspaceTree.Hidden;
            string prefix=Path.Combine(root,fold?"fold":"case");
            string input=prefix+"-base.apfs",saved=prefix+"-hidden.apfs",cleared=prefix+"-visible.apfs";
            string journal=prefix+"-hidden.apfswork";
            var raw=ExistingFixture(fold);
            WriteSeed(input,raw);
            string seal;
            using(var owner=new Durable(input,saved))
            using(var lab=new Lab(owner.Binding.Source.View,journal,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var dir=lab.New(@"\stage",hidden,Directory);
                var item=lab.New(@"\stage\pending",hidden);
                var link=lab.Open(@"\hardlink");
                var alias=lab.Open(@"\dir\file");
                Require(lab.Fs.SetBasicInfo(link.Node,link.Desc,hidden,0,0,0,0,out _)==0 &&
                    lab.Fs.GetFileInfo(alias.Node,alias.Desc,out var attrs)==0 && (attrs.FileAttributes&hidden)!=0,
                    "visibility belongs to both names");
                Require(lab.Put(item,[1,2,3])==0 && lab.Fs.Flush(null!,null!,out _)==0 && owner.Xid==5,
                    "initial visibility flush "+lab.Counters.LastError);
                long generation=lab.Log.Generation;
                Require(lab.Fs.SetBasicInfo(item.Node,item.Desc,hidden|WorkspaceTree.Offline,0,0,0,0,out _)
                    ==STATUS_NOT_SUPPORTED && lab.Log.Generation==generation,"reject extra attributes before append");
                Require(lab.Put(item,[9],1)==0 &&
                    lab.Fs.Rename(item.Node,item.Desc,@"\stage\pending",@"\stage\done",false)==0 &&
                    lab.Fs.Rename(dir.Node,dir.Desc,@"\stage",@"\result",false)==0,
                    "save through hidden parent and rename both");
                var temp=lab.New(@"\result\discard",hidden);
                Require(lab.Fs.Flush(null!,null!,out _)==0 && owner.Xid==6,"rename checkpoint");
                lab.Close(temp,CleanupDelete);
                lab.Close(item);lab.Close(dir);lab.Close(link);lab.Close(alias);
                Require(lab.Fs.Drain() && owner.Xid==7 && lab.Stops==0,"remove hidden temporary file");
                seal=lab.Log.Fingerprint!;
                owner.Commit();
            }

            static void Check(Catalog catalog,bool show)
            {
                foreach(string path in new[]{"result","result/done","hardlink","dir/file"})
                    Require(catalog.Find(path)?.Inode?.BsdFlags==(show?0:InodeInfo.HiddenFlag),
                        "BSD visibility for "+path);
                Require(catalog.Find("result/discard")==null && catalog.Find("stage")==null &&
                    Contents(catalog,"result/done") is [1,9,3],"saved visible hierarchy");
            }

            var source=new ExistingVolume(raw);
            string identity=source.WorkspaceId();
            using(var file=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
            using(var log=new WorkspaceLog(file,identity,false))
            {
                var receipt=WorkspaceReceipt.Capture(log,file,identity,seal);
                Check(ExistingVolume.Editor.Rebuild(source,log,receipt).View,false);
            }
            var savedBytes=File.ReadAllBytes(saved);
            using(var owner=new Durable(saved,cleared))
            using(var lab=new Lab(owner.Binding.Source.View,prefix+"-clear.apfswork",barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                Check(owner.Binding.Source.View,false);
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                foreach(string path in new[]{@"\result\done",@"\dir\file",@"\result"})
                {
                    var file=lab.Open(path);
                    Require(lab.Fs.GetFileInfo(file.Node,file.Desc,out var info)==0 &&
                        (info.FileAttributes&hidden)!=0,"reopened visibility");
                    Require(lab.Fs.SetBasicInfo(file.Node,file.Desc,WorkspaceTree.Normal,0,0,0,0,out _)==0,
                        "clear visibility");
                    lab.Close(file);
                }
                Require(lab.Fs.Drain() && owner.Xid==8 && lab.Stops==0,"publish visible names");
                owner.Commit();
            }
            Check(new ExistingVolume(File.ReadAllBytes(cleared)).View,true);
            Require(File.ReadAllBytes(input).SequenceEqual(raw) && File.ReadAllBytes(saved).SequenceEqual(savedBytes),
                "original and prior copy unchanged");
        }
    }
}
