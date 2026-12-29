using System.Security.Cryptography;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Mount;

// Offline, single-transaction fixture experiment. All offsets, old roots and
// retirement choices below are specific to the pinned case_sensitive.img.
// Never substitute recognition of a filesystem or volume UUID for this hash.
// See tools/native-apfs-cow.py and Apple File System Reference pp. 26-32,
// 40-45, 51-59, 128-130, 159-163. No host paths, media handles or callbacks.
internal static class LabCheckpoint
{
    const int BlockSize=4096, ImageSize=1024*BlockSize;
    const string SourceHash="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
    const string RingHash="13edd9fa3b5394fa457a51979b58b2d1c3a72714ea7c8c0f9ad4d0515e3160f3";
    const string FinalHash="2371d96fb96b532e0742632935b30ed5b5f64f6affa5f0ba75077ef6dc8bba55";
    // Same logical clock as the Python fixture, one second after unmount.
    const ulong Stamp=1760639957424170081;
    const int Data=205, Leaf=206, Root=207, ExtentTree=208, VolumeIndex=209,
        VolumeMap=210, Volume=211, ContainerIndex=212, ContainerMap=213;
    const int InodeValue=2376, StreamValue=InodeValue+112, ExtentValue=2314;

    internal static byte[] Rewrite(ReadOnlySpan<byte> pinnedSource,ReadOnlySpan<byte> contents)
    {
        if(contents.Length is <1 or >BlockSize)
            throw new ArgumentOutOfRangeException(nameof(contents),"实验文件只支持 1 到 4096 字节。");
        Need(pinnedSource.Length==ImageSize,"实验镜像大小不符。");
        // Authenticate exactly the private bytes we will operate on. Caller
        // memory may be mutable or even overlap between the two arguments.
        var image=pinnedSource.ToArray();
        Need(Convert.ToHexStringLower(SHA256.HashData(image))==SourceHash,"仅接受固定的公开实验母本。");
        var payload=contents.ToArray();

        WriteFile(image,payload);
        WriteVersion(image);
        WriteSpaceManager(image);
        PublishRing(image);
        CheckVector(image,payload,RingHash);

        // A clean-image copy at zero is separate from checkpoint publication.
        // Core follows the ring; 7-Zip 26.06 read XID 4 from the ring-only
        // control. Return only the complete image. No durable ordering is implied.
        Page(image,2).CopyTo(Page(image,0));
        var copy=Page(image,0);
        Set64(copy,0x3d8,Get64(copy,0x3d8)+1);
        Seal(copy);
        CheckVector(image,payload,FinalHash);
        CheckReader(image);
        return image;
    }

    static void WriteFile(byte[] image,ReadOnlySpan<byte> payload)
    {
        var data=Page(image,Data);
        data.Clear();
        payload.CopyTo(data);
        var leaf=Clone(image,196,Leaf);
        // The two directory names refer to inode 20 and one unshared stream.
        // The extent allocation stays 4096 even for a one-byte logical file.
        Set64(leaf,InodeValue+24,Stamp);
        Set64(leaf,InodeValue+32,Stamp);
        // Apple File System Reference p. 76: each data change advances
        // write_generation_counter, including a same-length rewrite.
        Set32(leaf,InodeValue+64,3); // source generation = 2
        Set64(leaf,StreamValue,(ulong)payload.Length);
        Set64(leaf,StreamValue+24,Get64(leaf,StreamValue+24)+(ulong)payload.Length);
        Set64(leaf,ExtentValue+8,Data);
        Seal(leaf);
        Seal(Clone(image,192,Root)); // Virtual children retain their IDs.

        // Extent reference #1 was (95, length 1, owner 20). Move it to
        // the last key, rotating values in their descending storage order.
        var refs=Clone(image,94,ExtentTree);
        var keys=refs.Slice(184,9*8);
        keys[(2*8)..].CopyTo(keys[8..]);
        Set64(keys,8*8,(2UL<<60)|Data);
        var values=refs.Slice(3876,9*20);
        values[..(7*20)].CopyTo(values[20..]);
        Page(image,94).Slice(4016,20).CopyTo(values);
        Seal(refs);
    }

