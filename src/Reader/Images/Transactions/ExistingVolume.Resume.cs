using System.Buffers;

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
                var pages=new ExistingVolume.Pages(new Memory(result));
                var stage=FindBarrier(pages,cancel);
                using var window=new JournalWindow();
                foreach(var write in plan.writes)
                {
                    cancel.ThrowIfCancellationRequested();
                    if(write.Stage>=stage)window.Read(write.Page).CopyTo(result.AsSpan(write.At*B,B));
                }
                plan.Verify(pages,cancel);
                cancel.ThrowIfCancellationRequested();
                return result;
            }

            // The generated view must remain immutable and open for the
            // borrowed result. Only retry the interrupted and later stages.
            internal ExistingVolume ResumeGenerated(ChunkPageView interrupted,CancellationToken cancel=default)
            {
                var pages=new ExistingVolume.Pages(interrupted);
                var stage=FindBarrier(pages,cancel);
                var output=pages.Apply(plan.writes,PublicationStage.Clean,stage);
                var result=plan.Verify(output,cancel);
                cancel.ThrowIfCancellationRequested();
                return result;
            }

            PublicationStage FindBarrier(ExistingVolume.Pages image,CancellationToken cancel)
                =>FindBarrier(plan.source,plan.writes,image,cancel);

            static PublicationStage FindBarrier(ExistingVolume source,
                List<(PublicationStage Stage,int At,Slot Page)> writes,
                ExistingVolume.Pages image,CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                Need(image.Length==source.Length,"incomplete staging image");
                byte[] scratch=ArrayPool<byte>.Shared.Rent(256<<10);
                try{return CompareStages(source,writes,image,scratch,cancel);}
                finally{ArrayPool<byte>.Shared.Return(scratch,true);}
            }

            static PublicationStage CompareStages(ExistingVolume source,
                List<(PublicationStage Stage,int At,Slot Page)> writes,
                ExistingVolume.Pages image,Span<byte> scratch,CancellationToken cancel)
            {
                const int last=(int)PublicationStage.Clean;
                int possible=(1<<last)-1;
                long start=0;
                using var window=new JournalWindow();
                foreach(var group in writes.GroupBy(w=>w.At).OrderBy(g=>g.Key))
                {
                    cancel.ThrowIfCancellationRequested();
                    long at=(long)group.Key*B;
                    Unchanged(source,image,start,at,scratch,cancel);
                    start=at+B;
                    var observed=image.Page(group.Key);
                    var before=source.Page(group.Key);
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
                        ReadOnlySpan<byte> after=window.Read(changes[next++].Page);
                        bool complete=observed.SequenceEqual(after);
                        if(!exact && !complete && !SectorMix(observed,before,after))possible&=~mask;
                        before=after;
                        exact=complete;
                    }
                    Need(possible!=0 && next==changes.Length,"unexpected sectors or crossed publication barriers");
                }
                Unchanged(source,image,start,image.Length,scratch,cancel);
                cancel.ThrowIfCancellationRequested();
                for(int n=last;n>=1;n--)
                    if((possible&(1<<(n-1)))!=0)return (PublicationStage)n;
                throw new InvalidDataException("No consistent publication stage.");
            }

            static void Unchanged(ExistingVolume source,ExistingVolume.Pages image,long at,long end,Span<byte> scratch,
                CancellationToken cancel)
            {
                Need(at>=0 && at<=end && end<=image.Length && (at|end)%B==0,"staging extent");
                const int window=128<<10;
                while(at<end)
                {
                    cancel.ThrowIfCancellationRequested();
                    int n=(int)Math.Min(window,end-at);
                    var observed=scratch[..n];
                    var original=scratch.Slice(window,n);
                    image.Read(at,observed);
                    source.CopyTo(at,original);
                    Need(observed.SequenceEqual(original),"staging data changed outside the write set");
                    at+=n;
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
