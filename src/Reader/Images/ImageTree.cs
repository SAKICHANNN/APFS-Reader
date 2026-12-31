using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Reader.Images;

internal enum ImageTreeKind { Catalog, ObjectMap, ExtentRef }
internal enum CatalogNames { Current, Unicode9, Unicode9Folded }
internal sealed record ImageTreeRecord(byte[] Key,byte[] Value);

// A bulk rebuild, never an in-place edit. Apple File System Reference
// (2020-06-22), pp. 71, 79 and 122–133. Only the 4 KiB unsealed layouts
// of these new images. The transaction layer owns all allocation,
// cross-tree references, object-map generations and checkpoint publication.
internal sealed partial class ImageTree
{
    const int Size=4096, Header=56, Footer=40, MaxLevels=24;
    // Apple pp. 133–134: even a non-leaf root must fit four entries.
    const int MaxKey=(Size-Header-Footer-8*8)/4-8;
    const int Invalid=ushort.MaxValue;
    const ulong Mask=(1UL<<60)-1;
    static readonly UTF8Encoding Utf8=new(false,true);

    readonly ImageTreeKind kind;
    readonly CatalogNames names;
    readonly ImageTreeRecord[] records;
    readonly List<Page[]> levels=[];
    sealed record Page(int Start,ImageTreeRecord[] Rows);
    bool Fixed=>kind==ImageTreeKind.ObjectMap;
    uint Subtype=>kind switch {ImageTreeKind.Catalog=>14,ImageTreeKind.ObjectMap=>11,_=>15};
    // Apple File System Reference, p. 130. Sequential insertion is a
    // per-tree hint. It does not change key widths, alignment or storage.
    const uint SequentialFlag=2;
    internal bool SequentialInsert {get;private init;}=true;
    uint TreeFlags=>(kind switch {ImageTreeKind.Catalog=>0x40u,ImageTreeKind.ObjectMap=>0x10u,_=>0x50u}) |
        (SequentialInsert?SequentialFlag:0u);
    uint Storage=>kind==ImageTreeKind.Catalog?0:0x40000000u;

    // Detached copies are editable by a caller. Re-plan after editing.
    internal ImageTreeRecord[] Records=>records.Select(Copy).ToArray();
    internal uint LongestKey {get;}
    internal uint LongestValue {get;}
    internal int PageCount=>levels.Sum(level=>level.Length);

    internal static ImageTree Plan(ImageTreeKind kind,IEnumerable<ImageTreeRecord> records,
        uint longestKey=0,uint longestValue=0,bool standalone=false,CatalogNames names=CatalogNames.Current,
        bool sequentialInsert=true)
        =>new(kind,records.Select(Copy).ToArray(),longestKey,longestValue,true,standalone,names)
            {SequentialInsert=sequentialInsert};

    ImageTree(ImageTreeKind kind,CatalogNames names)
    {
        Need(Enum.IsDefined(kind) && Enum.IsDefined(names) &&
            (kind==ImageTreeKind.Catalog || names==CatalogNames.Current),"tree kind or name policy");
        this.names=names;
        this.kind=kind;
        records=[];
    }