    static void WriteVersion(byte[] image)
    {
        // Update only the three object-map entries for changed virtual
        // objects. Neither map has snapshots or more than one root page.
        var index=Clone(image,194,VolumeIndex);
        Remap(index,520,4024,Root);
        Remap(index,536,4008,Leaf);
        Seal(index);
        var map=Clone(image,193,VolumeMap);
        Set64(map,48,VolumeIndex);
        Seal(map);

        var vol=Clone(image,202,Volume);
        Set64(vol,64,Stamp+2);
        Set64(vol,128,VolumeMap);
        Set64(vol,144,ExtentTree);
        // Six volume-owned replacements. Its superblock and the other two
        // OMAP blocks belong to the container. Net volume use stays at 98.
        Set64(vol,224,Get64(vol,224)+6);
        Set64(vol,232,Get64(vol,232)+6);
        Set64(vol,256,Stamp);
        vol.Slice(320,7*48).CopyTo(vol[368..]);
        vol.Slice(320,32).Clear();
        "APFSReader offline lab"u8.CopyTo(vol[320..]);
        Set64(vol,352,Stamp+1);
        Set64(vol,360,5);
        Set64(vol,0x3e0,5); // cloneinfo_xid; unknown extension bytes preserved
        Seal(vol);

        index=Clone(image,204,ContainerIndex);
        Remap(index,504,4040,Volume);
        Seal(index);
        map=Clone(image,203,ContainerMap);
        Set64(map,48,ContainerIndex);
        Seal(map);

        static void Remap(Span<byte> tree,int key,int value,ulong address)
        {
            Set64(tree,key+8,5);
            Set64(tree,value+8,address);
        }
    }

