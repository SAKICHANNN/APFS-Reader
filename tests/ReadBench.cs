using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    enum AccessPattern { Sequential, Random, SamePage }
    readonly record struct ReadCase(string Name,int Target,int Size,int Jobs,AccessPattern Pattern,int Workers=1);
    delegate void Reader(int offset,byte[] buffer,IntPtr address);
    sealed class CountedSource(ISource inner):ISource
    {
        public long Length=>inner.Length;
        public long Calls;
        public void Read(long offset,Span<byte> destination)
        {
            Interlocked.Increment(ref Calls);
            inner.Read(offset,destination);
        }
        public void Dispose(){}
    }

    // 两个入口都不创建盘符。介质仅为内存合成卷或测试助手固定的演示镜像。
    public static async Task ReadBench(string root,bool lab)
    {
        string file=Path.Combine(root,"sample","Demo.apfs");
        var demo=File.ReadAllBytes(file);
        Require(Convert.ToHexString(SHA256.HashData(demo))=="38CC626F9BA930C3F5609B228AE6DCCD7EDBF317608B65C00AA0D863CE8AA679",
            "读取基准需要原始演示镜像");
        if(!lab)
        {
            MountRuntime.Prepare();
            CallbackBench(demo);
            return;
        }
        var fixture=Path.Combine(root,"sample","Gpt4096.img");
        var helper=Path.Combine(root,"native","Apfs.Bridge.Lab.exe");
        using var disk=File.OpenRead(fixture);
        using var guard=File.OpenRead(helper);
        Require(Convert.ToHexString(SHA256.HashData(disk))=="09D9E3A39A9F3CA4DAB5F959F8130D41023988EF1E1369E2923E8F052F937229",
            "测试助手只允许打开固定的 4096 字节扇区演示镜像");
        var binary=File.ReadAllBytes(helper);
        Require(binary.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Gpt4096.img"))>=0 &&
            binary.AsSpan().IndexOf(Encoding.Unicode.GetBytes("PhysicalDrive"))<0,"只允许非提权的模拟助手");
        using var source=new ImageSource(file);
        using var channel=await PartitionSource.LabAsync(TestTarget(4096),root);
        foreach(var c in new ReadCase[]{
            new("seq-1m",demo.Length,MiB,48,AccessPattern.Sequential),
            new("seq-64k",demo.Length,65536,384,AccessPattern.Sequential),
            new("seq-4k",demo.Length,4096,1024,AccessPattern.Sequential),
            new("seek-4k",demo.Length,4096,512,AccessPattern.Random),
            new("repeat-4k",demo.Length,4096,512,AccessPattern.SamePage),
            new("dual-4k",demo.Length,4096,256,AccessPattern.Random,2)})
        {
            for(int round=0;round<6;round++)
                foreach(char test in round%2==0?"IL":"LI")
                {
                    ISource reader=test=='I'?source:channel;
                    Measure(c,round,test=='I'?"ImageSource":"LabIPC",demo,0,
                        (offset,buffer,_)=>reader.Read(offset,buffer.AsSpan(0,c.Size)));
                }
        }
        // 读取同一段非空测试数据。只改变逻辑记录的切分，两个布局的物理地址完全相同。
        // 对照单段可估计在单次请求内合并连续读的收益上限，不假定真实照片有相同分段。
        int origin=128*4096;
        using var counted=new CountedSource(channel);
        foreach(var c in new ReadCase[]{
            new("runs-64k",65536,65536,48,AccessPattern.Sequential),
            new("runs-1m",MiB,MiB,32,AccessPattern.Sequential)})
        {
            ExtentData Layout(int n)
            {
                int part=c.Size/n;
                return new ExtentData(Enumerable.Range(0,n).Select(i=>new Run(i*part,origin+i*part,part)),
                    c.Size,channel.Length,4096);
            }
            var single=Layout(1);
            var split=Layout(16);
            for(int round=0;round<6;round++)
                foreach(char test in round%2==0?"SM":"MS")
                {
                    var layout=test=='S'?single:split;
                    var calls=Measure(c,round,test=='S'?"OneRun":"SixteenRuns",demo,origin,
                        (offset,buffer,_)=>layout.Read(counted,offset,buffer.AsSpan(0,c.Size)),counted);
                    Require(counted.Calls>=calls,"每次重复请求均重新读取助手");
                }
        }
    }

    // 只改变内存副本，将两个普通文件的单段数据移到追加区。其余目录记录保持不变。
    static byte[] LargerDemo(byte[] demo)
    {
        var data=new byte[demo.Length+120*MiB];
        demo.CopyTo(data,0);
        new Random(49251).NextBytes(data.AsSpan(demo.Length));
        foreach(int block in new[]{0,2})
        {
            var nx=data.AsSpan(block*4096,4096);
            WriteInt64LittleEndian(nx[40..],data.Length/4096);
            FixtureChecksum(nx);
        }
        var leaf=data.AsSpan(29*4096,4096);
        int changed=0;
        for(int i=0;i<ReadInt32LittleEndian(leaf[36..]);i++)
        {
            int slot=56+8*i;
            int key=56+ReadUInt16LittleEndian(leaf[42..])+ReadUInt16LittleEndian(leaf[slot..]);
            ulong tag=ReadUInt64LittleEndian(leaf[key..]),id=tag&((1UL<<60)-1);
            if(id is not (40 or 41))continue;
            var v=leaf[(4096-ReadUInt16LittleEndian(leaf[(slot+4)..]))..];
            long length=(id==40?24:96)*MiB;
            if(tag>>60==3)
            {
                WriteInt64LittleEndian(v[100..],length);
                WriteInt64LittleEndian(v[108..],length);
                WriteInt64LittleEndian(v[124..],length);
            }
            else
            {
                Require(tag>>60==8,"演示文件仅有一个区段");
                WriteInt64LittleEndian(v,length);
                WriteInt64LittleEndian(v[8..],(demo.Length+(id==40?0:24*MiB))/4096);
            }
            changed++;
        }
        Require(changed==4,"两条文件记录和两个区段");
        FixtureChecksum(leaf);
        return data;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CallbackBench(byte[] demo)
    {
        byte[] image=LargerDemo(demo);
        using var source=new BufferSource(image);
        var catalog=Open(source);
        Require(!catalog.NeedsAttention && catalog.Stats.ReadableFiles==11,"合成卷目录完整");
        var counters=new MountCounters();
        var fs=new ReadOnlyFileSystem(catalog,1,counters,MountRole.Single);
        string[] order=["ABC","CBA","BCA","ACB","CAB","BAC"];
        foreach(var c in new ReadCase[]{
            new("photo-64k",24*MiB,65536,2304,AccessPattern.Sequential),
            new("video-1m",96*MiB,MiB,288,AccessPattern.Sequential),
            new("seek-64k",96*MiB,65536,2048,AccessPattern.Random),
            new("seek-4k",96*MiB,4096,24576,AccessPattern.Random),
            new("repeat-4k",96*MiB,4096,24576,AccessPattern.SamePage),
            new("dual-4k",96*MiB,4096,12288,AccessPattern.Random,2)})
        {
            bool photo=c.Target==24*MiB;
            var file=catalog.Find(photo?"欢迎使用.txt":@"旅行手记\海岸日记.txt")!;
            int start=demo.Length+(photo?0:24*MiB);
            Require(file.Length==c.Target && file.Readable,"合成文件可读取");
            Require(fs.Open(file.Path,0,1,out var node,out var desc,out _,out _)==0,"打开回调基准的普通文件");
            try
            {
                void Direct(int offset,byte[] output,IntPtr unused)=>catalog.Read(file,offset,output.AsSpan(0,c.Size));
                void Staged(int offset,byte[] unused,IntPtr ptr)
                {
                    var scratch=ArrayPool<byte>.Shared.Rent(c.Size);
                    try
                    {
                        catalog.Read(file,offset,scratch.AsSpan(0,c.Size));
                        Marshal.Copy(scratch,0,ptr,c.Size);
                    }
                    finally{ArrayPool<byte>.Shared.Return(scratch,true);}
                }
                void Callback(int offset,byte[] unused,IntPtr ptr)
                {
                    if(fs.Read(node,desc,ptr,(ulong)offset,(uint)c.Size,out uint n)!=0 || n!=c.Size)
                        throw new IOException("WinFsp 读取回调未返回预期长度");
                }
                for(int round=0;round<order.Length;round++)
                    foreach(char test in order[round])
                    {
                        long before=source.DataReads,count=counters.Reads;
                        Reader read=test switch{'A'=>Direct,'B'=>Staged,_=>Callback};
                        int calls=Measure(c,round,test switch{'A'=>"Catalog",'B'=>"Staged",_=>"Callback"},image,start,read);
                        Require(source.DataReads-before==calls && counters.Reads-count==(test=='C'?calls:0) &&
                            counters.Errors==0 && counters.Activity.ActiveReads==0,"每次请求均实际读回来源");
                    }
            }
            finally{fs.Cleanup(node,desc,null!,0);fs.Close(node,desc);}
            Require(counters.Activity.OpenReadHandles==0,"每轮结束关闭读句柄");
        }
    }

    // 每个工作线程有一块固定输出。逐请求计时不含比较，整轮耗时和进程 CPU 含校验。
    // 首次调用和预热均单独执行，不清系统缓存，不将首次调用称为冷盘读取。
    static int Measure(ReadCase c,int round,string mode,byte[] expected,int origin,Reader read,CountedSource? counted=null)
    {
        if(counted!=null)counted.Calls=0;
        using var ready=new CountdownEvent(c.Workers);
        using var start=new ManualResetEventSlim();
        using var process=Process.GetCurrentProcess();
        long[] timings=new long[c.Jobs*c.Workers],allocated=new long[c.Workers],first=new long[c.Workers];
        int warm=Math.Min(32,c.Jobs/4);
        var tasks=Enumerable.Range(0,c.Workers).Select(worker=>Task.Factory.StartNew(()=>
        {
            int[] offsets=new int[c.Jobs];
            var random=new Random(9137+round*113+worker);
            for(int i=0;i<c.Jobs;i++)
                offsets[i]=c.Pattern switch {
                    AccessPattern.Sequential=>i*c.Size%c.Target,
                    AccessPattern.Random=>random.Next(c.Target-c.Size+1),
                    _=>128*4096
                };
            byte[] buffer=new byte[c.Size+8];
            buffer.AsSpan(c.Size).Fill(0xa5);
            var pin=GCHandle.Alloc(buffer,GCHandleType.Pinned);
            try
            {
                IntPtr address=pin.AddrOfPinnedObject();
                long One(int offset)
                {
                    buffer[0]=(byte)~expected[origin+offset];
                    buffer[c.Size-1]=(byte)~expected[origin+offset+c.Size-1];
                    long tick=Stopwatch.GetTimestamp();
                    read(offset,buffer,address);
                    long duration=Stopwatch.GetTimestamp()-tick;
                    if(!buffer.AsSpan(0,c.Size).SequenceEqual(expected.AsSpan(origin+offset,c.Size)) ||
                        buffer.AsSpan(c.Size).ContainsAnyExcept((byte)0xa5))
                        throw new InvalidDataException($"数据或边界不符 {mode} {c.Name} {offset}");
                    return duration;
                }
                try
                {
                    first[worker]=One(offsets[0]);
                    for(int i=1;i<warm;i++)One(offsets[i]);
                }
                finally{ready.Signal();}
                start.Wait();
                long mark=GC.GetAllocatedBytesForCurrentThread();
                for(int i=0;i<offsets.Length;i++)timings[worker*c.Jobs+i]=One(offsets[i]);
                allocated[worker]=GC.GetAllocatedBytesForCurrentThread()-mark;
            }
            finally{pin.Free();}
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default)).ToArray();
        if(!ready.Wait(TimeSpan.FromSeconds(60))){start.Set();throw new TimeoutException("预热超时");}
        var cpu=process.TotalProcessorTime;
        var clock=Stopwatch.StartNew();
        start.Set();Task.WaitAll(tasks);
        clock.Stop();
        cpu=process.TotalProcessorTime-cpu;
        Array.Sort(timings);
        double Us(long tick)=>Math.Round(tick*1e6/Stopwatch.Frequency,3);
        double P(int p)=>Us(timings[(timings.Length*p+99)/100-1]);
        double mib=timings.Length*(double)c.Size/MiB;
        Console.WriteLine(JsonSerializer.Serialize(new{
            workload=c.Name,mode,round,targetBytes=c.Target,requestBytes=c.Size,workers=c.Workers,
            calls=timings.Length,verifiedMiB=mib,warmPerWorker=warm,firstWorkerUs=first.Select(Us),
            p50us=P(50),p95us=P(95),p99us=P(99),readSumMs=Us(timings.Sum())/1000,
            wallMs=clock.Elapsed.TotalMilliseconds,checkedMiBs=Math.Round(mib/clock.Elapsed.TotalSeconds,2),
            processCpuMs=cpu.TotalMilliseconds,workerBytes=allocated.Sum(),
            sourceCallsPerRequest=counted?.Calls/(double)((c.Jobs+warm)*c.Workers)
        }));
        return (c.Jobs+warm)*c.Workers;
    }
}
