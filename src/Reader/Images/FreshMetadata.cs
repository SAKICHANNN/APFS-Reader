using System.Numerics;

namespace Apfs.Reader.Images;

internal sealed partial class FreshImage
{
    // Byte offsets follow the Apple File System Reference, June 2020.
    // One clean, unencrypted volume, one complete checkpoint, no snapshots.
    int Volume(string label,int owned,int omap,int extents,int snapshots,FreshCatalog records)
    {
        int address=Reserve(1);
        var p=Object(VolumeId,13);
        "APSB"u8.CopyTo(p.AsSpan(32));
        W64(p,40,2); // hard-link map records supported
        W64(p,56,8); // normalization insensitive, case sensitive
        W64(p,64,created);
        W64(p,88,(ulong)owned); // excludes superblock and container objects
        W16(p,96,5);W32(p,104,6);W16(p,112,1); // unencrypted state, persistent class F
        W32(p,116,2);W32(p,120,Physical|2);W32(p,124,Physical|2);
        W64(p,128,(ulong)omap);W64(p,136,CatalogId);
        W64(p,144,(ulong)extents);W64(p,152,(ulong)snapshots);
        W64(p,176,records.NextObjectId);
        W64(p,184,records.Files);W64(p,192,records.Directories);
        W64(p,224,(ulong)owned);
        Id(p,240,volume);
        W64(p,256,created);
        W64(p,264,1); // APFS_FS_UNENCRYPTED
        "APFS Reader image lab"u8.CopyTo(p.AsSpan(272));
        W64(p,304,created);W64(p,312,Xid);
        Strict.GetBytes(label,p.AsSpan(704,256));
        W32(p,960,3); // first document ID available
        Seal(address,p);
        return address;
    }

    void Checkpoint(int volumes,ulong next)
    {
        var reaper=Object(ReaperId,Ephemeral|17);
        W64(reaper,32,1);
        W32(reaper,64,1); // no pending reaps
        W32(reaper,108,Block-112);
        Seal(geometry.Data,reaper);
        var mapping=Object(1,Physical|12);
        W32(mapping,32,1);W32(mapping,36,4);
        void Map(int index,uint kind,uint subtype,ulong oid)
        {
            int at=40+40*index;
            W32(mapping,at,Ephemeral|kind);W32(mapping,at+4,subtype);
            W32(mapping,at+8,Block);
            W64(mapping,at+24,oid);W64(mapping,at+32,(ulong)(geometry.Data+index));
        }
        Map(0,17,0,ReaperId);
        Map(1,5,0,SpaceId);
        Map(2,2,9,InternalQueue);
        Map(3,2,9,MainQueue);
        Seal(1,mapping);

        var p=Object(1,Ephemeral|1);
        "NXSB"u8.CopyTo(p.AsSpan(32));
        W32(p,36,Block);W64(p,40,(ulong)blocks);
        W64(p,64,2);
        Id(p,72,container);
        W64(p,88,next);W64(p,96,Xid+1);
        W32(p,104,(uint)geometry.DescriptorCount);W32(p,108,(uint)geometry.DataCount);
        W64(p,112,1);W64(p,120,(ulong)geometry.Data);
        W32(p,128,2);W32(p,132,4);
        W32(p,140,2);W32(p,148,4);
        W64(p,152,SpaceId);W64(p,160,(ulong)volumes);W64(p,168,ReaperId);
        W32(p,180,(uint)Math.Min(100,(blocks+131071)/131072));
        W64(p,184,VolumeId);
        W64(p,1312,((ulong)geometry.MinEphemeral<<32)|(4ul<<16)|1);
        Seal(2,p);
        Put(0,p.ToArray());
    }

    static void Mark(byte[] bits,int count)
    {
        Check(count>=0 && count<=Chunk,"allocation bitmap length");
        bits.AsSpan(0,count/8).Fill(byte.MaxValue);
        if(count%8!=0)bits[count/8]=(byte)((1<<(count%8))-1);
    }
    void Space()
    {
        // Active allocations form one prefix. Each nonempty main chunk
        // receives a dedicated bitmap in the internal pool. Pool references
        // and main-volume references are separate accounting domains.
        var sm=Object(SpaceId,Ephemeral|5);
        W32(sm,32,Block);W32(sm,36,Chunk);
        W32(sm,40,ChunksPerCib);W32(sm,44,(Block-40)/8);
        W64(sm,48,(ulong)blocks);W64(sm,56,(ulong)chunks);W32(sm,64,(uint)cibs);
        W64(sm,72,(ulong)(blocks-cursor));
        W32(sm,80,384);W32(sm,128,(uint)(384+8*cibs));
        W32(sm,148,16);
        W64(sm,152,(ulong)(first-pool));W32(sm,160,1);W32(sm,164,16);
        W64(sm,168,(ulong)geometry.PoolMap);W64(sm,176,(ulong)pool);
        W64(sm,208,InternalQueue);W16(sm,224,geometry.PoolQueueLimit);
        W64(sm,248,MainQueue);W16(sm,264,geometry.MainQueueLimit);
        W16(sm,320,1);W16(sm,322,15);
        W32(sm,324,336);W32(sm,328,344);W32(sm,332,352);
        W64(sm,336,Xid);W16(sm,344,0);
        for(int i=0;i<16;i++)W16(sm,352+i*2,i is 0 or 15?ushort.MaxValue:i+1);

        int mapIndex=pool+cibs,accounted=0;
        for(int i=0;i<cibs;i++)
        {
            int n=Math.Min(ChunksPerCib,chunks-i*ChunksPerCib);
            W64(sm,384+i*8,(ulong)(pool+i));
            var info=Object((ulong)(pool+i),Physical|7);
            W32(info,32,(uint)i);W32(info,36,(uint)n);
            for(int j=0;j<n;j++)
            {
                int at=40+32*j,start=(i*ChunksPerCib+j)*Chunk;
                int count=Math.Min(Chunk,blocks-start),used=Math.Clamp(cursor-start,0,count);
                W64(info,at,Xid);W64(info,at+8,(ulong)start);
                W32(info,at+16,(uint)count);W32(info,at+20,(uint)(count-used));
                if(used==0)continue;
                var bits=new byte[Block];
                Mark(bits,used);
                W64(info,at+24,(ulong)mapIndex);
                Put(mapIndex++,bits);
                accounted+=bits.Sum(b=>BitOperations.PopCount((uint)b));
            }
            Seal(pool+i,info);
        }
        Check(accounted==cursor && mapIndex<=first,"allocation count");
        var internalBits=new byte[Block];
        Mark(internalBits,mapIndex-pool);
        Put(geometry.PoolMap,internalBits);
        Seal(geometry.Data+1,sm);
        for(int i=0;i<2;i++)
        {
            var queue=Object(i==0?InternalQueue:MainQueue,Ephemeral|2,9);
            EmptyTree(queue,true);
            Seal(geometry.Data+2+i,queue);
        }
    }
}
