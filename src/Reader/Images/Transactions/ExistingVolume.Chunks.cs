using Apfs.Core;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    const int Chunk=ChunkLayout.ChunkSize,GroupWidth=ChunkLayout.ChunksPerCib;
    int Chunks=>(BlockCount+Chunk-1)/Chunk;
    int Groups=>(Chunks+GroupWidth-1)/GroupWidth;
    int Entries(int group)=>Math.Min(GroupWidth,Chunks-group*GroupWidth);

    // APFS Reference pp. 159-163. A chunk is at most one bitmap wide.
    // Reconstruct occupancy from the trees and both free queues before
    // accepting any of the counts or pointers supplied by the index.
    (int[] Indexes,int[] Active) ReadChunks(ReadOnlySpan<byte> sm,SpacePool pool,int maps,
        bool[] held,CancellationToken cancel)
    {
        var indexes=new int[Groups];
        var active=new SortedSet<int>();
        ulong xid=Checkpoint.Xid;
        int ClaimPool(ulong address)
        {
            int at=Address(address);
            Need(at>=pool.Start && at<pool.End && active.Add(at),"chunk allocation address or alias");
            return at;
        }
        for(int g=0;g<Groups;g++)
        {
            int cib=indexes[g]=ClaimPool(sm.U64(pool.TopOffset+8*g));
            var info=Page(cib);
            Blocks.Verify(info,0x40000007,xid,(ulong)cib);
            int entries=Entries(g);
            Need(info.U64(16)==xid && info.U32(28)==0 && info.U32(32)==g && info.U32(36)==entries &&
                !info[(40+32*entries)..].ContainsAnyExcept((byte)0),"chunk index shape or generation");
            for(int j=0;j<entries;j++)
            {
                cancel.ThrowIfCancellationRequested();
                var row=info.Slice(40+j*32,32);
                int first=(g*GroupWidth+j)*Chunk,n=Math.Min(Chunk,BlockCount-first);
                var range=held.AsSpan(first,n);
                int free=range.Count(false);
                Need(row.U64(0)==xid && row.U64(8)==(ulong)first && row.U32(16)==n &&
                    row.U32(20)==free,"chunk generation, range or free count");
                ulong bitmap=row.U64(24);
                if(bitmap==0)Need(free==n,"missing chunk bitmap");
                else CompareBits(range,Page(ClaimPool(bitmap)));
            }
        }
        Need(active.Count==Groups+maps,"chunk bitmap count");
        return (indexes,[..active]);
    }

    internal sealed partial class Revision
    {
        void WriteChunks(byte[] sm,bool[] held,Func<int> next)
        {
            var a=source.allocation;
            int table=(int)source.Page(a.Manager).U32(80);
            var indexes=new int[source.Groups];
            for(int g=0;g<indexes.Length;g++)indexes[g]=next();
            for(int g=0;g<indexes.Length;g++)
            {
                int cib=indexes[g];
                W64(sm,table+8*g,(ulong)cib);
                var index=Clone(a.Indexes[g],(ulong)cib);
                for(int j=0;j<source.Entries(g);j++)
                {
                    cancel.ThrowIfCancellationRequested();
                    int at=40+32*j,first=(g*GroupWidth+j)*Chunk;
                    int n=Math.Min(Chunk,source.BlockCount-first);
                    var range=held.AsSpan(first,n);
                    int free=range.Count(false);
                    W64(index,at,xid);
                    W32(index,at+20,(uint)free);
                    int bitmap=free==n?0:next();
                    W64(index,at+24,(ulong)bitmap);
                    if(bitmap!=0)Stage(PublicationStage.Space,bitmap,Bits(range));
                }
                Seal(index);
                Stage(PublicationStage.Space,cib,index);
            }
        }
    }
}