    static void WriteSpaceManager(byte[] image)
    {
        // The IP has only six blocks. Rotate the oldest deferred pair,
        // retiring XID 2's CIB and bitmap, retaining XIDs 3 and 4.
        var bitmap=Page(image,80);
        Page(image,78).CopyTo(bitmap);
        for(int block=Data;block<=ContainerMap;block++)
            bitmap[block/8]|=(byte)(1<<(block%8));
        var cib=Clone(image,77,79);
        Set64(cib,40,5);
        Set32(cib,60,810);
        Set64(cib,64,80);
        Seal(cib);

        // Queue key = (retirement XID, starting block). Old objects stay
        // allocated. Keep every existing main-queue record, then append
        // the four new runs in key order. No main-queue reuse.
        PackQueue(Clone(image,21,25),[(4,81,2),(5,77,2)]);
        PackQueue(Clone(image,22,26),[
            (2,83,2),(3,85,3),(3,89,4),(3,176,3),(3,181,3),(3,186,3),(4,199,3),
            (5,94,2),(5,192,3),(5,196,1),(5,202,3)]);
        Seal(Clone(image,20,24)); // reaper
        var manager=Clone(image,19,23);
        Set64(manager,72,810);
        Set64(manager,216,4);
        Set64(manager,240,30);
        Set64(manager,2568,79);
        // All six IP bits remain set. Replace active bitmap slot 3 with
        // slot 4, unlink 4 from the free head, append 3 after tail 2.
        Page(image,64).CopyTo(Page(image,65));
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

    static void PublishRing(byte[] image)
    {
        var mapping=Clone(image,7,1);
        for(int i=0;i<4;i++)Set64(mapping,72+i*40,(ulong)(23+i));
        Seal(mapping);
        var nx=Clone(image,8,2);
        Set64(nx,96,6);
        Set32(nx,128,2);  // descriptor next
        Set32(nx,132,18); // data next
        Set32(nx,136,0);  // descriptor start, wrapping over XID 1
        Set32(nx,144,14); // data start; lengths remain 2 and 4
        Set64(nx,160,ContainerMap);
        Set64(nx,0x3d8,Get64(Page(image,0),0x3d8)+15);
        Seal(nx);
    }

    // Vectors are tools/native-apfs-cow.py outputs with inode 20's
    // generation changed from 2 to 3 and its leaf resealed. Compare all
    // fixed bytes, including the free queues and IP structures outside
    // CheckSpace. Validate variable bytes before normalizing a scratch copy.
    static void CheckVector(byte[] image,ReadOnlySpan<byte> payload,string expected)
    {
        var data=Page(image,Data);
        var leaf=Page(image,Leaf);
        Need(data[..payload.Length].SequenceEqual(payload) &&
             !data[payload.Length..].ContainsAnyExcept((byte)0) &&
             Get64(leaf,StreamValue)==(ulong)payload.Length &&
             Get64(leaf,StreamValue+24)==16UL+(ulong)payload.Length &&
             Get64(leaf,0)==Checksum(leaf),"实验文件正文或长度校验失败。");

        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(image.AsSpan(0,Data*BlockSize));
        Span<byte> scratch=stackalloc byte[BlockSize];
        scratch.Clear();
        "APFS COW lab v1\n"u8.CopyTo(scratch);
        hash.AppendData(scratch);
        leaf.CopyTo(scratch);
        Set64(scratch,StreamValue,16);
        Set64(scratch,StreamValue+24,32);
        Seal(scratch);
        hash.AppendData(scratch);
        hash.AppendData(image.AsSpan((Leaf+1)*BlockSize));
        Need(Convert.ToHexStringLower(hash.GetHashAndReset())==expected,"实验检查点与基准布局不符。");
    }

    sealed class MemorySource(byte[] bytes):ISource
    {
        public long Length=>bytes.Length;
        public void Read(long offset,Span<byte> destination)
        {
            Bounds.Require(Length,offset,destination.Length);
            bytes.AsSpan((int)offset,destination.Length).CopyTo(destination);
        }
        public void Dispose(){}
    }

    // Stop at Core's metadata API. Enumerating this fixture's compressed
    // siblings can load a native decoder from disk. The test suite exercises
    // those independent catalog and allocation readers outside Rewrite.
    static void CheckReader(byte[] image)
    {
        using var source=new MemorySource(image);
        var owner=new Container(source);
        Check(owner.OpenBest(),5,810);
        Check(owner.Inspect(owner.Checkpoints.Single(x=>x.Xid==4)),4,819);
        Check(owner.Inspect(owner.Checkpoints.Single(x=>x.Xid==3)),3,822);

        static void Check(Selection view,ulong xid,long free)
        {
            Need(view.Checkpoint.Xid==xid && view.Historical==(xid<5) && !view.Log.Partial &&
                 view.Volumes is [{Id:1026,AllocatedBlocks:98,Unsupported:null}] &&
                 view.Volumes[0].Xid==xid && view.Space.FreeBytes==free*BlockSize,
                 "实验卷版本、对象映射或空间声明不符。");
        }
    }

    static Span<byte> Page(byte[] image,int block)=>image.AsSpan(block*BlockSize,BlockSize);

    static Span<byte> Clone(byte[] image,int source,int target)
    {
        var page=Page(image,target);
        Page(image,source).CopyTo(page);
        if((ReadUInt32LittleEndian(page[24..])&0x40000000)!=0)
            Set64(page,8,(ulong)target); // Only physical object IDs are addresses.
        Set64(page,16,5);
        return page;
    }

    static ulong Checksum(ReadOnlySpan<byte> page)
    {
        const ulong m=uint.MaxValue;
        ulong sum=0,weighted=0;
        for(int offset=8;offset<page.Length;offset+=4)
        {
            sum+=ReadUInt32LittleEndian(page[offset..]);
            weighted+=sum;
        }
        ulong first=m-(sum+weighted)%m;
        return first|((m-(sum+first)%m)<<32);
    }

    static void Seal(Span<byte> page)=>Set64(page,0,Checksum(page));
    static ulong Get64(ReadOnlySpan<byte> page,int offset)=>ReadUInt64LittleEndian(page[offset..]);
    static void Set64(Span<byte> page,int offset,ulong value)=>WriteUInt64LittleEndian(page[offset..],value);
    static void Set32(Span<byte> page,int offset,uint value)=>WriteUInt32LittleEndian(page[offset..],value);
    static void Set16(Span<byte> page,int offset,int value)=>WriteUInt16LittleEndian(page[offset..],checked((ushort)value));
    static void Need(bool ok,string message)
    {
        if(!ok)throw new InvalidDataException(message);
    }
}
