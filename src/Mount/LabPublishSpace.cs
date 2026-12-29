using Apfs.Reader.Images;
namespace Apfs.Mount;

internal sealed partial class LabPublish
{
    // Same six-block IP rotation as LabCheckpoint. The descriptor ring
    // wraps over XID 1; XID 2's space map is retired, while 3 and 4 keep
    // every referenced CIB, bitmap, metadata and content block.
    void WriteSpaceManager()
    {
        int free=Blocks-next;
        var bitmap=Page(80);
        Page(78).CopyTo(bitmap);
        for(int block=First;block<next;block++)
            bitmap[block/8]|=(byte)(1<<(block%8));
        var cib=Clone(77,79);
        Set64(cib,40,5);
        Set32(cib,60,(uint)free);
        Set64(cib,64,80);
        Seal(cib);
        PackQueue(Clone(21,25),[(4,81,2),(5,77,2)]);
        List<(ulong Xid,ulong Block,ulong Count)> main=[
            (2,83,2),(3,85,3),(3,89,4),(3,176,3),(3,181,3),(3,186,3),(4,199,3)];
        foreach(int block in retired)
        {
            var last=main[^1];
            if(last.Xid==5 && last.Block+last.Count==(ulong)block)
                main[^1]=(5,last.Block,last.Count+1);
            else main.Add((5,(ulong)block,1));
        }
        PackQueue(Clone(22,26),main.ToArray());
        Seal(Clone(20,24));
        var manager=Clone(19,23);
        Set64(manager,72,(ulong)free);
        Set64(manager,216,4);
        Set64(manager,240,21+(ulong)retired.Count);
        Set64(manager,2568,79);
        Page(64).CopyTo(Page(65));
        Set16(manager,320,5);
        Set16(manager,322,3);
        Set64(manager,2520,5);
        Set16(manager,2528,4);
        Set16(manager,2540,3);
        Set16(manager,2542,ushort.MaxValue);
        Set16(manager,2544,ushort.MaxValue);
        Seal(manager);
    }

    static void PackQueue(Span<byte> tree,ReadOnlySpan<(ulong Xid,ulong Block,ulong Count)> entries)
    {
        const int keys=56+576, end=BlockSize-40;
        tree[56..end].Clear();
        int values=0;
        for(int i=0;i<entries.Length;i++)
        {
            var (xid,address,count)=entries[i];
            Set64(tree,keys+i*16,xid);
            Set64(tree,keys+i*16+8,address);
            // The implicit (ghost) value represents exactly one block.
            if(count>1)
            {
                values+=8;
                Set64(tree,end-values,count);
            }
            Set16(tree,56+i*4,i*16);
            Set16(tree,58+i*4,count==1?ushort.MaxValue:values);
        }
        Set32(tree,36,(uint)entries.Length);
        Set16(tree,44,entries.Length*16);
        Set16(tree,46,end-keys-entries.Length*16-values);
        Set16(tree,48,ushort.MaxValue);
        Set16(tree,50,0);
        Set16(tree,52,ushort.MaxValue);
        Set16(tree,54,0);
        Set64(tree,4080,(ulong)entries.Length);
        Seal(tree);
    }

    void PublishRing(ulong containerMap,ulong nextOid)
    {
        var mappings=Clone(7,1);
        for(int i=0;i<4;i++)Set64(mappings,72+40*i,(ulong)(23+i));
        Seal(mappings);
        var nx=Clone(8,2);
        Set64(nx,88,nextOid);
        Set64(nx,96,6);
        Set32(nx,128,2);
        Set32(nx,132,18);
        Set32(nx,136,0);
        Set32(nx,144,14);
        Set64(nx,160,containerMap);
        // All new pages after dataEnd are checksummed objects. Add CIB,
        // four ephemeral objects, the mapping page and this NX descriptor.
        Set64(nx,0x3d8,Get64(Page(0),0x3d8)+(ulong)(next-dataEnd+7));
        Seal(nx);
        var clean=Page(0);
        nx.CopyTo(clean);
        Set64(clean,0x3d8,Get64(nx,0x3d8)+1);
        Seal(clean);
    }

    void CheckAccounting(IEnumerable<ImageTreeRecord> extents,int catalogPages,int referencePages,
        SortedDictionary<ulong,byte[]> payloads)
    {
        // Independently account for the entire bitmap, including deferred
        // runs and objects that are not ordinary file streams.
        var used=new bool[Blocks];
        void Claim(int start,int count)
        {
            Need(start>=0 && count>0 && start<=Blocks-count &&
                !used.AsSpan(start,count).Contains(true),"invalid or duplicate allocation");
            used.AsSpan(start,count).Fill(true);
        }
        Claim(0,83); // NX, both checkpoint rings, IP bitmaps and pool
        Claim(88,1); // original empty snapshot tree
        foreach(var row in extents)
        {
            Need(Get64(row.Value,0)>>60==1 && Get32(row.Value,16)==1,"unexpected sharing");
            Claim(checked((int)Id(row)),checked((int)(Get64(row.Value,0)&Mask)));
        }
        Claim(dataEnd,next-dataEnd);
        int allocated=used.Count(value=>value)-83-3;
        var vol=Page(next-3);
        Need(Get64(vol,88)==(ulong)allocated && allocated>=catalogPages+referencePages+3,
            "volume allocation");
        var queue=Page(26);
        int deferred=0;
        for(int i=0;i<Get32(queue,36);i++)
        {
            int pos=56+i*4;
            int key=632+Get16(queue,pos);
            int value=Get16(queue,pos+2);
            int length=value==ushort.MaxValue?1:checked((int)Get64(queue,4056-value));
            Claim(checked((int)Get64(queue,key+8)),length);
            deferred+=length;
        }
        Need(Get64(Page(23),240)==(ulong)deferred && Get64(Page(23),72)==(ulong)(Blocks-next) &&
             Get32(Page(79),60)==Blocks-next,"space totals");
        var bitmap=Page(80);
        for(int i=0;i<Blocks;i++)
            Need(used[i]==(i<next) && used[i]==((bitmap[i/8]&(1<<(i%8)))!=0),"bitmap mismatch");
        int address=First;
        foreach(var bytes in payloads.Values)
        {
            int count=BlockCount(bytes.Length);
            var data=image.AsSpan(address*BlockSize,count*BlockSize);
            Need(data[..bytes.Length].SequenceEqual(bytes) && !data[bytes.Length..].ContainsAnyExcept((byte)0),
                "payload or slack readback");
            address+=count;
        }
        Need(address==dataEnd,"unaccounted data pages");
        foreach(int block in new[]{0,1,2,23,24,25,26,79}.Concat(Enumerable.Range(dataEnd,next-dataEnd)))
            Need(Get64(Page(block),0)==Checksum(Page(block)) && Get64(Page(block),16)==5,
                "bad published object");
    }

    static ulong Checksum(ReadOnlySpan<byte> page)
    {
        const ulong m=uint.MaxValue;
        ulong sum=0,weighted=0;
        for(int offset=8;offset<page.Length;offset+=4)
        {
            sum+=Get32(page,offset);
            weighted+=sum;
        }
        ulong first=m-(sum+weighted)%m;
        return first|((m-(sum+first)%m)<<32);
    }

    static void Seal(Span<byte> page)=>Set64(page,0,Checksum(page));
}
