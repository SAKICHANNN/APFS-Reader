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
        readonly SortedSet<int> allocated=[],removed=[];
        readonly SortedDictionary<int,byte[]> payload=[];
        readonly List<ImageTreeRecord> rows;
        readonly Dictionary<int,ImageTreeRecord> refs;
        readonly CancellationToken cancel;
        int cursor;
        internal int[] PayloadPages=>[..payload.Keys];
        internal int[] RetiredData=>[..removed];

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
            var volume=source.Page((int)source.Volume.Block);
            Need(xid<ulong.MaxValue && stamp>0 && stamp>=volume.U64(256) && stamp>=volume.U64(64) &&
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
            source.Catalog.LongestKey,source.Catalog.LongestValue,names:source.Names);
        internal ImageTree PlanReferences()=>ImageTree.Plan(ImageTreeKind.ExtentRef,refs.Values,
            source.References.LongestKey,source.References.LongestValue);

        int TakePage()
        {
            cancel.ThrowIfCancellationRequested();
            while(cursor<source.BlockCount && !source.Available(cursor))cursor++;
            Need(cursor<source.BlockCount && allocated.Add(cursor),"no safe copy-on-write space");
            return cursor++;
        }

        // Keep the Mac's original name bytes. Strip or add only the data
        // stream field on the transition between empty and nonempty.
        static (byte[] Name,byte[] Stream) Split(ReadOnlySpan<byte> inode)
        {
            Need(inode.Length>=100 && inode.U16(92) is 1 or 2 &&
                inode[96]==4 && inode[97]==2,"unsupported inode fields");
            bool data=inode.U16(92)==2;
            int start=data?104:100,n=inode.U16(98),padded=(n+7)&~7,used=padded+(data?40:0);
            Need(n>1 && inode.Length==start+used && inode.U16(94)==used &&
                inode[start+n-1]==0 && !inode.Slice(start,n-1).Contains((byte)0) &&
                (!data || inode[100]==8 && inode[101]==32 && inode.U16(102)==40),"inode field sizes");
            return (inode.Slice(start,n).ToArray(),data?inode[^40..].ToArray():[]);
        }

        static byte[] Pack(ReadOnlySpan<byte> body,ReadOnlySpan<byte> name,ReadOnlySpan<byte> stream)
        {
            int start=stream.IsEmpty?100:104,padded=(name.Length+7)&~7;
            var inode=new byte[start+padded+stream.Length];
            body[..92].CopyTo(inode);
            W16(inode,92,stream.IsEmpty?1:2);W16(inode,94,padded+stream.Length);
            inode[96]=4;inode[97]=2;W16(inode,98,name.Length);
            name.CopyTo(inode.AsSpan(start));
            if(!stream.IsEmpty)
            {
                inode[100]=8;inode[101]=32;W16(inode,102,40);
                stream.CopyTo(inode.AsSpan(start+padded));
            }
            return inode;
        }

        // Only visible user paths. Never edit a descendant of a hidden,
        // synthetic or ambiguous directory by supplying its numeric ID.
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
                Need(p.U16(80)>>12==4 && p.U64(8)==parent && p.U32(68)==0 && name[0]!='.' &&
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

        List<int> DropExtents(ulong id,ReadOnlySpan<byte> stream)
        {
            var previous=new List<int>();
            var owned=rows.Where(r=>Id(r)==id).ToArray();
            Need(owned.All(r=>Type(r) is 3 or 5 or 6 or 8),"file has additional records");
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
            ulong logical=0;
            foreach(var extent in extents)
            {
                cancel.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> v=extent.Value;
                Need(v.Length==24 && U(extent.Key,8)==logical && v.U64(16)==0 && v.U64(0)>0 &&
                    v.U64(0)%B==0 && v.U64(0)<=(ulong)source.image.Length,"sparse or encrypted extent");
                int first=source.Address(v.U64(8)),count=(int)(v.U64(0)/B);
                Need(refs.Remove(first,out var match) && U(match.Value)==((1UL<<60)|(ulong)(uint)count) &&
                    U(match.Value,8)==id && ReadUInt32LittleEndian(match.Value.AsSpan(16))==1,
                    "extent ownership");
                for(int i=0;i<count;i++)
                {
                    Need(removed.Add(first+i),"duplicate retirement");
                    previous.Add(first+i);
                }
                logical+=v.U64(0);
            }
            Need(logical==stream.U64(8) && logical==(stream.U64(0)+B-1)/B*B,"stream extent coverage");
            rows.RemoveAll(r=>Id(r)==id && Type(r) is 6 or 8);
            return previous;
        }

        void Replace(ulong id,ReadOnlySpan<byte> bytes)
        {
            Need(id>=16 && id<nextFile &&
                bytes.Length<=source.image.Length,"invalid file or payload over budget");
            var record=Inode(id);
            ReadOnlySpan<byte> inode=record.Value;
            Need(inode.U64(8)==id && inode.U64(48)==0x8000 && inode.U32(68)==0 &&
                inode.U16(80)>>12==8 && (inode.U16(80)&0xe80)==0x80 &&
                inode.U64(84)==0 && stamp>=inode.U64(24) && stamp>=inode.U64(32),
                "protected or unsupported inode");
            var (name,stream)=Split(inode);
            Links(id,inode.U64(0),name,inode.U32(56));
            var previous=DropExtents(id,stream);
            if(bytes.IsEmpty)stream=[];
            else
            {
                if(stream.Length==0)stream=new byte[40];
                W64(stream,0,(ulong)bytes.Length);
                W64(stream,8,((ulong)bytes.Length+B-1)/B*B);
                W64(stream,24,unchecked(U(stream,24)+(ulong)bytes.Length));
                rows.Add(new(Words((6UL<<60)|id),[1,0,0,0]));
                AddData(id,bytes,previous);
            }
            var changed=Pack(inode,name,stream);
            W64(changed,24,stamp);W64(changed,32,stamp);
            W32(changed,64,unchecked(inode.U32(64)+1));
            rows[rows.IndexOf(record)]=record with {Value=changed};
        }

        void AddData(ulong id,ReadOnlySpan<byte> bytes,List<int> previous)
        {
            int start=0,width=0,logical=0;
            void Record()
            {
                int size=width*B;
                rows.Add(new(Words((8UL<<60)|id,(ulong)logical),Words((ulong)size,(ulong)start,0)));
                var owner=new byte[20];
                W64(owner,0,(1UL<<60)|(ulong)(uint)width);W64(owner,8,id);W32(owner,16,1);
                Need(refs.TryAdd(start,new(Words((2UL<<60)|(ulong)(uint)start),owner)),"new extent alias");
                logical+=size;
            }
            for(int offset=0;offset<bytes.Length;offset+=B)
            {
                cancel.ThrowIfCancellationRequested();
                int i=offset/B;
                var data=new byte[B];
                bytes.Slice(offset,Math.Min(B,bytes.Length-offset)).CopyTo(data);
                // Reuse is confined to this file at this logical offset.
                // Compare the entire zero-padded page so shrinking a file
                // cannot leave its old tail behind the new end of file.
                int page;
                if(i<previous.Count && source.Page(previous[i]).SequenceEqual(data))
                {
                    page=previous[i];
                    Need(removed.Remove(page),"retained page was not owned");
                }
                else
                {
                    page=TakePage();
                    payload.Add(page,data);
                }
                if(width==0 || page!=start+width)
                {
                    if(width>0)Record();
                    start=page;width=0;
                }
                width++;
            }
            Record();
        }
    }
}
