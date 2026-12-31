namespace Apfs.Reader.Images;

internal sealed partial class ImageTree
{
    // Supply precisely the selected tree's reachable pages, keyed by OID.
    // An OMAP resolver must verify mapping XIDs before selecting these bytes.
    // PageCount on the result is the compact rebuild cost, not pages.Count.
    internal static ImageTree Decode(ImageTreeKind kind,ulong rootOid,ulong maxXid,
        IReadOnlyDictionary<ulong,byte[]> pages,bool standalone=false,CatalogNames names=CatalogNames.Current,
        bool allowPlainInsert=false)
        =>Load(kind,rootOid,maxXid,pages.GetValueOrDefault,pages.Count,pages.Count,standalone,names,allowPlainInsert);

    // Physical child IDs are page numbers. Resolve a branch only after
    // validating its parent, subject to a hard limit independent of the
    // root's claimed node count. Virtual catalogs still need a verified OMAP.
    internal static ImageTree Physical(ImageTreeKind kind,ulong rootOid,ulong maxXid,
        Func<ulong,byte[]> read,int limit,bool allowPlainInsert=false)
    {
        Need(kind is ImageTreeKind.ObjectMap or ImageTreeKind.ExtentRef && limit is >0 and <=32768,
            "physical tree type or bound");
        return Load(kind,rootOid,maxXid,read,limit,null,false,CatalogNames.Current,allowPlainInsert);
    }

    static ImageTree Load(ImageTreeKind kind,ulong rootOid,ulong maxXid,Func<ulong,byte[]?> read,
        int limit,int? supplied,bool standalone,CatalogNames names,bool allowPlainInsert)
    {
        var format=new ImageTree(kind,names);
        var seen=new HashSet<ulong>();
        var rows=new List<ImageTreeRecord>();
        uint longestKey=0,longestValue=0;
        ulong keys=0,nodes=0;
        bool sequential=true;

        void Walk(ulong oid,int? expectedLevel,ulong upper,byte[]? separator)
        {
            bool root=expectedLevel==null;
            if(!format.ValidId(oid) || seen.Count>=limit || !root && (ulong)seen.Count>=nodes || !seen.Add(oid) ||
                read(oid) is not {Length:Size} candidate)
                throw new InvalidDataException("Missing, repeated or invalid APFS lab node.");
            var b=candidate.ToArray();
            ulong xid=U64(b,16);
            Need(U64(b,0)==Checksum(b) && U64(b,8)==oid && xid>0 && xid<=upper,"identity or checksum");
            Need(U32(b,24)==(format.Storage|(root?2u:3u)) && U32(b,28)==format.Subtype,"object type");
            int level=U16(b,34);
            bool leaf=level==0;
            Need(level<MaxLevels && (root || level==expectedLevel),"level");
            int flags=(root?1:0)|(leaf?2:0)|(format.Fixed?4:0);
            Need((U16(b,32)&~0x8000)==flags,"node flags");
            if(root)
            {
                const int end=Size-Footer;
                uint width=format.Fixed?16u:0;
                uint treeFlags=U32(b,end);
                sequential=(treeFlags&SequentialFlag)!=0;
                Need((treeFlags==format.TreeFlags || allowPlainInsert &&
                    treeFlags==(format.TreeFlags&~SequentialFlag)) && U32(b,end+4)==Size &&
                    U32(b,end+8)==width && U32(b,end+12)==width,"tree flags or widths");
                longestKey=U32(b,end+16);
                longestValue=U32(b,end+20);
                keys=U64(b,end+24);
                nodes=U64(b,end+32);
                Need(nodes>0 && nodes<=(ulong)limit && (supplied==null || nodes==(ulong)supplied),"node count");
            }
            var entries=format.ReadNode(b,leaf,root);
            if(separator!=null)Need(entries[0].Key.AsSpan().SequenceEqual(separator),"child separator");
            if(leaf)rows.AddRange(entries);
            else foreach(var entry in entries)
            {
                // Physical child pages must not postdate their parent.
                // Virtual children are independently versioned via the OMAP.
                Walk(U64(entry.Value,0),level-1,kind==ImageTreeKind.Catalog?maxXid:xid,entry.Key);
            }
        }

        Walk(rootOid,null,maxXid,null);
        Need((ulong)seen.Count==nodes && (ulong)rows.Count==keys,"unreachable pages or leaf count");
        return new ImageTree(kind,rows.ToArray(),longestKey,longestValue,false,standalone,names)
            {SequentialInsert=sequential};
    }

    ImageTreeRecord[] ReadNode(ReadOnlySpan<byte> b,bool leaf,bool root)
    {
        int end=root?Size-Footer:Size;
        int table=Header+U16(b,40),capacity=U16(b,42),stride=Fixed?4:8;
        int keyBase=table+capacity,free=keyBase+U16(b,44),values=free+U16(b,46);
        uint count=U32(b,36);
        Need(table==Header && capacity%stride==0 && count<=capacity/stride && values<=end &&
            (count>0 || root && leaf),"node geometry");
        Span<byte> occupied=stackalloc byte[Size];
        occupied.Clear();
        var rows=new ImageTreeRecord[count];
        for(int i=0;i<rows.Length;i++)
        {
            int p=table+i*stride;
            int k=keyBase+U16(b,p),kl=Fixed?16:U16(b,p+2);
            int v=end-U16(b,p+(Fixed?2:4)),vl=Fixed?(leaf?16:8):U16(b,p+6);
            Need(kl>=8 && k+kl<=free && v>=values && v+vl<=end &&
                (leaf?vl>0:vl==8),"record bounds");
            Need(!Fixed || ((k|v)&7)==0,"fixed record alignment");
            Mark(occupied,k,kl);
            Mark(occupied,v,vl);
            var key=b.Slice(k,kl).ToArray();
            if(!leaf)ValidateKey(key);
            rows[i]=new ImageTreeRecord(key,b.Slice(v,vl).ToArray());
        }
        CheckFree(b,occupied,keyBase,free,true);
        CheckFree(b,occupied,values,end,false);
        return rows;
    }

    static void Mark(Span<byte> occupied,int start,int size)
    {
        var segment=occupied.Slice(start,size);
        Need(!segment.ContainsAnyExcept((byte)0),"overlapping records or free-list cycle");
        segment.Fill(1);
    }

    static void CheckFree(ReadOnlySpan<byte> b,Span<byte> occupied,int start,int end,bool key)
    {
        int field=key?48:52;
        int offset=U16(b,field),unused=U16(b,field+2);
        while(offset!=Invalid)
        {
            int pos=key?start+offset:end-offset;
            Need(pos>=start && pos+4<=end,"free fragment address");
            int length=U16(b,pos+2);
            Need(length>=4 && length<=unused && pos+length<=end,"free fragment length");
            Mark(occupied,pos,length);
            unused-=length;
            offset=U16(b,pos);
        }

        // Holes shorter than nloc_t cannot be linked. The public sample
        // has such a two-byte key fragment in the hardlink leaf.
        int gap=0;
        for(int p=start;p<end;p++)
        {
            if(occupied[p]!=0){gap=0;continue;}
            gap++;
            unused--;
            Need(gap<4,"unlinked free fragment");
        }
        Need(unused==0,"free-space total");
    }
}
