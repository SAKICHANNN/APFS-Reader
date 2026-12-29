using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Core;

/// A partial or failed read throws. Deliberately no write, seek, or file system control operation.
public interface ISource : IDisposable
{
    long Length { get; }
    void Read(long offset, Span<byte> destination);
}

// Verified file reads cannot reuse decompressed output from a pass
// already counted as evidence. All slices forward this boundary.
internal interface IBufferedSource
{
    void BeginPass(bool checkLayout,CancellationToken cancel);
}

public sealed class ImageSource : ISource,IBufferedSource
{
    private readonly SafeFileHandle handle;
    readonly InputPath? parent;
    readonly LocalStamp stamp;
    public long Length { get; }
    public string PathName { get; }
    private readonly DateTime opened;
    internal bool SameFile=>parent!=null?WindowsInput.Stamp(handle,false)==stamp:
        Length==RandomAccess.GetLength(handle) && opened==File.GetLastWriteTimeUtc(handle);

    public ImageSource(string path,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        PathName = WindowsNames.FullLocalPath(path,file:true);
        if(OperatingSystem.IsWindows())
        {
            if(PathName.Length<4 || PathName.StartsWith(@"\\",StringComparison.Ordinal) || PathName.AsSpan(2).Contains(':') ||
                Path.GetDirectoryName(PathName) is not string directory)
                throw new IOException("只支持本地普通镜像文件。");
            string file=Path.GetFileName(PathName);
            WindowsInput.CheckPart(file);
            parent=new InputPath(directory,cancel);
            try
            {
                cancel.ThrowIfCancellationRequested();
                handle=parent.OpenFile(file)!;
                try{stamp=WindowsInput.Stamp(handle,false);Length=stamp.Length;}
                catch{handle.Dispose();throw;}
            }
            catch{parent.Dispose();throw;}
            return;
        }
        if ((File.GetAttributes(PathName) & (FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device)) != 0)
            throw new IOException("请选择普通镜像文件，不能使用链接或设备路径。");
        handle = File.OpenHandle(PathName, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        try { Length = RandomAccess.GetLength(handle);opened=File.GetLastWriteTimeUtc(handle); }
        catch { handle.Dispose(); throw; }
    }

    public void Read(long offset, Span<byte> destination)
    {
        Bounds.Require(Length, offset, destination.Length);
        while (!destination.IsEmpty)
        {
            int n = RandomAccess.Read(handle, destination, offset);
            if (n <= 0) throw new EndOfStreamException("镜像意外结束。");
            destination = destination[n..];
            offset += n;
        }
    }
    void IBufferedSource.BeginPass(bool checkLayout,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(checkLayout && !SameFile)throw new IOException("镜像文件的身份或状态已变，已停止读取。");
    }
    public void Dispose(){handle.Dispose();parent?.Dispose();}
}

/// A non-owning bounded view into a source.
public sealed class Slice : ISource,IBufferedSource
{
    readonly ISource source;
    readonly long start;
    public long Length { get; }
    public Slice(ISource source, long start, long length)
    {
        Bounds.Require(source.Length, start, length);
        this.source = source;
        this.start = start;
        Length = length;
    }
    public void Read(long offset, Span<byte> destination)
    {
        Bounds.Require(Length, offset, destination.Length);
        source.Read(checked(start + offset), destination);
    }
    void IBufferedSource.BeginPass(bool checkLayout,CancellationToken cancel)
    {
        if(source is IBufferedSource inner)inner.BeginPass(checkLayout,cancel);
    }
    public void Dispose() { }
}

public static class Bounds
{
    public static void Require(long length, long offset, long count)
    {
        if (length < 0 || offset < 0 || count < 0 || count > length || offset > length - count)
            throw new InvalidDataException("读取范围超出介质或记录边界。");
    }
}

internal static class Bytes
{
    public static readonly UTF8Encoding Utf8 = new(false, true);
    public static ushort U16(this ReadOnlySpan<byte> b,int o) => ReadUInt16LittleEndian(b[o..]);
    public static uint U32(this ReadOnlySpan<byte> b,int o) => ReadUInt32LittleEndian(b[o..]);
    public static ulong U64(this ReadOnlySpan<byte> b,int o) => ReadUInt64LittleEndian(b[o..]);
    public static long I64(this ReadOnlySpan<byte> b,int o) => ReadInt64LittleEndian(b[o..]);
    public static string CString(ReadOnlySpan<byte> b)
    {
        int at=b.IndexOf((byte)0);
        return Utf8.GetString(at < 0 ? b : b[..at]);
    }
    public static void Need(bool ok,string msg)
    {
        if (!ok) throw new InvalidDataException(msg);
    }
    public static DateTime? Date(long ns)
    {
        if (ns == 0) return null;
        try {return DateTime.UnixEpoch.AddTicks(ns/100);}
        catch(ArgumentOutOfRangeException) {return null;}
    }
    static readonly uint[] ieee=MakeCrc32();
    static uint[] MakeCrc32()
    {
        var table=new uint[8*256];
        for(uint n=0;n<256;n++)
        {
            uint x=n;
            for(int k=0;k<8;k++) x=(x>>1)^((x&1)==0?0:0xedb88320u);
            table[n]=x;
        }
        for(int i=256;i<table.Length;i++)
        {
            uint x=table[i-256];
            table[i]=table[(byte)x]^(x>>8);
        }
        return table;
    }
    // Reflected IEEE CRC-32 for GPT and UDIF. The input seed is a finished CRC.
    public static uint Crc32(ReadOnlySpan<byte> data,uint seed=0)
    {
        uint x=~seed;
        var t=ieee;
        while(data.Length>=8)
        {
            x^=ReadUInt32LittleEndian(data);
            x=t[1792+(byte)x]^t[1536+(byte)(x>>8)]^t[1280+(byte)(x>>16)]^t[1024+(x>>24)]^
              t[768+data[4]]^t[512+data[5]]^t[256+data[6]]^t[data[7]];
            data=data[8..];
        }
        foreach(byte b in data)x=(x>>8)^t[(byte)(x^b)];
        return ~x;
    }
    public static bool Valid(ReadOnlySpan<byte> b)
    {
        if (b.Length<32 || b.Length%4!=0 || b.U64(0)==0) return false;
        ulong a=0,c=0;
        for(int p=8;p<b.Length;p+=4){a+=b.U32(p);c+=a;}
        const ulong m=uint.MaxValue;
        ulong low=m-((a+c)%m);
        ulong high=m-((a+low)%m);
        return (low|(high<<32))==b.U64(0);
    }
}

public sealed record Partition(long Start,long Length,Guid Id,string Label,int SectorSize)
{
    public static readonly Guid ApfsType = new("7c3457ef-0000-11aa-aa11-00306543ecac");
    public Slice Open(ISource src) => new(src,Start,Length);
}

public static class DiskLayout
{
    record Table(Guid Disk, long Here,long Other,long First,long Last,uint Count,uint EntrySize,uint Crc,byte[] Array);
    public static IReadOnlyList<Partition> Read(ISource source, int? requireGptSector=null)
    {
        if(source.Length<4096)throw new InvalidDataException("文件过小，无法识别 APFS。");
        Span<byte> prefix = stackalloc byte[4096];
        source.Read(0,prefix);
        if (requireGptSector is null && prefix.Slice(32,4).SequenceEqual("NXSB"u8))
            return [new(0,source.Length,Guid.Empty,"APFS 容器",0)];
        foreach(int sector in new[]{512,4096})
        {
            if (requireGptSector!=null && requireGptSector!=sector || source.Length%sector!=0 || source.Length<sector*6) continue;
            Span<byte> header=new byte[sector];
            source.Read(sector,header);
            if (!header[..8].SequenceEqual("EFI PART"u8)) continue;
            var a=ReadTable(source,sector,1,header);
            Bytes.Need(a.Other==source.Length/sector-1,"GPT 备用表位置或镜像长度不符。");
            source.Read(checked(a.Other*sector),header);
            var b=ReadTable(source,sector,a.Other,header);
            Bytes.Need(a.Other==b.Here && b.Other==a.Here && b.Disk==a.Disk &&
                a.First==b.First && a.Last==b.Last && a.Count==b.Count && a.EntrySize==b.EntrySize &&
                a.Crc==b.Crc && a.Array.AsSpan().SequenceEqual(b.Array),"GPT 主表和备用表不一致，已拒绝使用。");
            HashSet<Guid> ids=[];
            List<(long start,long end)> allocated=[];
            List<Partition> result=[];
            for (int i=0;i<(int)a.Count;i++)
            {
                ReadOnlySpan<byte> e=a.Array.AsSpan(i*(int)a.EntrySize,(int)a.EntrySize);
                var type=new Guid(e[..16]);
                if(type==Guid.Empty) continue;
                var id=new Guid(e[16..32]);
                long first=e.I64(32),last=e.I64(40);
                Bytes.Need(id!=Guid.Empty && ids.Add(id) && first>=a.First && first<=last && last<=a.Last,"GPT 分区标识或范围无效。");
                allocated.Add((first,last));
                if(type==Partition.ApfsType)
                    result.Add(new(checked(first*sector),checked((last-first+1)*sector),id,Encoding.Unicode.GetString(e[56..128]).TrimEnd('\0'),sector));
            }
            allocated.Sort();
            for(int i=1;i<allocated.Count;i++)Bytes.Need(allocated[i].start>allocated[i-1].end,"GPT 分区有重叠。");
            if (result.Count==0) throw new InvalidDataException("此 GPT 磁盘没有 APFS 分区。");
            return result;
        }
        throw new InvalidDataException("未找到 APFS 容器或 GPT 分区表。请选择含 APFS 的磁盘镜像。");
    }

