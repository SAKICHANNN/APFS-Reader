using System.Buffers.Binary;
using System.Diagnostics;
using Apfs.Core;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void SparseExtensionChecks(string root)
    {
        string path=Path.Combine(root,"sparse-cases","TimelineMulti.sparseimage");
        Require(Digest(path).ToLowerInvariant()=="2bb8d43a9ae0fc4a9ad6c21d087900947644e31a35b7b24ffcae4ef6c81e2082",
            "independently generated two-table image");
        CheckSparseWrapper(root,"TimelineMulti","DemoTimeline.apfs",TimelineLogical,1011,3159040,false,false);
        var bytes=File.ReadAllBytes(path);
        const int ext=4096+1008*1024;
        using var source=new BufferSource(bytes);
        var index=new SparseFileIndex(source,default);
        Require(source.Reads==2 && source.Largest==4096 &&
            index.TryLocate(560,out long left) && left==ext-1024 &&
            index.TryLocate(561,out long right) && right==ext+4096 &&
            index.TryLocate(0,out long first) && first==ext+5120 &&
            index.TryLocate(4095,out long last) && last==ext+6144 &&
            !index.TryLocate(1010,out _),"out-of-order slots straddle the continuation");
        using(var input=OpenSparseInput(path,false))
        {
            var block=new byte[4096];
            input.Read(140*4096,block);
            for(int i=0;i<block.Length;i++)
                Require(block[i]==i*17%251,"APFS block crossing primary to continuation");
        }
        using(var cancelled=new CancellationTokenSource())
        {
            cancelled.Cancel();
            Reject<OperationCanceledException>(()=>new SparseFileIndex(source,cancelled.Token),"cancel before indexing");
            Reject<OperationCanceledException>(()=>index.Recheck(source,cancelled.Token),"cancel before recheck");
            Require(source.Reads==2,"pre-cancellation performs no I/O");
        }
        foreach(bool checking in new[]{false,true})
        foreach(long stop in new long[]{0,ext})
        {
            using var token=new CancellationTokenSource();
            long start=source.Reads;
            source.ReadTrace=(at,len)=>{if(at==stop)token.Cancel();};
            if(checking)Reject<OperationCanceledException>(()=>index.Recheck(source,token.Token),"cancel map recheck");
            else Reject<OperationCanceledException>(()=>new SparseFileIndex(source,token.Token),"cancel map indexing");
            Require(source.Reads-start==(stop==0?1:2),"no reads after cancellation");
        }
        source.ReadTrace=null;
        foreach(int position in new[]{64,4095,ext,ext+12,ext+56,ext+4095})
        {
            source.ChangeByteForTest(position);
            Reject<IOException>(()=>index.Recheck(source,default),"all original table bytes pinned");
            source.ChangeByteForTest(position);
        }
        index.Recheck(source,default);
        BadSparseExtensions(bytes,ext);
        LargeSparseExtensions();
        Console.WriteLine("PASS  sparseimage continuation, crossing data, cancellation, recheck and malformed maps");
    }

    static void BadSparseExtensions(byte[] bytes,int ext)
    {
        static void Put(byte[] b,int at,uint value)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at),value);
        void Invalid(byte[] sample)
        {
            using var broken=new BufferSource(sample);
            broken.ReadTrace=(at,len)=>Require((at==0 || at==ext) && len==4096,"no seek to malformed pointer or payload");
            try{_ = new SparseFileIndex(broken,default);}
            catch(Exception e)when(e is InvalidDataException or NotSupportedException){Require(true,"bad sparse map");return;}
            throw new Exception("Accepted malformed multi-table image");
        }
        // Link widths/order, logical geometry, primary gaps, signature, sequence,
        // unknown flags, nonzero reserved fields, cycles, gaps and duplicate IDs.
        foreach((int at,uint value) in new (int,uint)[]{
            (20,uint.MaxValue),(24,0),(24,4096),(24,(uint)ext-512),(24,(uint)ext+512),(24,(uint)ext+1),
            (28,1),(16,0),(32,4096),(36,1),(64,0),(4092,0),(ext,0),(ext+4,1),(ext+8,0),
            (ext+12,1),(ext+16,(uint)ext),(ext+16,(uint)bytes.Length),(ext+20,1),(ext+52,1),
            (ext+56,0),(ext+56,561),(ext+56,1),(ext+60,0),(ext+60,4097),(ext+64,0),
            (ext+64,uint.MaxValue),(ext+68,2000),(ext+4092,2000)})
        {
            var changed=(byte[])bytes.Clone();
            Put(changed,at,value);
            Invalid(changed);
        }
        Invalid(bytes[..ext]);
        Invalid(bytes[..(ext+512)]);
        Invalid(bytes[..(ext+4096)]);
        Invalid(bytes[..^1]);
        Invalid(bytes[..^512]);
        Invalid(bytes[..^1024]);
        foreach(int extra in new[]{512,1024,4096})
        {
            byte[] longer=new byte[bytes.Length+extra];
            bytes.CopyTo(longer,0);
            Invalid(longer);
        }
        var partial=(byte[])bytes.Clone();
        Put(partial,16,8191);Put(partial,32,8191);
        partial.AsSpan(^512).Fill(0xB6);
        using var tail=new BufferSource(partial);
        var map=new SparseFileIndex(tail,default);
        Require(map.Details is {LogicalBytes:4193792,AbsentBytes:3159040,ShortTailBytes:0} &&
            map.TryLocate(4095,out long last) && last==partial.Length-1024,"physical padding outside logical range");
        Invalid(partial[..^512]);
    }

    // A virtual, metadata-only file. Unexpected reads (including any payload)
    // fail immediately. Descending band numbers exercise sorted physical lookups.
    sealed class SparseMapSource(int supplied,uint per):ISource
    {
        public long Length=>supplied*(per*512L)+((supplied+1011L)/1010)*4096;
        public int Reads {get;private set;}
        internal int? BadLink;
        public void Read(long offset,Span<byte> target)
        {
            long band=per*512L;
            int page=offset==0?0:checked((int)((offset+2*band)/(4096+1010*band)));
            int start=page==0?0:page*1010-2;
            int count=Math.Min(page==0?1008:1010,supplied-start);
            if(count<=0 || offset!=page*4096L+start*band || target.Length!=4096)
                throw new Exception($"Unexpected read {offset}+{target.Length}");
            Reads++;
            target.Clear();
            "sprs"u8.CopyTo(target);
            BinaryPrimitives.WriteUInt32BigEndian(target[4..],page==0?3u:(uint)(page-1));
            BinaryPrimitives.WriteUInt32BigEndian(target[8..],page==0?per:1);
            if(page==0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(target[12..],1);
                target.Slice(16,4).Fill(255);
                target.Slice(32,4).Fill(255);
            }
            if(start+count<supplied && page!=BadLink)
                BinaryPrimitives.WriteInt64BigEndian(target[(page==0?20:12)..],offset+4096+band*count);
            for(int i=0;i<count;i++)
                BinaryPrimitives.WriteInt32BigEndian(target[((page==0?64:56)+i*4)..],supplied-start-i);
        }
        public void Dispose(){}
    }

    static void LargeSparseExtensions()
    {
        using var full=new SparseMapSource(2018,16384);
        var two=new SparseFileIndex(full,default);
        Require(full.Reads==2 && two.TryLocate(0,out long end) && end==16_928_219_136-8_388_608,
            "full terminal extension and >4 GiB pointer");
        using var three=new SparseMapSource(2019,16384);
        var index=new SparseFileIndex(three,default);
        Require(three.Reads==3 && index.TryLocate(0,out long start) && start==16_928_219_136+4096 &&
            index.TryLocate(1010,out long middle) && middle==8_455_720_960+4096 &&
            index.TryLocate(2018,out long first) && first==4096,"three headers use full 64-bit offsets");
        three.BadLink=1;
        Reject<InvalidDataException>(()=>new SparseFileIndex(three,default),"premature end of chain");
        Require(three.Reads==5,"do not follow bytes after broken link");
        using var large=new SparseMapSource(2_097_152,2048);
        long before=GC.GetAllocatedBytesForCurrentThread();
        var sw=Stopwatch.StartNew();
        var map=new SparseFileIndex(large,default);
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        Require(large.Reads==2077 && allocated<27*1024*1024 &&
            map.Details is {LogicalBytes:2_199_023_255_040,AbsentBytes:0,SuppliedBands:2_097_152} &&
            map.TryLocate(0,out long physical) && physical==2_199_031_762_944-1_048_576,
            "bounded full-size 32-bit sector index");
        map.Recheck(large,default);
        Require(large.Reads==4154,"one header read per table during recheck");
        Console.WriteLine($"PASS  sparseimage 2,097,152 bands, 2,077 headers, {allocated:N0} bytes allocated, index and recheck {sw.ElapsedMilliseconds} ms");
        using var over=new SparseMapSource(2_097_153,1);
        Reject<NotSupportedException>(()=>new SparseFileIndex(over,default),"bound allocated slots");
        Require(over.Reads==1,"enforce cap before continuation reads");
    }
}
