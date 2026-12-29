using System.Security.Cryptography;
using static Apfs.Core.Bytes;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Core;

public sealed record ImageDetails(string Format,long StoredBytes,long LogicalBytes,
    int Tables,int Ranges,IReadOnlyList<string> Encodings,bool MasterVerified,bool HasStoredCrc,int TablesWithCrc)
{
    // Opening verifies the inventory and master CRC over table descriptors.
    // Checking the actual contents is a separate ImageVerification operation.
    public int SegmentCount {get;init;}=1;
    public string? SegmentId {get;init;}
}

internal enum UdifKind:uint { Zero=0,Raw=1,Skip=2,Adc=0x80000004,Zlib=0x80000005,Bzip2=0x80000006,Lzfse=0x80000007,Xz=0x80000008 }
internal readonly record struct UdifExtent(long Start,long End,long Offset,long Stored,UdifKind Kind);
internal readonly record struct UdifGroup(int First,int Count,uint? Expected);
internal sealed record UdifMember(long FileLength,byte[] Footer,long Start,long DataOffset,long DataLength,
    long XmlOffset,int XmlLength,byte[] XmlDigest,uint? StoredCrc);
internal sealed partial record UdifMap(ImageDetails Info,UdifMember[] Members,UdifExtent[] Ranges,UdifGroup[] Groups)
{
    internal long DataOffset=>Members[0].DataOffset;
    internal long XmlOffset=>Members[0].XmlOffset;
    internal int XmlLength=>Members[0].XmlLength;
    static uint U(ReadOnlySpan<byte> data,int at)=>ReadUInt32BigEndian(data[at..]);
    static long L(ReadOnlySpan<byte> data,int at)=>checked((long)ReadUInt64BigEndian(data[at..]));
    static long Address(ReadOnlySpan<byte> data,int at)=>checked(512*L(data,at));
    static uint? Crc(ReadOnlySpan<byte> b,int p)=>(U(b,p),U(b,p+4)) switch
    {
        (0,0)=>null,(2,32)=>U(b,p+8),
        _=>throw new NotSupportedException("DMG 使用了暂不支持的校验类型或长度。")
    };

    internal static UdifMap? Inspect(ISource src,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(src.Length<512)return null;
        var tail=new byte[512];
        src.Read(src.Length-tail.Length,tail);
        if(!tail.AsSpan(0,4).SequenceEqual("koly"u8))return null;
        try{return Parse(src,tail,cancel);}
        catch(OverflowException){throw new InvalidDataException("DMG 的大小、偏移或数量超出支持范围。");}
    }

    static UdifMap Parse(ISource src,byte[] footer,CancellationToken cancel)
    {
        ReadOnlySpan<byte> t=footer;
        Need(U(t,4)==4 && U(t,8)==512,"DMG 文件尾版本或长度不匹配。");
        if(U(t,56)>1 || U(t,60)>1 || L(t,16)!=0)
            throw new NotSupportedException("请按顺序一起打开分段 DMG 的全部文件。");
        if(L(t,48)!=0)throw new NotSupportedException("暂不支持带旧式资源分支的 DMG 镜像。");
        if((U(t,12)&~5u)!=0 || U(t,488) is not (1 or 2))
            throw new NotSupportedException("DMG 的布局或功能标志不受支持。");
        long size=Address(t,492),origin=L(t,24),stored=L(t,32),plist=L(t,216),length=L(t,224);
        Need(size>0 && length is >0 and <=UdifPlist.MaxLength,"DMG 扇区数量或属性表长度不受支持。");
        Bounds.Require(src.Length-512,origin,stored);
        Bounds.Require(src.Length-512,plist,length);
        Need(plist>=origin+stored || plist+length<=origin,"DMG 的数据与索引位置重叠。");
        var fileCrc=Crc(t,80);
        var master=Crc(t,352);
        var metadata=ReadMetadata(src,plist,(int)length,cancel);
        var parser=new TableReader(origin,stored,size,cancel);
        UdifPlist.Visit(metadata,parser.Parse,cancel);
        var info=parser.Finish(src.Length,master) with{HasStoredCrc=fileCrc.HasValue};
        var file=new UdifMember(src.Length,footer,0,origin,stored,plist,(int)length,SHA256.HashData(metadata),fileCrc);
        return new(info,[file],parser.Entries.ToArray(),parser.Groups.ToArray());
    }

    static byte[] ReadMetadata(ISource src,long plist,int length,CancellationToken cancel)
    {
        var metadata=GC.AllocateUninitializedArray<byte>(length);
        for(int pos=0;pos<metadata.Length;pos+=1024*1024)
        {
            cancel.ThrowIfCancellationRequested();
            src.Read(plist+pos,metadata.AsSpan(pos,Math.Min(1024*1024,metadata.Length-pos)));
        }
        return metadata;
    }

    sealed class TableReader(long origin,long stored,long length,CancellationToken cancel,bool segmented=false)
    {
        const int MaxEntries=600_000;
        readonly List<(long Start,long End)> physical=[];
        internal readonly List<UdifExtent> Entries=[];
        internal readonly List<UdifGroup> Groups=[];
        readonly byte[] checksums=new byte[UdifPlist.MaxTables*4];
        readonly HashSet<UdifKind> methods=[];
        int totalChecksums,totalRecords;
        long next,packed;