    static Table ReadTable(ISource source,int sector,long at,Span<byte> bytes)
    {
        ReadOnlySpan<byte> b=bytes;
        int n=(int)b.U32(12);
        Bytes.Need(b[..8].SequenceEqual("EFI PART"u8) && n>=92 && n<=sector && b.I64(24)==at,"GPT 头无效。");
        var stored=b.U32(16);
        bytes.Slice(16,4).Clear();
        Bytes.Need(Bytes.Crc32(b[..n])==stored,"GPT 头 CRC 不匹配。");
        var disk=new Guid(b[56..72]);
        long other=b.I64(32),first=b.I64(40),last=b.I64(48),start=b.I64(72);
        uint count=b.U32(80),stride=b.U32(84),hash=b.U32(88);
        Bytes.Need(disk!=Guid.Empty && count is >0 and <= 16384 && stride is >=128 and <=1024 && stride%8==0
            && first>=2 && last>=first && last<source.Length/sector-1 && start>1 && start<source.Length/sector,"GPT 结构超出支持范围。");
        long tableEnd=start+((long)count*stride+sector-1)/sector;
        Bytes.Need(at==1 ? tableEnd<=first : start>last && tableEnd<=at,"GPT 条目区与分区重叠。");
        byte[] data=new byte[checked((int)(count*stride))];
        source.Read(checked(start*sector),data);
        Bytes.Need(hash==Bytes.Crc32(data),"GPT 分区表 CRC 不匹配。");
        return new(disk,at,other,first,last,count,stride,hash,data);
    }
}