    ImageTree(ImageTreeKind kind,ImageTreeRecord[] rows,uint longestKey,uint longestValue,bool sort,
        bool standalone,CatalogNames names):this(kind,names)
    {
        Need(!standalone || kind==ImageTreeKind.Catalog && names==CatalogNames.Current,"standalone directory policy");
        records=rows;
        Need(longestKey<=MaxKey && longestValue<=Size,"high water marks");
        foreach(var row in rows)
        {
            ValidateKey(row.Key);
            Need(row.Value.Length>0 && row.Value.Length<=Size &&
                (!Fixed || row.Value.Length==16) &&
                (kind!=ImageTreeKind.ExtentRef || row.Value.Length==20),"leaf value size");
            LongestKey=Math.Max(LongestKey,(uint)row.Key.Length);
            LongestValue=Math.Max(LongestValue,(uint)row.Value.Length);
        }
        if(sort)Array.Sort(rows,(a,b)=>Compare(a.Key,b.Key));
        for(int i=1;i<rows.Length;i++)
        {
            var a=rows[i-1].Key;
            var b=rows[i].Key;
            Need(Compare(a,b)<0,"duplicate or unordered key");
            if(kind==ImageTreeKind.Catalog && U64(a,0)>>60==9 && U64(a,0)==U64(b,0) &&
                U32(a,8)>>10==U32(b,8)>>10)
            {
                // Only standalone images opt in. All members of a tied
                // bucket must already be NFC. Never normalize during sorting:
                // equivalence classes may be interleaved in UTF-8 byte order.
                Need(standalone && Canonical(a) && Canonical(b),"ambiguous directory names");
            }
        }
        if(!sort)Need(longestKey>=LongestKey && longestValue>=LongestValue,"short footer maxima");
        LongestKey=Math.Max(longestKey,LongestKey);
        LongestValue=Math.Max(longestValue,LongestValue);
        MakeLevels(rows);
    }

    static ImageTreeRecord Copy(ImageTreeRecord row)
    {
        if(row is not {Key.Length:>=8 and <=Size,Value.Length:>0 and <=Size})
            throw new InvalidDataException("Invalid lab tree record.");
        return new(row.Key.ToArray(),row.Value.ToArray());
    }

    // Preserve spelling and the length of the stored UTF-8 name. The
    // terminating NUL counts toward length but not the CRC input. Use the
    // selected comparison form for the UTF-32LE hash only.
    internal static byte[] DirectoryKey(ulong parent,string name,CatalogNames policy=CatalogNames.Current)
    {
        Need(parent is >0 and <=Mask && name.Length is >0 and <=1022 &&
             name is not "." and not ".." && !name.AsSpan().ContainsAny('\0','/'),"directory name");
        byte[] bytes;
        try{bytes=Utf8.GetBytes(name);}
        catch(EncoderFallbackException e){throw new InvalidDataException("Invalid Unicode name.",e);}
        Need(bytes.Length+13<=MaxKey,"directory name length");
        var key=new byte[12+bytes.Length+1];
        Put64(key,0,(9UL<<60)|parent);
        string normalized=policy switch
        {
            CatalogNames.Current=>name.Normalize(NormalizationForm.FormD),
            CatalogNames.Unicode9=>Unicode9Name.CompareForm(name,false),
            CatalogNames.Unicode9Folded=>Unicode9Name.CompareForm(name,true),
            _=>throw new InvalidDataException("Unknown APFS filename policy.")
        };
        Put32(key,8,NameHash(normalized)|(uint)(bytes.Length+1));
        bytes.CopyTo(key,12);
        return key;
    }

    static uint NameHash(string name)
    {
        uint crc=uint.MaxValue;
        foreach(var scalar in name.EnumerateRunes())
        {
            crc^=(uint)scalar.Value;
            for(int bit=0;bit<32;bit++)crc=(crc>>1)^((crc&1)!=0?0x82f63b78u:0u);
        }
        return crc<<10;
    }

    void ValidateKey(ReadOnlySpan<byte> k)
    {
        Need(k.Length is >=8 and <=MaxKey,"key size");
        ulong tag=U64(k,0);
        if(Fixed)
        {
            Need(k.Length==16 && tag!=0 && U64(k,8)!=0,"object map key");
            return;
        }
        int type=(int)(tag>>60);
        Need((tag&Mask)!=0,"zero object ID");
        if(kind==ImageTreeKind.ExtentRef)
        {
            Need(type==2 && k.Length==8,"extent reference key");
            return;
        }
        switch(type)
        {
            case 3 or 6 or 7 or 10 or 12:
                Need(k.Length==8,"catalog key width");
                break;
            case 5 or 8:
                Need(k.Length==16,"numeric secondary key");
                break;
            case 4 or 9:
                int start=type==4?10:12;
                Need(k.Length>=start+2 && k[^1]==0 && !k[start..^1].Contains((byte)0),"name terminator");
                var name=k[start..^1];
                if(type==4)Need(U16(k,8)==name.Length+1,"xattr name length");
                else
                {
                    try
                    {
                        Need(k.SequenceEqual(DirectoryKey(tag&Mask,Utf8.GetString(name),names)),"directory hash");
                    }
                    catch(DecoderFallbackException e){throw new InvalidDataException("Invalid UTF-8.",e);}
                }
                break;
            default:
                // Preserve opaque records. Two with the same leading tag
                // cannot be ordered without a secondary comparator.
                Need(type!=0,"unsupported key");
                break;
        }
    }

