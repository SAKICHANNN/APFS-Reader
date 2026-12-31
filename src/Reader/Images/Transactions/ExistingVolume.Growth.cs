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
            readonly bool[] required=new bool[layout.hashes.Length];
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
                    Array.Clear(required);
                    int bands=0;
                    for(int i=0;i<order.Length;i++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var (stage,block)=order[i];
                        Need((stage==PublicationStage.Clean)==(block==0) && block>=0 && block<current.BlockCount,
                            "copy transfer bounds");
                        int band=block/(Unit/B);
                        if(layout.hashes[band]!=null || required[band])continue;
                        // An unallocated band remains a hole only if every
                        // proposed page in it is an inline zero payload. A
                        // single other write charges the entire band. A
                        // previous write may have left it partly allocated.
                        if(!touched[band] && change.ZeroPayload(i))continue;
                        required[band]=true;
                        bands++;
                    }
                    Reserved=checked((long)bands*Unit);
                    FreshImageFile.RequireRoom(available,Reserved);
                    index=0;
                    pending=change;
                }
                catch{failed=true;throw;}
            }

            // Relax the hole check only as the verified transfer reaches
            // this precise offset. Block zero already owns storage and
            // remains exclusively the final drain's responsibility.
            internal bool Accept(PublicationStage stage,long at,ReadOnlySpan<byte> page)
            {
                try
                {
                    Need(!failed && pending!=null && index<order.Length-1 && page.Length==B &&
                        order[index].Stage==stage && (long)order[index].Block*B==at,
                        "out-of-order sparse copy transfer");
                    int band=checked((int)(at/Unit));
                    bool store=layout.hashes[band]!=null || required[band];
                    if(store)touched[band]=true;
                    else Need(!touched[band] && pending!.ZeroPayload(index) && !page.ContainsAnyExcept((byte)0),
                        "unexpected data in a retained hole");
                    index++;
                    return store;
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
