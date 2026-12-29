using System.Security.Cryptography;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

internal sealed partial class UdifSource
{
    internal const int MaxSegments=64;

    // Ordering hint for a caller with an unordered multi-selection. This
    // neither takes ownership nor substitutes for validating the entire set.
    internal static int SegmentNumber(ISource part,int expectedCount,CancellationToken cancel)
        =>UdifMap.ReadSegmentFooter(part,expectedCount,stackalloc byte[512],cancel);

    // Only a successful return transfers ownership of the supplied open files.
    // The list is explicit and ordered. No paths are inferred from the image.
    internal static UdifSource OpenSegments(IReadOnlyList<ISource> parts,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        int count=parts.Count;
        Need(count is >=2 and <=MaxSegments,$"分段 DMG 需要 2 至 {MaxSegments} 个文件。");
        var files=new ISource[count];
        var seen=new HashSet<ISource>(ReferenceEqualityComparer.Instance);
        for(int i=0;i<count;i++)
        {
            files[i]=parts[i];
            Need(files[i]!=null && seen.Add(files[i]),"分段 DMG 的文件缺失或重复。");
            if(files[i] is IBufferedSource item)item.BeginPass(true,cancel);
        }
        UdifMap map;
        try{map=UdifMap.ParseSegments(files,cancel);}
        catch(OverflowException){throw new InvalidDataException("分段 DMG 的大小、偏移或数量超出支持范围。");}
        var result=new UdifSource(files,map);
        result.VerifyLayout(cancel,true);
        cancel.ThrowIfCancellationRequested();
        return result;
    }

    // Extent offsets in a split image address just the contiguous data forks.
    // A single compressed member can cross several XML/trailer pairs.
    void ReadData(long offset,Span<byte> destination)
    {
        if(files.Length==1){files[0].Read(offset,destination);return;}
        int lo=0,hi=files.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(map.Members[mid].Start<=offset)lo=mid+1;else hi=mid;
        }
        for(int index=lo-1;!destination.IsEmpty;index++)
        {
            if((uint)index>=(uint)files.Length)throw new IOException("分段 DMG 数据位置越界。");
            var member=map.Members[index];
            long inside=offset-member.Start;
            int n=(int)Math.Min(destination.Length,member.DataLength-inside);
            if(n<=0 || inside<0)throw new IOException("分段 DMG 数据分支不连续。");
            files[index].Read(inside,destination[..n]);
            offset+=n;
            destination=destination[n..];
        }
    }
}

internal sealed partial record UdifMap
{
    internal static int ReadSegmentFooter(ISource part,int expectedCount,Span<byte> footer,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(expectedCount is >=2 and <=UdifSource.MaxSegments && part.Length>512,
            "分段 DMG 的文件数或长度无效。");
        part.Read(part.Length-512,footer);
        cancel.ThrowIfCancellationRequested();
        Need(footer[..4].SequenceEqual("koly"u8) && U(footer,4)==4 && U(footer,8)==512,
            "未找到支持的 DMG 分段文件尾。");
        uint number=U(footer,56);
        Need(U(footer,60)==expectedCount && number>0 && number<=expectedCount,
            "DMG 的序号或总段数不符。请提供完整的分段。");
        return (int)number;
    }

    // hdiutil segment layout: version 4, flat data at zero, XML immediately
    // before each footer. The first segment alone carries the disk-wide map.
    internal static UdifMap ParseSegments(ISource[] files,CancellationToken cancel)
    {
        var members=new UdifMember[files.Length];
        long stored=0,total=0,size=0;
        uint master=0;
        for(int i=0;i<files.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            long length=files[i].Length;
            var footer=new byte[512];
            int number=ReadSegmentFooter(files[i],files.Length,footer,cancel);
            ReadOnlySpan<byte> t=footer;
            Need(U(t,12)==1 && U(t,488)==1,$"DMG 第 {i+1} 段的布局不受支持。");
            Need(number==i+1 && L(t,16)==stored,
                $"DMG 第 {i+1} 段的序号或累计数据位置不符。请按顺序提供完整的分段。");
            Need(L(t,24)==0 && L(t,40)==0 && L(t,48)==0 &&
                !t[232..352].ContainsAnyExcept((byte)0) && !t[500..].ContainsAnyExcept((byte)0),
                $"DMG 第 {i+1} 段的分支偏移、资源或保留字段不受支持。");
            long data=L(t,32),xml=L(t,216),n=L(t,224);
            Need(data>0 && xml==data && n>0 && n<=(i==0?UdifPlist.MaxLength:65536) && xml==length-512-n,
                $"DMG 第 {i+1} 段的数据或属性表位置无效。");
            long logical=Address(t,492);
            uint crc=SegmentCrc(t,80),common=SegmentCrc(t,352);
            if(i==0)
            {
                Need(logical>0 && t[64..80].ContainsAnyExcept((byte)0),"分段 DMG 缺少扇区或分组标识。");
                size=logical;
                master=common;
            }
            else Need(logical==size && common==master && t[64..80].SequenceEqual(members[0].Footer.AsSpan(64,16)),
                $"DMG 第 {i+1} 段的扇区数、主校验值或分组标识不一致。");
            members[i]=new(length,footer,stored,0,data,xml,(int)n,[],crc);
            stored=checked(stored+data);
            total=checked(total+length);
        }
        var parser=new TableReader(0,stored,size,cancel,segmented:true);
        for(int i=0;i<files.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var member=members[i];
            var xml=ReadMetadata(files[i],member.XmlOffset,member.XmlLength,cancel);
            UdifPlist.VisitSegment(xml,i==0?parser.Parse:null,cancel);
            members[i]=member with{XmlDigest=SHA256.HashData(xml)};
        }
        var info=parser.Finish(total,master) with
        {
            Format="分段 DMG · UDIF",HasStoredCrc=true,SegmentCount=files.Length,
            SegmentId=Convert.ToHexStringLower(members[0].Footer.AsSpan(64,16))
        };
        return new(info,members,parser.Entries.ToArray(),parser.Groups.ToArray());
    }

    static uint SegmentCrc(ReadOnlySpan<byte> data,int at)
    {
        if(Crc(data,at) is not uint crc || data.Slice(at+12,124).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("分段 DMG 的 CRC32 缺失或保留字段无效。");
        return crc;
    }
}
