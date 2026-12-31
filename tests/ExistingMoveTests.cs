using Apfs.Core;
using Apfs.Reader.Transactions;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;
using Location=Apfs.Reader.Transactions.ExistingVolume.Location;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingMoveTests()
    {
        int start=count;
        foreach(bool fold in new[]{false,true})
        {
            var sample=ExistingFixture(fold);
            var seed=new ExistingVolume(sample);
            ulong t=ExistingStamp;
            ulong Time()=>t+=1000;
            var old=ExistingBody(1,513);
            var saved=ExistingBody(2,9017);
            byte[] Commit(Revision plan)=>new Revision.Publication(plan).Snapshot(PublicationStage.Clean);
            var add=Revision.Create(seed,[new(2,"A",null),new(2,"B",null),new(66,"Nested",null),
                new(68,"report",old),new(67,"temporary",saved)],Time());
            var basis=Commit(add);
            var source=new ExistingVolume(basis);
            var report=new Location(69,68,"report");
            var temp=new Location(70,67,"temporary");
            Require(source.NextFileId==71,"high water after additions");

            void Deny(Action call)=>Reject<InvalidDataException>(call,"invalid or stale namespace operation");
            foreach(var bad in new Location[]{new(2,1,"root"),new(3,1,"private-dir"),new(16,2,".fseventsd"),
                new(17,16,"fseventsd-uuid"),new(20,2,"hardlink"),new(20,19,"file"),new(23,2,"symlink-file"),
                new(30,19,"resourcefork"),new(34,19,"xattr-large"),new(37,19,"compressed-zlib-fork"),
                new(66,2,"B"),new(68,67,"Nested"),new(69,68,"Report"),new(71,68,"report")})
            {
                Deny(()=>Revision.Delete(source,bad,Time()));
                Deny(()=>Revision.Move(source,bad,2,"out",Time()));
            }
            Deny(()=>Revision.Delete(source,new(66,2,"A"),Time()));
            Deny(()=>Revision.Move(source,new(66,2,"A"),66,"sub",Time()));
            Deny(()=>Revision.Move(source,new(66,2,"A"),68,"sub",Time()));
            Deny(()=>Revision.Move(source,report,16,"sub",Time()));
            Deny(()=>Revision.Move(source,report,69,"sub",Time()));
            Deny(()=>Revision.Move(source,report,68,"report",Time()));
            Deny(()=>Revision.Move(source,report,67,"temporary",Time()));
            Deny(()=>Revision.Move(source,report,67,"temporary",Time(),69));
            Deny(()=>Revision.Move(source,report,67,"Temporary",Time(),70));
            Deny(()=>Revision.Move(source,report,2,"A",Time(),66));
            Deny(()=>Revision.Move(source,report,2,"hardlink",Time(),20));
            Deny(()=>Revision.Move(source,new(68,66,"Nested"),67,"temporary",Time(),70));
            Deny(()=>Revision.Move(source,report,2,"../unsafe",Time()));
            Reject<OperationCanceledException>(()=>Revision.Delete(source,report,Time(),new(true)),"cancel delete");
            Require(Commit(Revision.Move(source,report,68,"REPORT",Time())).Length==basis.Length,
                "case-only name change");

            var rename=Revision.Move(source,new(66,2,"A"),2,"相册",Time());
            Require(rename.PayloadPages.Length==0 && rename.RetiredData.Length==0,"metadata-only folder rename");
            var renamed=Commit(rename);
            using(var file=new BufferSource(renamed))
            {
                var tree=Open(file);
                Require(tree.Find("A")==null && tree.Find("相册/Nested/report")?.ObjectId==69 &&
                    Contents(tree,"相册/Nested/report").SequenceEqual(old),"folder and subtree");
            }
            var moved=Commit(Revision.Move(new(renamed),new(68,66,"Nested"),67,"Final",Time()));
            using(var file=new BufferSource(moved))
            {
                var tree=Open(file);
                Require(tree.Find("相册/Nested")==null && Contents(tree,"B/Final/report").SequenceEqual(old) &&
                    Contents(tree,"B/temporary").SequenceEqual(saved),"move keeps descendants and payloads");
            }

            var before=new ExistingVolume(moved);
            var replace=Revision.Move(before,temp,68,"report",Time(),69);
            Require(replace.RetiredData.Length==1 && replace.PayloadPages.Length==0,"only old destination retired");
            var transaction=new Revision.Publication(replace);
            foreach(var stage in Enum.GetValues<PublicationStage>())
            {
                var bytes=transaction.Snapshot(stage);
                using var file=new BufferSource(bytes);
                var tree=Open(file);
                bool final=stage>=PublicationStage.Checkpoint;
                Require((tree.Find("B/temporary")==null)==final &&
                    tree.Find("B/Final/report")?.ObjectId==(final?70UL:69UL) &&
                    Contents(tree,"B/Final/report").SequenceEqual(final?saved:old),"replacement visible atomically");
            }
            var replaced=transaction.Snapshot(PublicationStage.Clean);
            var after=new ExistingVolume(replaced);
            Require(after.Volume.FileCount==seed.Volume.FileCount+1 && after.DataPages==seed.DataPages+3 &&
                after.NextFileId==71,"replacement counters");
            Deny(()=>Revision.Delete(after,report,Time()));
            Deny(()=>Revision.Delete(after,temp,Time()));
            var remove=Revision.Delete(after,new(70,68,"report"),Time());
            Require(remove.RetiredData.Length==3,"delete owns three blocks");
            var dropped=Commit(remove);
            using(var file=new BufferSource(dropped))
            {
                var box=new Container(file);
                var prior=box.Inspect(box.Checkpoints[1]);
                var tree=prior.Read(prior.Volumes.Single());
                Require(Open(file).Find("B/Final/report")==null &&
                    Contents(tree,"B/Final/report").SequenceEqual(saved),"retained view keeps deleted bytes");
            }
            var recreate=Commit(Revision.Create(new(dropped),[new(68,"report",[8])],Time()));
            using(var file=new BufferSource(recreate))
                Require(Open(file).Find("B/Final/report")?.ObjectId==71,"never recycle deleted IDs");
            var fresh=new ExistingVolume(recreate);
            Deny(()=>Revision.Delete(fresh,new(70,68,"report"),Time()));
            Deny(()=>Revision.Move(fresh,new(71,68,"report"),68,"new",Time(),70));
            var image=Commit(Revision.Delete(fresh,new(71,68,"report"),Time()));
            foreach(var location in new Location[]{new(68,67,"Final"),new(67,2,"B"),new(66,2,"相册")})
                image=Commit(Revision.Delete(new(image),location,Time()));
            var finish=new ExistingVolume(image);
            Require(finish.Volume.FileCount==seed.Volume.FileCount &&
                finish.Volume.DirectoryCount==seed.Volume.DirectoryCount && finish.DataPages==seed.DataPages &&
                finish.NextFileId==72 && finish.References.Records.Zip(seed.References.Records)
                    .All(p=>ExistingSame(p.First,p.Second)),"balanced counters and original extents");
            using var last=new BufferSource(image);
            var reopened=Open(last);
            Require(reopened.Find("相册")==null && reopened.Find("B")==null &&
                Contents(reopened,"dir/file").SequenceEqual(Contents(reopened,"hardlink")) &&
                ExistingFixture(fold).SequenceEqual(sample),"original files and input stand");
        }
        Console.WriteLine($"PASS  {count-start} native rename, replace and delete checks");
    }
}
