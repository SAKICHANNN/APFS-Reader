using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed partial class TallSpace
    {
        Span<byte> Manager=>prefix.AsSpan(9*Bs,Bs);
        long Ring=>ReadInt64LittleEndian(Manager[168..]);
        internal int RequiredPages=>1+ReadInt32LittleEndian(Manager[160..])+Groups+Tables;
        internal int EmptyChunks=>checked((int)(Ring/Unit)-1);
        internal long AllocationBytes,BitmapBytes;
        long payload;
        int allocatedThrough;
        byte fill=255;

        byte[] GroupAt(int chunk)=>pages[MapBase-1-chunk/Per];
        Span<byte> ChunkAt(int chunk)=>GroupAt(chunk).AsSpan(40+chunk%Per*32,32);

        internal void ChangeContainerIdentity()=>prefix[0]^=1;

        internal void DamageManagerLayout()
        {
            WriteInt32LittleEndian(Manager[80..],Bs);
            FixtureChecksum(Manager);
        }

        // Add contiguous maps to the virtual source. Their contents are
        // synthesized only for the requested batch, never stored per page.
        internal void DeclareMaps(int count,bool allocated=true)
        {
            Require(!dense && count>0 && count<=EmptyChunks && allocatedThrough==0,"synthetic map range");
            allocatedThrough=count;
            fill=allocated?(byte)255:(byte)0;
            for(int i=1;i<=count;i++)
            {
                var chunk=ChunkAt(i);
                if(ReadInt64LittleEndian(chunk[24..])!=0)throw new InvalidOperationException("occupied chunk");
                WriteInt64LittleEndian(chunk[24..],MapBase+i);
                if(allocated)WriteInt32LittleEndian(chunk[20..],0);
                if(i==count || i%Per==Per-1)FixtureChecksum(GroupAt(i));
            }
            if(allocated)Allocate((long)count*Unit);
        }

        void Allocate(long amount)
        {
            WriteInt64LittleEndian(Manager[72..],ReadInt64LittleEndian(Manager[72..])-amount);
            FixtureChecksum(Manager);
        }

        // Place the three real extents of the demo file on either side
        // of a 64-bit chunk boundary. A swapped bit preserves both totals.
        internal void MoveDemoFile(long boundary,bool conflict)
        {
            var leaf=prefix.AsSpan(29*Bs,Bs);
            int moved=0;
            for(int i=0;i<ReadInt32LittleEndian(leaf[36..]);i++)
            {
                int slot=56+i*8;
                int key=56+ReadUInt16LittleEndian(leaf[42..])+ReadUInt16LittleEndian(leaf[slot..]);
                if(ReadUInt64LittleEndian(leaf[key..])!=((8UL<<60)|47UL))continue;
                long sequence=ReadInt64LittleEndian(leaf[(key+8)..])/Bs;
                int value=Bs-ReadUInt16LittleEndian(leaf[(slot+4)..]);
                WriteInt64LittleEndian(leaf[(value+8)..],boundary-1+sequence);
                moved++;
            }
            Require(moved==3 && boundary%Unit==0,"three data extents spanning two chunks");
            FixtureChecksum(leaf);
            payload=boundary*Bs;
            int next=checked((int)(boundary/Unit));
            for(int i=next-1;i<=next;i++)
            {
                var chunk=ChunkAt(i);
                Require(ReadInt64LittleEndian(chunk[24..])==0,"relocate to implicit free chunk");
                WriteInt64LittleEndian(chunk[24..],MapBase+i);
                WriteInt32LittleEndian(chunk[20..],Unit-(i==next?2:1));
                var bitmap=pages[MapBase+i]=new byte[Bs];
                if(i==next)bitmap[0]=conflict?(byte)6:(byte)3;
                else bitmap[^1]=128;
                FixtureChecksum(GroupAt(i));
            }
            Allocate(3);
        }
    }
}
