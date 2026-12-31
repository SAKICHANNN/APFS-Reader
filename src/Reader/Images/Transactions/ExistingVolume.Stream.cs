using Apfs.Core;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A detached transaction. A failure discards the entire plan. No
    // operation on this type accepts a filesystem path or a device handle.
    internal sealed partial class Revision
    {
        readonly ExistingVolume source;
        readonly ulong stamp,xid;
        readonly SortedSet<int> allocated=[];
        readonly List<Extent> removed=[];
        readonly record struct Payload(Slot Page,byte[]? Digest);
        readonly SortedDictionary<int,Payload> payload=[];
        int payloadLimit=PrivatePayload/B,bufferedPages;
        readonly List<ImageTreeRecord> rows;
        readonly Dictionary<int,ImageTreeRecord> refs;
        readonly CancellationToken cancel;
        int cursor;
        internal int[] PayloadPages=>[..payload.Keys];
        internal int RetiredBlocks=>removed.Sum(r=>r.Count);
        internal int[] RetiredData=>removed.OrderBy(r=>r.First).SelectMany(r=>Enumerable.Range(r.First,r.Count)).ToArray();

        static ulong U(byte[] b,int offset=0)=>ReadUInt64LittleEndian(b.AsSpan(offset));
        static void W64(Span<byte> b,int offset,ulong value)=>WriteUInt64LittleEndian(b[offset..],value);
        static void W32(Span<byte> b,int offset,uint value)=>WriteUInt32LittleEndian(b[offset..],value);
        static void W16(Span<byte> b,int offset,int value)=>WriteUInt16LittleEndian(b[offset..],checked((ushort)value));
        static int Type(ImageTreeRecord r)=>(int)(U(r.Key)>>60);
        static ulong Id(ImageTreeRecord r)=>U(r.Key)&Mask;
        static byte[] Words(params ulong[] words)
        {
            var b=new byte[8*words.Length];
            for(int i=0;i<words.Length;i++)W64(b,i*8,words[i]);
            return b;
        }

        Revision(ExistingVolume source,ulong stamp,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            this.source=source;
            this.cancel=cancel;
            this.stamp=stamp;
            xid=source.Checkpoint.Xid+1;
            Need(xid<ulong.MaxValue && stamp>0 && stamp>=source.TimeFloor() &&
                stamp<=long.MaxValue-2,"transaction version or time");
            cursor=source.ReservedPages;
            rows=[..source.Catalog.Records];
            refs=source.References.Records.ToDictionary(r=>(int)Id(r));
            nextFile=source.NextFileId;
            files=source.Volume.FileCount;folders=source.Volume.DirectoryCount;
            Need(nextFile is >=16 and <=Mask && rows.All(r=>Id(r)<nextFile) &&
                (source.prior==null || source.prior.NextFileId<=nextFile),"file id high water");
        }

        internal Revision(ExistingVolume source,ulong file,ReadOnlySpan<byte> contents,ulong stamp,
            CancellationToken cancel=default):this(source,stamp,cancel)
        {
            Replace(file,contents);
        }

        internal ImageTree PlanCatalog()=>ImageTree.Plan(ImageTreeKind.Catalog,rows,
            source.Catalog.LongestKey,source.Catalog.LongestValue,names:source.Names,
            sequentialInsert:source.Catalog.SequentialInsert);
        internal ImageTree PlanReferences()=>ImageTree.Plan(ImageTreeKind.ExtentRef,refs.Values,
            source.References.LongestKey,source.References.LongestValue,sequentialInsert:source.References.SequentialInsert);

        // Keep small patches near their old data on large copies. A
        // nonempty original page already charges its entire copy band.
        // This is only a search hint. The active and retained allocation
        // maps plus the transaction's own reservations remain authoritative.
        Dictionary<int,int>? bands;

        int TakeDataPage(int prior,ReadOnlySpan<byte> bytes)
        {
            if(prior>=0 && source.Length>512L<<20 && bytes.ContainsAnyExcept((byte)0))
            {
                const int width=CopyLayout.Unit/B;
                int first=prior/width*width,limit=Math.Min(first+width,source.BlockCount);
                bands??=[];
                int at=Math.Max(cursor,bands.GetValueOrDefault(first,first));
                while(at<limit)
                {
                    if(source.Available(at) && allocated.Add(at))
                    {
                        bands[first]=at+1;
                        return at;
                    }
                    at++;
                }
                bands[first]=limit;
            }
            return TakePage();
        }

        int TakePage()
        {
            cancel.ThrowIfCancellationRequested();
            while(cursor<source.BlockCount && (!source.Available(cursor) || allocated.Contains(cursor)))
            {
                if((cursor&0xFFFF)==0)cancel.ThrowIfCancellationRequested();
                cursor++;
            }
            Need(cursor<source.BlockCount && allocated.Add(cursor),"no safe copy-on-write space");
            return cursor++;
        }

        // Keep the Mac's original name bytes and require an exact stream
        // layout. Only ordinary files can carry the sparse byte count.
        const ulong SparseFlag=0x200;
        static ulong SparseBytes(ReadOnlySpan<byte> inode)
            =>(inode.U64(48)&SparseFlag)==0?0:inode.U64(inode.Length-8);

        static (byte[] Name,byte[] Stream) Split(ReadOnlySpan<byte> inode)
        {
            Need(inode.Length>=100 && inode.U16(92) is >=1 and <=3 &&
                inode[96]==4 && inode[97]==2,"unsupported inode fields");
            int count=inode.U16(92),start=96+4*count,n=inode.U16(98),padded=(n+7)&~7;
            bool data=count>=2,sparse=count==3;
            int used=padded+(data?40:0)+(sparse?8:0);
            Need(n>1 && inode.Length==start+used && inode.U16(94)==used &&
                inode[start+n-1]==0 && !inode.Slice(start,n-1).Contains((byte)0) &&
                (!data || inode[100]==8 && inode[101]==32 && inode.U16(102)==40),"inode field sizes");
            Need(sparse==((inode.U64(48)&SparseFlag)!=0),"sparse field and flag");
            if(sparse)
            {
                ulong holes=SparseBytes(inode);
                Need(inode.U16(80)>>12==8 && inode[104]==13 && inode[105]==0x28 &&
                    inode.U16(106)==8 && holes>0 && holes%B==0 && holes<=inode.U64(start+padded+8),
                    "unsupported sparse field");
            }
            return (inode.Slice(start,n).ToArray(),data?inode.Slice(start+padded,40).ToArray():[]);
        }

        static byte[] Pack(ReadOnlySpan<byte> body,ReadOnlySpan<byte> name,ReadOnlySpan<byte> stream,
            ulong holes=0)
        {
            Need(holes==0 || stream.Length==40 && holes%B==0 && holes<=stream.U64(8),"new sparse byte count");
            int count=stream.IsEmpty?1:holes==0?2:3,start=96+4*count,padded=(name.Length+7)&~7;
            var inode=new byte[start+padded+stream.Length+(holes==0?0:8)];
            body[..92].CopyTo(inode);
            W64(inode,48,holes==0?body.U64(48)&~SparseFlag:body.U64(48)|SparseFlag);
            W16(inode,92,count);W16(inode,94,inode.Length-start);
            inode[96]=4;inode[97]=2;W16(inode,98,name.Length);
            name.CopyTo(inode.AsSpan(start));
            if(!stream.IsEmpty)
            {
                inode[100]=8;inode[101]=32;W16(inode,102,40);
                stream.CopyTo(inode.AsSpan(start+padded));
            }
            if(holes!=0)
            {
                inode[104]=13;inode[105]=0x28;W16(inode,106,8);
                W64(inode,inode.Length-8,holes);
            }
            return inode;
        }

        // Only the Finder visibility hint is editable. Refuse every
        // other BSD flag, including one combined with this hint.
        static bool EditableFlags(ReadOnlySpan<byte> inode)
            =>inode.U32(68) is 0 or InodeInfo.HiddenFlag;

        // Never edit descendants of dot-prefixed, flagged, synthetic
        // or ambiguous directories by supplying a numeric ID.
        void Directory(ulong parent,ulong forbidden=0)
        {
            var visited=new HashSet<ulong>();
            while(parent!=2)
            {
                Need(parent>=16 && parent!=forbidden && visited.Add(parent) && visited.Count<=256,"reserved or cyclic directory");
                var entry=rows.SingleOrDefault(r=>Type(r)==3 && Id(r)==parent);
                Need(entry is {Value.Length:>=100} && entry.Key.Length==8,"missing directory");
                ReadOnlySpan<byte> p=entry!.Value;
                var (name,stream)=Split(p);
                Need(p.U16(80)>>12==4 && p.U64(8)==parent && EditableFlags(p) && name[0]!='.' &&
                    stream.Length==0,"protected directory");
                CheckEntry(parent,p.U64(0),name,true);
                parent=p.U64(0);
            }
        }

        void Links(ulong id,ulong parent,byte[] name,uint count)
        {
            var names=rows.Where(r=>Type(r)==9 && r.Value.Length>=8 && U(r.Value)==id).ToArray();
            var siblings=rows.Where(r=>Type(r)==5 && Id(r)==id).ToDictionary(r=>U(r.Key,8));
            var maps=rows.Where(r=>Type(r)==12 && r.Value.Length==8 && U(r.Value)==id).ToDictionary(Id);
            Need(names.Length==count && count>0 && siblings.Count==(count==1?0:count) && maps.Count==siblings.Count &&
                names.Any(r=>Id(r)==parent && r.Key.AsSpan(12).SequenceEqual(name)),"file links");
            foreach(var row in names)
            {
                Directory(Id(row));
                ReadOnlySpan<byte> v=row.Value;
                Need(row.Key[12]!='.' && v.Length==(count==1?18:34) && v.U16(16)==8,"unsupported link");
                if(count==1)continue;
                ulong sibling=v.U64(26);
                Need(v.U16(18)==1 && v.U16(20)==8 && v[22]==1 && v[23]==2 && v.U16(24)==8 &&
                    maps.Remove(sibling),"sibling map");
                Need(siblings.Remove(sibling,out var match) && match.Value.Length>=10 &&
                    U(match.Value)==Id(row) && ReadUInt16LittleEndian(match.Value.AsSpan(8))==row.Key.Length-12 &&
                    match.Value.AsSpan(10).SequenceEqual(row.Key.AsSpan(12)),"sibling name or parent");
            }
        }

        List<Extent> DetachExtents(ulong id,ReadOnlySpan<byte> stream)
        {
            var previous=new List<Extent>();
            var owned=rows.Where(r=>Id(r)==id).ToArray();
            Need(owned.All(r=>Type(r) is 3 or 5 or 6 or 8 || KeepAttribute(r)),"file has additional records");
            var link=owned.SingleOrDefault(r=>Type(r)==6);
            var extents=owned.Where(r=>Type(r)==8).ToArray();
            if(stream.IsEmpty)
            {
                Need(link==null && extents.Length==0,"empty file has extents");
                return previous;
            }
            Need(link is {Value.Length:4} && ReadUInt32LittleEndian(link.Value)==1 &&
                stream.U64(16)==0 && stream.U64(0)>0 && stream.U64(0)<=(ulong)source.image.Length,
                "unsupported or shared stream");
            ulong logical=0,holes=0;
            foreach(var extent in extents)
            {
                cancel.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> v=extent.Value;
                Need(v.Length==24 && U(extent.Key,8)==logical && v.U64(16)==0 && v.U64(0)>0 &&
                    v.U64(0)%B==0 && v.U64(0)<=(ulong)source.image.Length-logical,"invalid or encrypted extent");
                int count=(int)(v.U64(0)/B);
                if(v.U64(8)==0)
                {
                    holes+=v.U64(0);
                    AppendLogical(previous,0,count);
                }
                else
                {
                    AppendRun(previous,source.Address(v.U64(8)),count);
                }
                logical+=v.U64(0);
            }
            Need(logical==stream.U64(8) && logical==(stream.U64(0)+B-1)/B*B &&
                holes==SparseBytes(Inode(id).Value),"stream extent coverage");
            DetachOwners(id,previous);
            rows.RemoveAll(r=>Id(r)==id && Type(r) is 6 or 8);
            return previous;
        }

        // The catalog and physical tree can divide the same pages at
        // different boundaries. Walk only this stream's real pages in
        // physical order. A reference may cross a file-extent boundary,
        // but never a gap, a neighbor or the end of this stream.
        void DetachOwners(ulong id,List<Extent> logical)
        {
            int fileEnd=0,ownerEnd=0;
            foreach(var range in logical.Where(r=>r.First!=0).OrderBy(r=>r.First))
            {
                cancel.ThrowIfCancellationRequested();
                Need(range.First>=fileEnd && range.Count<=source.BlockCount-range.First,"physical coverage");
                if(range.First!=fileEnd)
                {
                    Need(ownerEnd==fileEnd,"physical reference crosses a gap");
                    ownerEnd=range.First;
                }
                fileEnd=range.First+range.Count;
                while(ownerEnd<fileEnd)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(refs.Remove(ownerEnd,out var match) && U(match.Value,8)==id &&
                        ReadUInt32LittleEndian(match.Value.AsSpan(16))==1,"extent ownership");
                    ulong packed=U(match!.Value),blocks=packed&Mask;
                    Need(packed>>60==1 && blocks>0 && blocks<=(ulong)(source.BlockCount-ownerEnd),
                        "physical reference length");
                    ownerEnd+=(int)blocks;
                }
            }
            Need(ownerEnd==fileEnd,"physical reference exceeds the stream");
        }

        // A bounded, in-file overwrite. Resizing is a distinct operation.
        internal static Revision Patch(ExistingVolume source,ulong file,long offset,ReadOnlySpan<byte> bytes,
            ulong stamp,CancellationToken cancel=default)
        {
            var edit=new Revision(source,stamp,cancel);
            edit.Replace(file,bytes,offset);
            return edit;
        }

        (ImageTreeRecord Record,byte[] Name,byte[] Stream) Writable(ulong id)
        {
            Need(id>=16 && id<nextFile,"invalid file");
            var record=Inode(id);
            ReadOnlySpan<byte> inode=record.Value;
            Need(inode.U64(8)==id && (inode.U64(48)&~SparseFlag)==0x8000 && EditableFlags(inode) &&
                inode.U16(80)>>12==8 && EditableMode(id,inode.U16(80)) &&
                inode.U64(84)==0 && stamp>=inode.U64(24) && stamp>=inode.U64(32),
                "protected or unsupported inode");
            var (name,stream)=Split(inode);
            Links(id,inode.U64(0),name,inode.U32(56));
            Need(rows.All(r=>Id(r)!=id || Type(r) is 3 or 5 or 6 or 8 || KeepAttribute(r)),"file has additional records");
            return (record,name,stream);
        }

        void TouchFile(ulong id)
        {
            var (record,_,_)=Writable(id);
            var value=record.Value.ToArray();
            W32(value,64,unchecked(ReadUInt32LittleEndian(value.AsSpan(64))+1));
            rows[rows.IndexOf(record)]=record with {Value=value};
        }

        void Replace(ulong id,ReadOnlySpan<byte> bytes,long? patch=null,JournalEdit? journal=null)
        {
            Need(bytes.Length<=source.Length,"payload over budget");
            var (record,name,stream)=Writable(id);
            ReadOnlySpan<byte> inode=record.Value;
            var previous=DetachExtents(id,stream);
            long length=bytes.Length;
            if(patch is long offset)
            {
                length=stream.Length==0?0:(long)U(stream);
                Need(offset>=0 && bytes.Length>0 && offset<=length-bytes.Length,"overwrite outside file");
            }
            var output=new Rewrite(this,id,previous);
            ulong written=(ulong)bytes.Length;
            if(journal==null)output.Write(bytes,length,patch);
            else
            {
                length=journal.After.Length;
                Need(patch==null && bytes.IsEmpty && length>=0 && length<=source.Length &&
                    (ulong)(journal.Before?.Length??0)==(stream.Length==0?0:U(stream)),"journal file binding");
                ChargeStream(previous,journal.Before,journal.After);
                written=output.WriteJournal(journal);
            }
            output.Finish(length);
            if(length==0)stream=[];
            else
            {
                if(stream.Length==0)stream=new byte[40];
                W64(stream,0,(ulong)length);
                W64(stream,8,((ulong)length+B-1)/B*B);
                W64(stream,24,unchecked(U(stream,24)+written));
                rows.Add(new(Words((6UL<<60)|id),[1,0,0,0]));
            }
            var changed=Pack(inode,name,stream,output.HoleBytes);
            W64(changed,24,stamp);W64(changed,32,stamp);
            W32(changed,64,unchecked(inode.U32(64)+1));
            rows[rows.IndexOf(record)]=record with {Value=changed};
        }
    }
}
