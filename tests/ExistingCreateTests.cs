using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;
using Addition=Apfs.Reader.Transactions.ExistingVolume.Addition;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingCreateTests()
    {
        int start=count;
        foreach(bool fold in new[]{false,true})
        {
            var original=ExistingFixture(fold);
            var source=new ExistingVolume(original);
            ulong first=source.NextFileId;
            Require(first==66,"pinned next file");
            var photo=ExistingBody(77,8193);
            var plan=Revision.Create(source,[new(2,"相册",null),new(first,"Résumé",null),
                new(first+1,"图像.raw",photo),new(first,"zero",[]),new(19,"new.bin",[1,2])],ExistingStamp);
            photo.AsSpan().Clear();
            var change=new Revision.Publication(plan);
            var image=change.Snapshot(PublicationStage.Clean);
            var created=new ExistingVolume(image);
            Require(created.NextFileId==first+5 && created.Volume.FileCount==source.Volume.FileCount+3 &&
                created.Volume.DirectoryCount==source.Volume.DirectoryCount+2 && created.DataPages==93,
                "file numbers, counts and three-block data");
            using var file=new BufferSource(image);
            var box=new Container(file);
            var tree=Open(file);
            Require(tree.Find("相册") is {IsFolder:true,ObjectId:66} &&
                tree.Find("相册/Résumé")?.OriginalName=="Résumé" &&
                Contents(tree,"相册/Résumé/图像.raw").AsSpan().SequenceEqual(ExistingBody(77,8193)) &&
                Contents(tree,"相册/zero").Length==0 && Contents(tree,"dir/new.bin").SequenceEqual(new byte[]{1,2}),
                "names, wide data, empty file and existing folder");
            Require(Contents(tree,"hardlink").AsSpan().SequenceEqual("\uf8ff File System\n"u8),
                "existing contents unchanged");
            var prior=box.Inspect(box.Checkpoints.Single(x=>x.Xid==4));
            var before=prior.Read(prior.Volumes.Single());
            Require(before.Find("相册")==null && before.Find("dir/new.bin")==null &&
                prior.CheckSpace(before).Consistent,"prior namespace and allocation");
            var again=Revision.Create(created,[new(first+1,"index.txt",[65])],ExistingStamp+100);
            var added=new Revision.Publication(again).Snapshot(PublicationStage.Clean);
            using var reopened=new BufferSource(added);
            Require(Open(reopened).Find("相册/Résumé/index.txt")?.ObjectId==71,"continue nested folder later");

            void Fail(params Addition[] batch)=>Reject<InvalidDataException>(
                ()=>Revision.Create(source,batch,ExistingStamp),"invalid addition batch");
            Fail();
            foreach(var name in new[]{"", ".", "..", ".hidden", "NUL", "a\\b", "A:B", "a/b", "ok ", new string('x',241), "empty",
                "HARDLINK", "nfc_te\u0301stfile\u0300", new string('x',256), "\ud800"})
                Fail(new Addition(2,name,[]));
            foreach(ulong id in new ulong[]{0,1,3,16,18,20,23,24,33,66,999})
                Fail(new Addition(id,"item",[]));
            Fail(new(2,"same",null),new(2,"same",[]));
            Fail(new(2,"one",[9]),new(first,"file",[]));
            Fail(new(2,"first",[1]),new(2,"test",[2]),new(2,"TEST",[]));
            Fail(new(2,"á",[]),new(2,"á",[]));
            Fail(new(2,"á",[]),new(2,"Á",[]));
            Fail(new Addition(2,"wide",new byte[819*4096+1]));
            if(fold)Fail(new(2,"Straße",[]),new(2,"STRASSE",[]));
            else
            {
                var pair=Revision.Create(source,[new(2,"Straße",[]),new(2,"STRASSE",[])],ExistingStamp);
                var result=new Revision.Publication(pair).Snapshot(PublicationStage.Clean);
                using var memory=new BufferSource(result);
                var volume=Open(memory);
                Require(volume.Find("Straße")?.ObjectId==first && volume.Find("STRASSE")?.ObjectId==first+1,
                    "distinct spelling on case-sensitive volume");
            }
            Reject<OperationCanceledException>(()=>Revision.Create(source,[new(2,"copy",[])],ExistingStamp,new(true)),
                "cancel addition");
            Require(source.NextFileId==first && change.Snapshot(PublicationStage.Blank).SequenceEqual(original),
                "no consumed ids or changed source on failure");
            var bad=original.ToArray();
            var p=bad.AsSpan((int)source.Volume.Block*4096,4096);
            WriteUInt64LittleEndian(p[176..],65);
            FixtureChecksum(p);
            Reject<InvalidDataException>(()=>Revision.Create(new(bad),[new(2,"bad",[])],ExistingStamp),
                "refuse stale next object ID");
        }

        var generator=new VolumeTransaction(4,[new(2,"seed",[])]);
        var input=new ExistingVolume(generator.Snapshot(PublicationStage.Blank));
        var additions=Enumerable.Range(0,220).Select(i=>new Addition(2,$"sample-{i}",[(byte)i])).ToArray();
        var bulk=new Revision.Publication(Revision.Create(input,additions,ExistingStamp));
        var bytes=bulk.Snapshot(PublicationStage.Clean);
        var output=new ExistingVolume(bytes);
        Require(output.NextFileId==236 && output.Volume.FileCount==220 &&
            output.CatalogPages>2 && output.References.PageCount>1,"single transaction splits both trees");
        using var data=new BufferSource(bytes);
        var catalog=Open(data);
        for(int i=0;i<220;i++)Require(Contents(catalog,$"sample-{i}").Single()==i,"read bulk addition");
        Console.WriteLine($"PASS  {count-start} existing volume creation checks");
    }
}
