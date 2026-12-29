using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class HighOffsetSource:ISource
    {
        public long Length=>long.MaxValue;
        public List<(long,int)> Calls {get;}=[];
        public void Read(long offset,Span<byte> destination)
        {
            Bounds.Require(Length,offset,destination.Length);
            Calls.Add((offset,destination.Length));
            for(int i=0;i<destination.Length;i++)destination[i]=(byte)((offset+i)%251);
        }
        public void Dispose(){}
    }

    public static void ExtentReadChecks(string root)
    {
        const int block=4096;
        var rng=new Random(94171);
        byte[] image=new byte[4*MiB];
        rng.NextBytes(image);
        using var source=new BufferSource(image);
        List<(long At,int Size)> calls=[];
        source.ReadTrace=(at,n)=>calls.Add((at,n));
        void Check(Run[] runs,int tail,bool random=false)
        {
            int size=checked((int)runs.Sum(r=>r.Count))-tail;
            long holes=runs.Where(r=>r.Physical==0).Sum(r=>r.Count);
            var data=new ExtentData(runs.Reverse(),size,image.Length,block,holes);
            byte[] expected=new byte[size],buffer=new byte[size+2];
            foreach(var run in runs)
            {
                if(run.Physical==0)continue;
                int length=(int)Math.Min(size-run.Logical,run.Count);
                image.AsSpan((int)run.Physical,length).CopyTo(expected.AsSpan((int)run.Logical));
            }
            void Range(int offset,int length)
            {
                calls.Clear();
                buffer.AsSpan(0,length+2).Fill(0xcd);
                data.Read(source,offset,buffer.AsSpan(1,length));
                Require(buffer[0]==0xcd && buffer[length+1]==0xcd &&
                    buffer.AsSpan(1,length).SequenceEqual(expected.AsSpan(offset,length)),"逐字节及读边界");

                // 用原记录逐段核对每一次实际读，物理区间必须刚好覆盖所需的非空部分。
                int call=-1,remaining=0;
                long at=0;
                foreach(var run in runs)
                {
                    long first=Math.Max(offset,run.Logical);
                    int n=(int)(Math.Min(offset+length,run.Logical+run.Count)-first);
                    if(n<=0)continue;
                    if(run.Physical==0){Require(remaining==0,"不跨稀疏空洞");continue;}
                    if(remaining==0)
                    {
                        Require(++call<calls.Count,"每次都进入来源");
                        (at,remaining)=calls[call];
                        Require(remaining<=MiB || remaining==n,"只合并不超过 1 MiB 的读取");
                    }
                    Require(remaining>=n && at==run.Physical+first-run.Logical,"不跨间隙、倒序或重复区段，不拆分原请求");
                    at+=n;remaining-=n;
                }
                Require(remaining==0 && call+1==calls.Count,"未多读相邻数据或尾部填充");
            }
            Range(size,0);
            Range(size-1,1);
            Range(block-1,2);
            Range(17,size-37);
            if(random)
                for(int i=0;i<512;i++)
                {
                    int offset=rng.Next(size+1);
                    Range(offset,rng.Next(Math.Min(size-offset,131072)+1));
                }
            Range(0,size);
            Require(data.Parts.SequenceEqual(runs) && data.Allocated==size+tail-holes,"原始区段和占用保持不变");
        }
        Check(Enumerable.Range(0,545).Select(i=>new Run(i*block,(i+1)*block,block)).ToArray(),37);
        Require(calls.SequenceEqual(new (long,int)[]{(block,MiB),(block+MiB,MiB),(block+2*MiB,33*block-37)}),
            "连续实块按助手上限合并，末次精确到文件尾");
        Check([new(0,block,block),new(block,2*block,MiB),new(MiB+block,MiB+2*block,2*MiB)],0);
        Require(calls.Select(c=>c.Size).SequenceEqual(new[]{block,MiB,2*MiB}),"不切开原有大段或增加请求");
        Check([new(0,block,block),new(block,0,block),new(2*block,2*block,block),
            new(3*block,2*block,block),new(4*block,block,block),new(5*block,9*block,block)],1);
        Require(calls.Count==5,"空洞两侧物理相邻也不合并");
        var mixed=new List<Run>();
        for(int pos=0,next=1;pos<530;)
        {
            int blocks=rng.Next(1,10);
            int physical=rng.Next(6) switch{0=>0,1=>rng.Next(1,300),_=>next};
            mixed.Add(new Run(pos*block,physical*block,blocks*block));
            pos+=blocks;
            if(physical!=0)next=physical+blocks;
        }
        Check(mixed.ToArray(),193,true);
        using var high=new HighOffsetSource();
        const long logical=8L<<30,address=long.MaxValue-(3*block-1);
        var wide=new ExtentData([new(0,0,logical),new(logical,address,block),
            new(logical+block,address+block,block)],logical+2*block,long.MaxValue,block,logical);
        byte[] end=new byte[block+3];
        wide.Read(high,logical+block-3,end);
        Require(high.Calls.SequenceEqual(new (long,int)[]{(address+block-3,end.Length)}) &&
            end.Select((v,i)=>v==(address+block-3+i)%251).All(b=>b),"超过 4 GiB 的逻辑偏移与接近上限的连续物理地址");
        CheckStreamBoundaries(Path.Combine(root,"sample","Demo.apfs"));
        Console.WriteLine("通过  连续实块合并、单次上限、随机偏移和尾部、空洞、复读、故障与资源分支隔离");
    }

    static void CheckStreamBoundaries(string path)
    {
        const int block=4096,origin=140*block;
        var image=File.ReadAllBytes(path);
        // 在演示卷的内存副本中排成三个连续实块，保留原来的文件长度和三条记录。
        var leaf=image.AsSpan(29*block,block);
        foreach((int from,int to) in new[]{(151,141),(143,142)})
        {
            byte[] value=new byte[24];
            WriteInt64LittleEndian(value,block);
            WriteInt64LittleEndian(value.AsSpan(8),from);
            int found=leaf.IndexOf(value);
            Require(found>0 && leaf.LastIndexOf(value)==found,"演示卷的分段记录唯一");
            WriteInt64LittleEndian(leaf[(found+8)..],to);
            image.AsSpan(from*block,block).CopyTo(image.AsSpan(to*block));
        }
        FixtureChecksum(leaf);
        new Random(7721).NextBytes(image.AsSpan(143*block,2*block));
        using var source=new BufferSource(image);
        var catalog=Open(source);
        var body=catalog.Find(@"读取测试\分段数据.bin")!;
        var other=catalog.Find("欢迎使用.txt")!;
        var map=new ExtentData([new(0,143*block,block),new(block,144*block,block)],
            2*block-17,image.Length,block,policy:catalog.Access);
        var fork=new MacAttribute(MacAttribute.ResourceName,2*block-17,map,null);
        body.Attributes=[fork];
        Require(body.Readable && body.Data!.Mapping!.Parts.Length==3 && !catalog.NeedsAttention,"连续的原始文件记录");
        var ranges=new List<(long,int)>();
        source.ReadTrace=(pos,n)=>{if(pos>=origin)ranges.Add((pos,n));};
        int size=checked((int)body.Length);
        byte[] got=new byte[size];
        catalog.Read(body,0,got);
        Require(got.AsSpan().SequenceEqual(image.AsSpan(origin,size)),"正文数据完整");
        source.ChangeByteForTest(origin+block);
        catalog.Read(body,0,got);
        Require(got.AsSpan().SequenceEqual(image.AsSpan(origin,size)),"重复读取重新进入介质");
        catalog.Read(body,3,got.AsSpan(0,(int)fork.Length-3),fork);
        Require(got.AsSpan(0,(int)fork.Length-3).SequenceEqual(image.AsSpan(143*block+3,(int)fork.Length-3)) &&
            ranges.SequenceEqual(new (long,int)[]{(origin,size),(origin,size),(143*block+3,(int)fork.Length-3)}),
            "正文与物理相邻的资源分支各读各的区间");
        Reject<ArgumentException>(()=>catalog.Read(other,0,new byte[1],fork),"错误的流归属");
        Reject<InvalidDataException>(()=>catalog.Read(body,1,got),"正文越界");
        Reject<InvalidDataException>(()=>catalog.Read(body,fork.Length,new byte[1],fork),"资源分支越界");
        catalog.Access.Protect(catalog,new IndexCoverage([144],block,null),catalog.Volume.Xid+1,default);
        Reject<IOException>(()=>catalog.Read(body,0,new byte[1],fork),"末段受保护即拒绝整个流");
        Reject<InvalidDataException>(()=>map.Read(source,0,new byte[1]),"映射层的访问检查");
        Require(ranges.Count==3 && body.Readable && !fork.Readable && !catalog.Faulted &&
            catalog.IndexProtection is {BlockedAttributes:1,BlockedFiles:0},"受限的资源分支不触及来源且不影响正文");
        source.ReadTrace=(at,n)=>{if(at==origin)throw new OperationCanceledException();};
        Reject<OperationCanceledException>(()=>catalog.Read(body,0,got),"来源取消");
        Require(!catalog.Faulted,"取消不会导致错误断开");
        int attempts=0;
        source.ReadTrace=(at,n)=>{if(at==origin){attempts++;throw new IOException("模拟来源中断");}};
        Reject<IOException>(()=>catalog.Read(body,0,got),"读失败不重试分段");
        Reject<IOException>(()=>catalog.Read(body,0,got),"来源中断后禁止继续");
        Require(attempts==1 && catalog.Faulted,"故障后停止读取");
    }
}
