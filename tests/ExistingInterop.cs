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
        Emit(new Publication(fill).Snapshot(PublicationStage.Clean));
    }
}