        internal void Parse(ReadOnlyMemory<byte> value)
        {
            var b=value.Span;
            Need(b.Length>=244 && b[..4].SequenceEqual("mish"u8) && U(b,4)==1,"DMG 块描述表标识或版本不匹配。");
            int count=checked((int)U(b,200));
            Need(count is >0 and <=MaxEntries && (totalRecords+=count)<=MaxEntries && b.Length==204+40*count,
                 "DMG 块描述表长度与条目数量不一致，或超过上限。");
            long start=Address(b,8),size=Address(b,16),data=L(b,24);
            Need(start==next && size>0 && size<=length-start && data<=stored,
                 "DMG 块描述表的扇区存在间隙、重叠或越界。");
            uint? crc=Crc(b,64);
            if(segmented)
                Need(crc.HasValue && !b[76..200].ContainsAnyExcept((byte)0) &&
                    !b[40..64].ContainsAnyExcept((byte)0) && data==packed,"分段 DMG 区段表的校验信息、保留字段或数据起点无效。");
            if(crc.HasValue)
                WriteUInt32BigEndian(checksums.AsSpan(totalChecksums++*4),crc.Value);
            int first=Entries.Count;
            for(int j=0;j<count;j++)
            {
                if((j&511)==0)cancel.ThrowIfCancellationRequested();
                var run=b.Slice(204+40*j,40);
                uint tag=U(run,0);
                long relative=Address(run,8),available=Address(run,16),from=L(run,24),n=L(run,32);
                bool last=j==count-1;
                Need(last==(tag==uint.MaxValue),"DMG 块描述表的结束位置无效。");
                if(segmented)
                {
                    Need(U(run,4)==0 && checked(data+from)==packed && (!last || relative==size),
                        "分段 DMG 区段的标志、数据位置或结束记录不一致。");
                    if(!last && (UdifKind)tag is not (UdifKind.Raw or UdifKind.Zero or UdifKind.Skip or
                        UdifKind.Adc or UdifKind.Zlib or UdifKind.Bzip2 or UdifKind.Lzfse or UdifKind.Xz))
                        throw new NotSupportedException($"分段 DMG 不支持区段类型 0x{tag:X8}。");
                    packed=checked(packed+n);
                }
                if(last || tag==0x7ffffffe)
                {
                    Need(available==0 && n==0 && (!last || relative==size || relative==0),
                         "DMG 注释或结束标记含有数据。");
                    continue;
                }
                Need(relative==next-start && available>0 && available<=size-relative,
                    "DMG 区段未按顺序覆盖全部扇区。");
                UdifKind method=(UdifKind)tag;
                switch(method)
                {
                    case UdifKind.Zero:case UdifKind.Skip:
                        Need(n==0,"DMG 空白区段不应含压缩数据。");break;
                    case UdifKind.Raw:
                        Need(n==available,"DMG 原始区段长度不符。");break;
                    case UdifKind.Adc:case UdifKind.Zlib:case UdifKind.Lzfse:
                    case UdifKind.Bzip2:case UdifKind.Xz:
                        Need(n is >0 and <=ImageDecoding.MaxInput && available<=ImageDecoding.MaxOutput,
                            "DMG 压缩块超出支持的大小限制。");
                        if(method is UdifKind.Lzfse or UdifKind.Bzip2 or UdifKind.Xz && !NativeDecoder.Available)
                            throw new NotSupportedException($"无法加载随附的 {method} 解码组件。");
                        break;
                    default:throw new NotSupportedException($"无法解码 DMG 区段类型 0x{tag:X8}。");
                }
                long offset=checked(data+from);
                Bounds.Require(stored,offset,n);
                if(n!=0 && !segmented)physical.Add((offset,offset+n));
                methods.Add(method);
                Entries.Add(new(next,next+available,origin+offset,n,method));
                next+=available;
            }
            Need(next==start+size,"DMG 区段有缺口，不能将缺失扇区当作空白内容。");
            Groups.Add(new(first,Entries.Count-first,crc));
        }

        internal ImageDetails Finish(long fileLength,uint? master)
        {
            Need(next==length && Entries.Count!=0,"DMG 扇区总数与映像长度不匹配。");
            Need(!segmented || packed==stored,"分段 DMG 的数据分支未被完整描述。");
            physical.Sort();
            for(int i=1;i<physical.Count;i++)
                Need(physical[i-1].End<=physical[i].Start,"DMG 的物理数据区段发生重叠。");
            if(master.HasValue)Need(totalChecksums>0 && Crc32(checksums.AsSpan(0,totalChecksums*4))==master.Value,
                "DMG 主校验值与分区记录不一致。");
            return new("DMG · UDIF",fileLength,length,Groups.Count,Entries.Count,
                methods.Order().Select(m=>m switch{UdifKind.Adc=>"ADC",UdifKind.Zlib=>"Zlib",UdifKind.Lzfse=>"LZFSE",
                    UdifKind.Raw=>"原始数据",UdifKind.Bzip2=>"Bzip2",UdifKind.Xz=>"XZ",
                    _=>"空白区段"}).Distinct().ToArray(),master.HasValue,false,totalChecksums);
        }
    }
}
