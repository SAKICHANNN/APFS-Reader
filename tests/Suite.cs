using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
namespace Apfs.Tests;

internal sealed class BufferSource(byte[] bytes):ISource
{
    public long Length=>bytes.LongLength;
    public long Reads;
    public long DataReads;
    public int Largest;
    public Action<long,int>? ReadTrace;
    internal void ChangeByteForTest(int at)=>bytes[at]^=1;
    public void Read(long offset,Span<byte> target)
    {
        Bounds.Require(Length,offset,target.Length);
        ReadTrace?.Invoke(offset,target.Length);
        Interlocked.Increment(ref Reads);
        if(offset>=128*4096)Interlocked.Increment(ref DataReads);
        Largest=Math.Max(Largest,target.Length);
        bytes.AsSpan(checked((int)offset),target.Length).CopyTo(target);
    }
    public void Dispose(){}
}

internal static partial class Suite
{
    static int count;
    internal static void Require(bool test,string message)
    {
        if(!test)throw new Exception("FAILED: "+message);
        Interlocked.Increment(ref count);
    }
    internal static void Reject<T>(Action action,string message) where T:Exception
    {
        try{action();}
        catch(T){Interlocked.Increment(ref count);return;}
        throw new Exception("DID NOT REJECT: "+message);
    }
    internal static Catalog Open(ISource src,int? sector=null)
    {
        var p=DiskLayout.Read(src,sector).Single();
        var c=new Container(p.Open(src));
        var s=c.OpenBest();
        return s.Read(s.Volumes.Single());
    }
    internal static byte[] Contents(Catalog c,string path)
    {
        var e=c.Find(path)??throw new Exception($"Missing {path}");
        Require(e.Readable && e.Length<16*1024*1024,"small file");
        var b=new byte[e.Length];
        c.Read(e,0,b);
        return b;
    }
    static void Ranges(Catalog c,Entry f,byte[] expected,int cases)
    {
        Require(f.Length==expected.Length,"length for "+f.Name);
        Parallel.For(0,cases,i=>
        {
            var rnd=new Random(i);
            int off=rnd.Next(expected.Length+1);
            int size=rnd.Next(expected.Length-off+1);
            byte[] buf=new byte[size];
            c.Read(f,off,buf);
            Require(buf.AsSpan().SequenceEqual(expected.AsSpan(off,size)),"range for "+f.Name);
        });
        Reject<InvalidDataException>(()=>c.Read(f,-1,new byte[2]),"negative offset");
        Reject<InvalidDataException>(()=>c.Read(f,long.MaxValue,new byte[2]),"overflow");
        Reject<InvalidDataException>(()=>c.Read(f,f.Length,new byte[1]),"end");
        Require(!c.Faulted,"caller error should not fault source");
    }
    static void Demo(string dir)
    {
        var image=File.ReadAllBytes(Path.Combine(dir,"Demo.apfs"));
        using var src=new BufferSource(image);
        var c=Open(src);
        Require(c.Stats is { ReadableFiles:11,Folders:4,Unavailable:0 } && !c.Log.Partial,"clean synthetic directory");
        Require(src.DataReads==0,"indexing never reads data");
        Require(c.Find("..") is null && c.Find(@"..\x") is null && c.Find(@"旅行手记\..\x") is null &&
            c.Find(@"\欢迎使用.txt:ads") is null,"path traversal and ADS");
        Require(c.Find("旅行手记/北海道/小樽 · 晴.txt")?.Readable==true,"unicode name");
        Ranges(c,c.Find(@"读取测试\分段数据.bin")!,Enumerable.Range(0,3*4096-37)
            .Select(i=>(byte)((i%4096*17+i/4096)%251)).ToArray(),2048);
        Ranges(c,c.Find(@"读取测试\稀疏数据.bin")!,Enumerable.Range(0,3*4096)
            .Select(i=>(byte)(i<4096?90:i>=8192?92:0)).ToArray(),1024);
        foreach(var (name,n) in new[]{("内联压缩.txt",85),("外部压缩.txt",86)})
            Ranges(c,c.Find(@"读取测试\"+name)!,Encoding.UTF8.GetPreamble().Concat(
                Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("压缩内容能完整还原。\r\n",n)))).ToArray(),256);
        var digest=c.ComputeHash(c.Find("欢迎使用.txt")!);
        Require(digest.StartsWith("8b97abf8d9ec",StringComparison.Ordinal),"demo hash");
        using var other=new BufferSource(File.ReadAllBytes(Path.Combine(dir,"Adversarial.apfs")));
        var damaged=Open(other);
        Require(damaged.Log.Partial && damaged.Stats.Unavailable==8,"adversarial image");
        Require(damaged.Log.Count("name.alias")==12,"lossless aliases");
        var boundary=damaged.Find("边界")!;
        var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in boundary.Children)
        {
            Require(entry.Name.Length<=240 && entry.Name.IndexOfAny(Path.GetInvalidFileNameChars())<0 &&
                    aliases.Add(entry.Name) && !entry.Name.EndsWith('.') && !entry.Name.EndsWith(' '),"safe names");
            Require(ReferenceEquals(entry,damaged.Find(entry.Path)),"unique name mapping");
            if(entry.Readable && entry.Length<200)
                Require(Encoding.UTF8.GetString(Contents(damaged,entry.Path)).EndsWith($"identity {entry.ObjectId-60}\n",StringComparison.Ordinal),
                    "collision did not overwrite data");
            if(!entry.Readable)
                Reject<IOException>(()=>damaged.Read(entry,0,Span<byte>.Empty),"missing layout cannot become empty file");
        }
        var large=damaged.Find(@"边界\空白大文件.bin")!;
        Require(large.Length==5L<<30,"64-bit file size");
        var nearEnd=Enumerable.Repeat((byte)88,700).ToArray();
        damaged.Read(large,(1L<<32)-320,nearEnd);
        Require(nearEnd.All(b=>b==0),"sparse beyond 4 GiB");
        Reject<ArgumentException>(()=>damaged.Read(c.Find("欢迎使用.txt")!,0,new byte[1]),"cross-volume entry");
        Reject<ArgumentException>(()=>damaged.ComputeHash(c.Find(@"项目资料\空文件.txt")!),"cross-volume empty file");
        foreach(int sector in new[]{512,4096})
        {
            byte[] gpt=File.ReadAllBytes(Path.Combine(dir,$"Gpt{sector}.img"));
            using var source=new BufferSource(gpt);
            var q=DiskLayout.Read(source).Single();
            Require(q.Start==1048576 && q.Length==image.Length && q.SectorSize==sector &&
                q.Id==Guid.Parse("08555517-2169-466f-b64f-ad78ad0adbec"),"GPT layout");
            var cat=Open(source,sector);
            Require(cat.ComputeHash(cat.Find("欢迎使用.txt")!)==digest,"GPT payload");
            Reject<InvalidDataException>(()=>DiskLayout.Read(source,sector==512?4096:512),"wrong device sector");
            foreach(int at in new[]{sector+16,sector*2+15,gpt.Length-sector+24,gpt.Length-sector-17})
            {
                gpt[at]^=1;
                Reject<InvalidDataException>(()=>DiskLayout.Read(source,sector),"damaged GPT");
                gpt[at]^=1;
            }
        }
        Reject<InvalidDataException>(()=>DiskLayout.Read(src,512),"raw image cannot pretend to be a physical GPT drive");
        Reject<OperationCanceledException>(()=>c.Verify(true,new CancellationToken(true)),"verification cancelled");
        Require(!c.Faulted,"cancellation isn't data damage");
        int signals=0;
        c.Invalidated+=_=>signals++;
        image[4096+12]^=128;
        Reject<InvalidDataException>(()=>c.Verify(),"medium changed");
        image[4096+12]^=128;
        Reject<IOException>(()=>c.Verify(),"old handle not revived");
        Require(c.Faulted && signals==1,"fault signalled once");
        CheckpointCases(image);
        ExtendedFieldCases(image);
        foreach(int block in new[]{0,1,2,20,21,22,23,24,28,29})
        {
            image[block*4096+39]^=1;
            Reject<InvalidDataException>(()=>Open(src),$"checksum block {block}");
            image[block*4096+39]^=1;
        }
        var overflow=new Run(0,long.MaxValue-4095,4096);
        Reject<InvalidDataException>(()=>new ExtentData([overflow],64,long.MaxValue,4096),"off-disk extent");
        Require(!new ExtentData([new(0,4096,4096),new(4096,16384,4096)],4096,20480,4096)
            .Description.Contains("空洞"),"preallocation permitted");
        Reject<InvalidDataException>(()=>new ExtentData([new(0,0,8192)],1,20000,4096,0),"unexpected sparse run");
        Require(!src.Reads.Equals(0),"nonempty test");
        Console.WriteLine("PASS  synthetic sources, Unicode, GPT, aliases, boundaries, corruption, removal and concurrent reads");
    }
}
