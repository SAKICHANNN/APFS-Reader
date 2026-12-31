using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Binary stdout only. No supplied path, external writer or mount.
    public static void ExistingInterop(bool fold)
    {
        using var output=Console.OpenStandardOutput();
        void Emit(byte[] image)
        {
            using var file=new BufferSource(image);
            var catalog=Open(file);
            var entry=catalog.Find("dir/compressed-lzfse-fork");
            Require(entry!=null && catalog.ComputeHash(entry)==
                "5f46d97f947137dcf974fc19914c547acd18fcdb25124c846c1100f8b3fbca5f",
                "LZFSE decoded control");
            output.Write(image);
        }
        var image=ExistingFixture(fold);
        Emit(image);
        for(int i=5;i<=26;i++)
        {
            var plan=new ExistingVolume.Revision(new(image),20,ExistingBody(i,ExistingLength(i)),
                ExistingStamp+1000*(ulong)i);
            var publication=new Publication(plan);
            if(i is 5 or 21)
            {
                Emit(publication.Snapshot(PublicationStage.Map));
                Emit(publication.Snapshot(PublicationStage.Checkpoint));
            }
            image=publication.Snapshot(PublicationStage.Clean);
            if(i is 5 or 7 or 8 or 15 or 21 or 26)Emit(image);
        }
        var fill=new ExistingVolume.Revision(new(image),18,[2,4,6],ExistingStamp+50_000);
        image=new Publication(fill).Snapshot(PublicationStage.Clean);
        Emit(image);

        ulong Time(int xid)=>ExistingStamp+100_000+(ulong)xid*1000;
        void Commit(ExistingVolume.Revision plan,bool withCuts=false)
        {
            var publish=new Publication(plan);
            if(withCuts)
            {
                Emit(publish.Snapshot(PublicationStage.Map));
                Emit(publish.Snapshot(PublicationStage.Checkpoint));
            }
            image=publish.Snapshot(PublicationStage.Clean);
            Emit(image);
        }
        const string nested="Re\u0301sume\u0301";
        Commit(ExistingVolume.Revision.Create(new(image),[
            new(2,"相册",null),new(66,nested,null),
            new(67,"result.raw",ExistingBody(28,513)),new(66,"temp",ExistingBody(29,9017))],Time(28)));
        Commit(ExistingVolume.Revision.Move(new(image),new(67,66,nested),2,"Final",Time(29)));
        Commit(ExistingVolume.Revision.Move(new(image),new(69,66,"temp"),67,"result.raw",Time(30),68),true);
        Commit(ExistingVolume.Revision.Delete(new(image),new(69,67,"result.raw"),Time(31)));
        Commit(ExistingVolume.Revision.Create(new(image),[new(67,"result.raw",[42])],Time(32)));
        Commit(ExistingVolume.Revision.Delete(new(image),new(70,67,"result.raw"),Time(33)));
        Commit(ExistingVolume.Revision.Delete(new(image),new(67,2,"Final"),Time(34)));
        Commit(ExistingVolume.Revision.Delete(new(image),new(66,2,"相册"),Time(35)));

        var large=ExistingBody(36,637*4096+173);
        Commit(new(new(image),20,large,Time(36)));
        large[302*4096-1]^=1;
        large[302*4096]^=1;
        Commit(new(new(image),20,large,Time(37)),true);
        int shortened=636*4096+40;
        Commit(new(new(image),20,large.AsSpan(0,shortened),Time(38)));
        large.AsSpan(shortened).Clear();
        Commit(new(new(image),20,large,Time(39)));
    }
}