    static bool Canonical(ReadOnlySpan<byte> key)=>Utf8.GetString(key[12..^1]).IsNormalized();

    // Directory keys in a single parent. The length includes the NUL and
    // is not a sort key. Compare stored UTF-8 bytes only after the hash.
    internal static int DirectoryOrder(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)
    {
        int order=(U32(a,8)>>10).CompareTo(U32(b,8)>>10);
        return order!=0?order:a[12..].SequenceCompareTo(b[12..]);
    }

    int Compare(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)
    {
        ulong left=U64(a,0),right=U64(b,0);
        if(Fixed)return left!=right?left.CompareTo(right):U64(a,8).CompareTo(U64(b,8));
        int order=(left&Mask).CompareTo(right&Mask);
        if(order!=0)return order;
        if(left!=right)return left.CompareTo(right);
        return (left>>60) switch
        {
            4=>a[10..].SequenceCompareTo(b[10..]),
            5 or 8=>U64(a,8).CompareTo(U64(b,8)),
            9=>DirectoryOrder(a,b),
            _=>0
        };
    }

    // Reserve 8 more slots at a time for variable records, as in the
    // fixture. Fixed OMAP nodes reserve their full usable table up front.
    // Even an empty leaf needs a real table before the key area.
    int Table(int count,bool leaf)=>Fixed?(leaf?448:576):Math.Max(1,(count+7)/8)*64;

    void MakeLevels(ImageTreeRecord[] rows)
    {
        while(true)
        {
            bool leaf=levels.Count==0;
            Need(levels.Count<MaxLevels,"tree too tall");
            long total=rows.Sum(r=>(long)r.Key.Length+r.Value.Length);
            if(total<=Size && Header+Footer+total+Table(rows.Length,leaf)<=Size)
            {
                levels.Add([new Page(0,rows)]);
                return;
            }

            var pages=new List<Page>();
            int start=0;
            while(start<rows.Length)
            {
                int count=0,bytes=0;
                while(start+count<rows.Length)
                {
                    var row=rows[start+count];
                    int next=bytes+row.Key.Length+row.Value.Length;
                    if(Header+Table(count+1,leaf)+next>Size)break;
                    bytes=next;
                    count++;
                }
                Need(count>0,"record too large");
                // If only the root footer forced a split, avoid a unary
                // root. Also avoid a trailing one-child index when possible.
                if(start==0 && count==rows.Length && count>1)count/=2;
                else if(!leaf && start+count==rows.Length-1 && count>2)count--;
                pages.Add(new Page(start,rows[start..(start+count)]));
                start+=count;
            }
            levels.Add(pages.ToArray());
            rows=pages.Select(p=>new ImageTreeRecord(p.Rows[0].Key,new byte[8])).ToArray();
        }
    }

