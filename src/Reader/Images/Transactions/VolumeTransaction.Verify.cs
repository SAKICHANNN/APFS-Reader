using Apfs.Mount;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class VolumeTransaction
{
    static int U16(ReadOnlySpan<byte> p,int offset)=>ReadUInt16LittleEndian(p[offset..]);
    static int I32(ReadOnlySpan<byte> p,int offset)=>ReadInt32LittleEndian(p[offset..]);

    // Validate every selectable view against its own historical allocation
    // window. The current window can be shorter after retiring a descriptor.
    void VerifyFrames(byte[] image,int newest,int oldest)
    {
        ReadOnlySpan<byte> Block(int n)=>image.AsSpan(n*B,B);
        for(int n=layout.DescriptorStart+1;n<layout.DataStart;n+=2)
        {
            var page=Block(n);
            if(!page.Slice(32,4).SequenceEqual("NXSB"u8))continue;
            Need(U64(page,16)>=(ulong)oldest && U64(page,16)<=(ulong)newest,"stale descriptor");
        }
        // newest may be Int32.MaxValue. Never increment that XID.
        Need(oldest>=1 && oldest<=newest && newest<=Generation && newest-oldest<3,"checkpoint window");
        for(int offset=0;offset<=newest-oldest;offset++)
        {
            int generation=oldest+offset;
            var f=At(generation);
            ulong xid=(ulong)generation;
            var nx=Block(f.Map+1);
            var map=Block(f.Map);
            var sm=Block(f.Data+1);
            var cib=Block(f.Cib);
            Need(Bytes.Valid(nx) && U64(nx,16)==xid && U64(nx,96)==xid+1 && U64(nx,160)==(ulong)(f.End-1) &&
                U64(nx,40)==(ulong)blocks && I32(nx,104)==layout.DescriptorCount && I32(nx,108)==layout.DataCount &&
                U64(nx,112)==(ulong)layout.DescriptorStart && U64(nx,120)==(ulong)layout.DataStart &&
                I32(nx,128)==layout.DescriptorNext(generation) && I32(nx,132)==layout.DataNext(generation) &&
                I32(nx,136)==f.Map-layout.DescriptorStart && I32(nx,144)==f.Data-layout.DataStart &&
                Bytes.Valid(map) && U64(map,16)==xid && I32(map,36)==4,"descriptor or map");
            for(int k=0;k<4;k++)
            {
                var obj=Block(f.Data+k);
                Need(U64(map,72+k*40)==(ulong)(f.Data+k) && U64(obj,8)==U64(map,64+k*40) &&
                    Bytes.Valid(obj) && U64(obj,16)==xid,"ephemeral mapping");
            }
            Need(U64(sm,48)==(ulong)blocks && U64(sm,56)==1 && I32(sm,64)==1 &&
                U64(sm,152)==(ulong)layout.PoolCount && I32(sm,164)==layout.SlotCount &&
                U64(sm,168)==(ulong)layout.PoolMap && U64(sm,176)==(ulong)layout.Pool &&
                U16(sm,224)==layout.PoolQueueLimit && U16(sm,264)==layout.MainQueueLimit &&
                U64(sm,384)==(ulong)f.Cib && Bytes.Valid(cib) && U64(cib,8)==(ulong)f.Cib &&
                U64(cib,16)==xid && I32(cib,56)==blocks &&
                U64(cib,40)==xid && U64(cib,64)==(ulong)(f.Cib+1) &&
                U64(sm,336)==xid && U16(sm,344)==f.Slot-layout.PoolMap,"space manager links");
            var slots=new HashSet<int>{f.Slot-layout.PoolMap};
            int at=U16(sm,320),tail=-1;
            while(at!=ushort.MaxValue)
            {
                Need(at<layout.SlotCount && slots.Add(at),"IP bitmap free cycle");
                tail=at;
                at=U16(sm,352+2*at);
            }
            Need(slots.Count==layout.SlotCount && U16(sm,322)==tail,"missing IP slot");

            // Rebuild claims from the live allocation and the actual queue
            // records, checking their owner, retirement XID and exact extent.
            var pool=Deferred(Block(f.Data+2),sm[200..240],generation,true);
            var used=Deferred(Block(f.Data+3),sm[240..280],generation,false);
            Need(pool.TryAdd(f.Cib,0) && pool.TryAdd(f.Cib+1,0),"live IP requeued");
            for(int i=0;i<layout.Catalog;i++)Need(used.TryAdd(i,0),"reserved main blocks");
            if(generation>1)Need(used.TryAdd(layout.Snapshot,0),"snapshot requeued");
            for(int i=f.Start;i<f.End;i++)Need(used.TryAdd(i,0),"live main requeued");
            Bitmap(Block(f.Slot),layout.Pool,layout.PoolCount,pool);
            Bitmap(Block(f.Cib+1),0,blocks,used);
            int free=blocks-used.Count;
            Need(I32(cib,60)==free && U64(sm,72)==(ulong)free,"free block count");
        }
    }

    static void Bitmap(ReadOnlySpan<byte> bits,int origin,int count,Dictionary<int,int> claimed)
    {
        for(int i=0;i<count;i++)
            Need(((bits[i/8]&(1<<(i%8)))!=0)==claimed.ContainsKey(origin+i),"unexplained allocation");
        if(count%8!=0)Need((bits[count/8]>>(count%8))==0,"bitmap tail");
        Need(!bits[((count+7)/8)..].ContainsAnyExcept((byte)0),"bitmap padding");
    }

    Dictionary<int,int> Deferred(ReadOnlySpan<byte> q,ReadOnlySpan<byte> descriptor,int generation,bool pool)
    {
        var result=new Dictionary<int,int>();
        int count=I32(q,36),keys=56+U16(q,42);
        Need(U64(q,8)==U64(descriptor,8) && count is >=0 and <=3 && keys==632 &&
            U64(q,4080)==(ulong)count && U64(q,4088)==1 && U16(q,44)==16*count &&
            U16(q,46)==4056-keys-24*count,"queue shape");
        int min=Math.Max(1,generation-2);
        for(int j=0;j<count;j++)
        {
            int k=keys+U16(q,56+4*j),v=4056-U16(q,58+4*j);
            int xid=checked((int)U64(q,k));
            int start=checked((int)U64(q,k+8)),length=checked((int)U64(q,v));
            Need(xid>min && xid<=generation && start>0 && length>=2 && length<=blocks-start,"deferred run");
            for(int i=start;i<start+length;i++)Need(result.TryAdd(i,xid),"repeated retirement");
        }
        int expected=0;
        for(int old=min;old<generation;old++)
        {
            var f=At(old);
            int start=pool?f.Cib:f.Start,end=pool?f.Cib+2:f.End;
            for(int i=start;i<end;i++)
            {
                if(i==layout.Snapshot)continue;
                Need(result.GetValueOrDefault(i)==old+1,"retirement key");
                expected++;
            }
        }
        Need(result.Count==expected && U64(descriptor,0)==(ulong)expected &&
            U64(descriptor,16)==(expected==0?0:(ulong)min+1),"retirement count or age");
        return result;
    }
}
