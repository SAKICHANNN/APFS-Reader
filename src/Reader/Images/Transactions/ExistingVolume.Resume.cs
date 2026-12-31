namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            // A retry requires the original source and the exact transaction.
            // Accept one interrupted barrier with any subset of whole sectors
            // persisted. All earlier stages must agree globally, including
            // descriptor pages first retired and later reused in the ring.
            internal byte[] Resume(ReadOnlySpan<byte> interrupted,CancellationToken cancel=default)
            {
                cancel.ThrowIfCancellationRequested();
                Need(interrupted.Length==plan.source.image.Length,"incomplete staging image");
                var result=interrupted.ToArray();
                var stage=FindBarrier(result,cancel);
                foreach(var write in plan.writes)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(write.Stage>=stage)write.Bytes.CopyTo(result,write.At*B);
                }
                plan.Verify(result);
                cancel.ThrowIfCancellationRequested();
                return result;
            }

            PublicationStage FindBarrier(ReadOnlySpan<byte> image,CancellationToken cancel)
            {
                const int last=(int)PublicationStage.Clean;
                int possible=(1<<last)-1;
                int start=0;
                foreach(var group in plan.writes.GroupBy(w=>w.At).OrderBy(g=>g.Key))
                {
                    cancel.ThrowIfCancellationRequested();
                    int at=group.Key*B;
                    Unchanged(image,start,at,cancel);
                    start=at+B;
                    var observed=image.Slice(at,B);
                    var before=plan.source.Page(group.Key);
                    var changes=group.ToArray();
                    int next=0;
                    bool exact=before.SequenceEqual(observed);
                    for(int n=1; n<=last; n++)
                    {
                        int mask=1<<(n-1);
                        if(next==changes.Length || (int)changes[next].Stage!=n)
                        {
                            if(!exact)possible&=~mask;
                            continue;
                        }
                        ReadOnlySpan<byte> after=changes[next++].Bytes;
                        bool complete=observed.SequenceEqual(after);
                        if(!exact && !complete && !SectorMix(observed,before,after))possible&=~mask;
                        before=after;
                        exact=complete;
                    }
                    Need(possible!=0 && next==changes.Length,"unexpected sectors or crossed publication barriers");
                }
                Unchanged(image,start,image.Length,cancel);
                for(int n=last;n>=1;n--)
                    if((possible&(1<<(n-1)))!=0)return (PublicationStage)n;
                throw new InvalidDataException("No consistent publication stage.");
            }

            void Unchanged(ReadOnlySpan<byte> image,int at,int end,CancellationToken cancel)
            {
                while(at<end)
                {
                    cancel.ThrowIfCancellationRequested();
                    int length=Math.Min(end-at,1<<20);
                    Need(image.Slice(at,length).SequenceEqual(plan.source.image.AsSpan(at,length)),
                        "staging data changed outside the write set");
                    at+=length;
                }
            }

            static bool SectorMix(ReadOnlySpan<byte> observed,ReadOnlySpan<byte> before,ReadOnlySpan<byte> after)
            {
                for(int i=0;i<B;i+=512)
                {
                    var sector=observed.Slice(i,512);
                    if(!sector.SequenceEqual(before.Slice(i,512)) &&
                        !sector.SequenceEqual(after.Slice(i,512)))return false;
                }
                return true;
            }
        }
    }
}