    // IDs follow breadth-first order, left to right, starting at the root.
    // Catalog pointers are virtual OIDs. Physical trees use block numbers.
    internal Dictionary<ulong,byte[]> Encode(ulong xid,IReadOnlyList<ulong> nodeIds)
    {
        var ids=nodeIds.ToArray();
        Need(xid>0 && ids.Length==PageCount && ids.All(ValidId) && ids.Distinct().Count()==ids.Length,
            "node identity or count");
        var pages=new Dictionary<ulong,byte[]>();
        int first=0;
        for(int level=levels.Count-1;level>=0;level--)
        {
            int next=first+levels[level].Length;
            for(int i=0;i<levels[level].Length;i++)
            {
                ulong id=ids[first+i];
                var page=levels[level][i];
                bool root=level==levels.Count-1,leaf=level==0;
                var bytes=new byte[Size];
                int table=Table(page.Rows.Length,leaf),keyBase=Header+table;
                int end=root?Size-Footer:Size;
                Put64(bytes,8,id);
                Put64(bytes,16,xid);
                Put32(bytes,24,Storage|(root?2u:3u));
                Put32(bytes,28,Subtype);
                Put16(bytes,32,(root?1:0)|(leaf?2:0)|(Fixed?4:0));
                Put16(bytes,34,level);
                Put32(bytes,36,(uint)page.Rows.Length);
                Put16(bytes,42,table);
                Put16(bytes,48,Invalid);
                Put16(bytes,52,Invalid);
                int ko=0,vo=0;
                for(int j=0;j<page.Rows.Length;j++)
                {
                    var row=page.Rows[j];
                    int toc=Header+j*(Fixed?4:8);
                    vo+=row.Value.Length;
                    Put16(bytes,toc,ko);
                    Put16(bytes,toc+(Fixed?2:4),vo);
                    if(!Fixed)
                    {
                        Put16(bytes,toc+2,row.Key.Length);
                        Put16(bytes,toc+6,row.Value.Length);
                    }
                    row.Key.CopyTo(bytes,keyBase+ko);
                    ko+=row.Key.Length;
                    if(leaf)row.Value.CopyTo(bytes,end-vo);
                    else Put64(bytes,end-vo,ids[next+page.Start+j]);
                }
                Put16(bytes,44,ko);
                Put16(bytes,46,end-vo-keyBase-ko);
                if(root)
                {
                    Put32(bytes,end,TreeFlags);
                    Put32(bytes,end+4,Size);
                    Put32(bytes,end+8,Fixed?16u:0u);
                    Put32(bytes,end+12,Fixed?16u:0u);
                    Put32(bytes,end+16,LongestKey);
                    Put32(bytes,end+20,LongestValue);
                    Put64(bytes,end+24,(ulong)records.Length);
                    Put64(bytes,end+32,(ulong)ids.Length);
                }
                Put64(bytes,0,Checksum(bytes));
                pages.Add(id,bytes);
            }
            first=next;
        }
        return pages;
    }

    bool ValidId(ulong id)=>kind==ImageTreeKind.Catalog?id>=1024:id is >0 and <=long.MaxValue;
    static ushort U16(ReadOnlySpan<byte> b,int o)=>ReadUInt16LittleEndian(b[o..]);
    static uint U32(ReadOnlySpan<byte> b,int o)=>ReadUInt32LittleEndian(b[o..]);
    static ulong U64(ReadOnlySpan<byte> b,int o)=>ReadUInt64LittleEndian(b[o..]);
    static void Put16(Span<byte> b,int o,int n)=>WriteUInt16LittleEndian(b[o..],checked((ushort)n));
    static void Put32(Span<byte> b,int o,uint n)=>WriteUInt32LittleEndian(b[o..],n);
    static void Put64(Span<byte> b,int o,ulong n)=>WriteUInt64LittleEndian(b[o..],n);
    internal static ulong Checksum(ReadOnlySpan<byte> block)
    {
        Need(block.Length==Size,"checksum page size");
        ulong sum=0,weighted=0;
        for(int i=8;i<Size;i+=4)
        {
            sum+=U32(block,i);
            weighted+=sum;
        }
        const ulong m=uint.MaxValue;
        ulong lo=m-(sum+weighted)%m;
        return lo|((m-(sum+lo)%m)<<32);
    }

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("Invalid APFS lab tree: "+reason);
    }
}
