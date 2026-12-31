using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class CopyLayout
    {
        // One ledger per exclusive, verified copy. Never mutate the
        // original seed plan or infer capacity from a sparse file's EOF.
        internal sealed class Growth(CopyLayout layout)
        {
            readonly bool[] touched=new bool[layout.hashes.Length];
            ExistingVolume current=layout.source;
            Publication? pending;
            (PublicationStage Stage,int Block)[] order=[];
            int index;
            bool failed;
            internal long Reserved {get;private set;}

            internal IEnumerable<(long At,long Bytes)> Holes()=>layout.Gaps(touched);

            internal void Begin(Publication change,long available,CancellationToken cancel=default)
            {
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(!failed && pending==null && ReferenceEquals(change.Previous,current) &&
                        change.Verified.Length==layout.Length,"wrong sparse copy generation");
                    order=change.Transfers();
                    Need(order.Length>0 && order[^1]==(PublicationStage.Clean,0),"missing final primary");
                    var bands=new HashSet<int>();
                    foreach(var (stage,block) in order)
                    {
                        cancel.ThrowIfCancellationRequested();
                        Need((stage==PublicationStage.Clean)==(block==0) && block>=0 && block<current.BlockCount,
                            "copy transfer bounds");
                        int band=block/(Unit/B);
                        // A previous update can have written just one page
                        // in a hole. Charge the full band again on each visit.
                        if(layout.hashes[band]==null)bands.Add(band);
                    }
                    Reserved=checked((long)bands.Count*Unit);
                    FreshImageFile.RequireRoom(available,Reserved);
                    index=0;
                    pending=change;
                }
                catch{failed=true;throw;}
            }

            // Relax the hole check only as the verified transfer reaches
            // this precise offset. Block zero already owns storage and
            // remains exclusively the final drain's responsibility.
            internal void Accept(PublicationStage stage,long at)
            {
                try
                {
                    Need(!failed && pending!=null && index<order.Length-1 &&
                        order[index].Stage==stage && (long)order[index].Block*B==at,
                        "out-of-order sparse copy transfer");
                    touched[at/Unit]=true;
                    index++;
                }
                catch{failed=true;throw;}
            }

            internal void Complete(Publication change)
            {
                try
                {
                    Need(!failed && pending!=null && ReferenceEquals(change,pending) && index==order.Length-1,
                        "incomplete sparse copy transfer");
                    current=change.Verified;
                    order=[];
                    pending=null;
                }
                catch{failed=true;throw;}
            }
        }
    }
}
