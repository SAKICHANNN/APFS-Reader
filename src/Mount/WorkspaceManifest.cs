using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Apfs.Core;

namespace Apfs.Mount;

// Strings are immutable. Derive spelling facts once, including on with
// expressions that replace the name. Do not cache parent, key, deletion,
// sibling or path validity here. They depend on the current revision.
internal sealed record WorkspaceName(ulong Key,ulong Parent,string Name,bool Folder,bool Deleted)
{
    readonly record struct Spelling(bool Valid,bool Portable,int Bytes);
    readonly Spelling spelling=Describe(Name);
    public string Name
    {
        get;
        init {field=value;spelling=Describe(value);}
    }=Name;
    internal bool Valid=>spelling.Valid;
    internal bool Portable=>spelling.Portable;
    internal int Utf8Length=>spelling.Bytes;

    static Spelling Describe(string name)
    {
        if(!WorkspaceManifest.ValidName(name))return default;
        int bytes=Encoding.UTF8.GetByteCount(name);
        if(name.Length>WindowsNames.MaxPreservedLength)return new(true,false,bytes);
        foreach(var rune in name.EnumerateRunes())
            if(rune.Value is >=0xfdd0 and <=0xfdef || (rune.Value&0xffff)>=0xfffe)
                return new(true,false,bytes);
        return new(true,name.IsNormalized(),bytes);
    }
}
internal sealed record WorkspaceContent(ulong Key,uint Attributes,ulong Creation,ulong Access,ulong Write,ulong Change,WorkspaceData? Data);

// v1：小端、定宽整数。标识 / 下一编号 / 两个计数 / 按键排序的名称和内容 / SHA-256。
// 名称是带 16 位字节长度的严格 UTF-8，不做 Unicode 归一化。摘要按原始 32 字节保存。
// 这里只核对容器，调用方仍须以当前源目录核对编号、硬链接组、继承长度与目录树。
internal sealed record WorkspaceManifest(ulong NextKey,WorkspaceName[] Names,WorkspaceContent[] Contents)
{
    internal const int Limit=16*1024*1024,WideLimit=32*1024*1024;
    internal const int Envelope=24+32,NameBytes=19,ContentBytes=45;
    const int DataBytes=20;
    internal const int BlockBytes=52;
    const ulong NewKey=1UL<<63;
    // Keep v1 and v2 byte-for-byte for all inputs that fit. Only a
    // larger local table or envelope requires v3. All three profiles
    // use the same fields and one canonical tag for a given input.
    static ReadOnlySpan<byte> Signature=>"APFSMAN1"u8;
    static ReadOnlySpan<byte> Extended=>"APFSMAN2"u8;
    static ReadOnlySpan<byte> Wide=>"APFSMAN3"u8;
    internal static bool IsWide(ReadOnlySpan<byte> body)=>body.StartsWith(Wide);
    internal static bool HasSignature(ReadOnlySpan<byte> body)=>
        body.StartsWith(Signature) || body.StartsWith(Extended) || IsWide(body);
    static readonly UTF8Encoding Utf8=new(false,true);

    // v1 的准确编码长度。删除标记仍有固定表头，文件即使为空也有数据描述。
    internal static int SizeOf(WorkspaceName name)=>NameBytes+Utf8.GetByteCount(name.Name);
    internal static int FileSize(int blocks)=>ContentBytes+DataBytes+BlockBytes*blocks;
    internal static int SizeOf(WorkspaceContent item)=>item.Data is {} data?FileSize(data.BlockCount):ContentBytes;

    internal static bool ValidName(string name)
    {
        if(string.IsNullOrEmpty(name) || name.Length>255 || name[^1] is '.' or ' ' ||
            name.AsSpan().IndexOfAny("\"*/:<>?\\|")>=0 || WindowsNames.HasDisplayControl(name) ||
            WindowsNames.Reserved(name))return false;
        for(int i=0;i<name.Length;i++)
        {
            if(!char.IsSurrogate(name[i]))continue;
            if(!char.IsSurrogatePair(name,i))return false;
            i++;
        }
        return true;
    }

    static InvalidDataException Invalid()=>new("本地工作区清单格式、编号或记录边界无效。");
    static void Header(ulong next,int names,int contents,int length)
    {
        if(next<NewKey || names<0 || contents<0 ||
            Envelope+(long)names*NameBytes+(long)contents*ContentBytes>length)throw Invalid();
    }

    // Only a local drive can need the wider envelope. Limit allocation
    // before decoding any strings. A local drive starts empty, so it has
    // exactly one name per non-root body and cannot inherit an old key.
    static void WideCounts(int names,int contents)
    {
        if(names is <1 or >BlankVolumeAdmission.StandaloneItems ||
            contents<names || contents>names+1)throw Invalid();
    }

    static void WideShape(ReadOnlySpan<WorkspaceName> names,ReadOnlySpan<WorkspaceContent> contents)
    {
        WideCounts(names.Length,contents.Length);
        if(contents.Length>names.Length && contents[0].Key!=1)throw Invalid();
        foreach(var name in names)
            if(name.Key<NewKey || name.Parent!=1 && name.Parent<NewKey || name.Deleted || !name.Portable)
                throw Invalid();
        // Pair has checked equality of all new keys. A source key
        // other than root would have to displace a required new body.
    }

    static void CheckName(WorkspaceName item,ulong previous,ulong next)
    {
        if(item.Key<=previous || item.Key>=next || item.Key==1)throw Invalid();
        if(item.Deleted)
        {
            if(item.Key>=NewKey || item.Parent!=0 || item.Name!="")throw Invalid();
        }
        else if(item.Parent==0 || item.Parent>=next || !item.Valid)throw Invalid();
    }

    static void CheckContent(WorkspaceContent item,ulong previous,ulong next,bool encoding)
    {
        if(item.Key<=previous || item.Key>=next || (item.Key==1 && item.Data!=null))throw Invalid();
        long available=item.Key>=NewKey?0:long.MaxValue;
        // 编码时逐块校验与写入合并。解码仍在接收每份页表时完整校验。
        if(encoding)item.Data?.ValidateLength(available);
        else item.Data?.Validate(available);
    }

    // 新增项不能依赖源中不存在的名称或内容。源硬链接组的最小编号可能已删除，
    // 其内容仍供其余链接共用，所以不能据此删除或拒绝整个内容记录。
    static void Pair(ReadOnlySpan<WorkspaceName> names,ReadOnlySpan<WorkspaceContent> contents)
    {
        int i=0,j=0;
        while(i<names.Length || j<contents.Length)
        {
            if(j==contents.Length || i<names.Length && names[i].Key<contents[j].Key)
            {
                if(names[i++].Key>=NewKey)throw Invalid();
            }
            else if(i==names.Length || contents[j].Key<names[i].Key)
            {
                if(contents[j++].Key>=NewKey)throw Invalid();
            }
            else if(names[i++].Folder!=(contents[j++].Data==null))throw Invalid();
        }
    }

    // 物理位置按 4096 对齐。仅在内存中借用低 12 位存储占用页数 (1..17)。
    // 只有通过 ValidateBlock 的区间才可参与比较；不同文件共享同一张区间表。
    internal static long Range(WorkspaceChunk chunk)=>chunk.Offset|WorkspaceData.LogPages(chunk.Length);

    static void CheckRanges(Span<long> ranges)
    {
        for(int i=1;i<ranges.Length;i++)
            if(ranges[i]<ranges[i-1])
            {
                ranges.Sort();
                break;
            }
        long end=0;
        foreach(long range in ranges)
        {
            long offset=range&~4095L;
            if(offset<end)throw new InvalidDataException("工作区清单中的数据块重复或重叠。");
            end=checked(offset+(range&4095L)*4096);
        }
    }

    // Retain the defensive copies. Commit encoders can return large
    // scratch arrays after sorting and checking, even if a row is invalid.
    // The pool may round up. No algorithm may see the unused tail.
    readonly ref struct RowCopy<T>(T[] input,bool reuse) where T:class
    {
        readonly T[]? rented=reuse && input.Length>=1024?ArrayPool<T>.Shared.Rent(input.Length):null;
        internal ReadOnlySpan<T> Ordered(Func<T,ulong> key)
        {
            var copy=rented==null?((T[])input.Clone()).AsSpan():rented.AsSpan(0,input.Length);
            if(rented!=null)input.AsSpan().CopyTo(copy);
            ulong last=0;
            bool sorted=true;
            for(int i=0;i<copy.Length;i++)
            {
                var row=copy[i]??throw Invalid();
                ulong id=key(row);
                // Touching the root can append it after all restored files.
                // Later creates leave that row in the middle. Move it once,
                // then keep comparing against the last non-root key. A second
                // root must still fail validation, even in an unsorted table.
                if(sorted && id==1 && last>1 && key(copy[0])!=1)
                {
                    copy[..i].CopyTo(copy[1..]);
                    copy[0]=row;
                    continue;
                }
                if(id<last)sorted=false;
                last=id;
            }
            if(!sorted)copy.Sort((a,b)=>key(a).CompareTo(key(b)));
            return copy;
        }

        public void Dispose()
        {
            if(rented==null)return;
            rented.AsSpan(0,input.Length).Clear();
            ArrayPool<T>.Shared.Return(rented);
        }
    }

    internal byte[] Encode()=>Encode(null,0,out _);

    internal byte[]? EncodeForCommit(byte[] buffer,int expected)
    {
        Encode(buffer,expected,out var digest);
        return digest;
    }

    byte[] Encode(byte[]? target,int expected,out byte[]? digest)
    {
        digest=null;
        if(Names==null || Contents==null)throw Invalid();
        Header(NextKey,Names.Length,Contents.Length,Limit);
        using var nameCopy=new RowCopy<WorkspaceName>(Names,target!=null);
        using var contentCopy=new RowCopy<WorkspaceContent>(Contents,target!=null);
        var names=nameCopy.Ordered(static x=>x.Key);
        var contents=contentCopy.Ordered(static x=>x.Key);
        long size=Envelope+names.Length*NameBytes+contents.Length*ContentBytes;
        ulong previous=0;
        foreach(var item in names)
        {
            CheckName(item,previous,NextKey);
            previous=item.Key;
            size+=item.Utf8Length;
        }
        previous=0;
        int blocks=0;
        bool extended=false,wide=false;
        foreach(var item in contents)
        {
            if(item.Data is {} data)
            {
                if(data.BlockCount>WorkspaceData.WideBlocks)throw Invalid();
                wide|=data.BlockCount>WorkspaceData.MaxBlocks;
                extended|=data.BlockCount>WorkspaceData.LegacyBlocks;
                size+=DataBytes+(long)BlockBytes*data.BlockCount;
            }
            if(size>WideLimit)throw Invalid();
            CheckContent(item,previous,NextKey,encoding:true);
            blocks+=item.Data?.BlockCount??0;
            previous=item.Key;
        }
        if(size>WideLimit)throw Invalid();
        Pair(names,contents);
        wide|=size>Limit;
        if(wide)WideShape(names,contents);
        bool reuse=target!=null;
        if(reuse && (expected!=size || target!.Length<expected))throw Invalid();
        byte[] result=target??new byte[size];
        int bodyLength=(int)size-32;
        Span<byte> body=result.AsSpan(0,bodyLength);
        (wide?Wide:extended?Extended:Signature).CopyTo(body);
        BinaryPrimitives.WriteUInt64LittleEndian(body[8..],NextKey);
        BinaryPrimitives.WriteInt32LittleEndian(body[16..],names.Length);
        BinaryPrimitives.WriteInt32LittleEndian(body[20..],contents.Length);
        var remaining=body[24..];
        foreach(var item in names)
        {
            int n=item.Utf8Length;
            var row=remaining[..(NameBytes+n)];
            BinaryPrimitives.WriteUInt64LittleEndian(row,item.Key);
            BinaryPrimitives.WriteUInt64LittleEndian(row[8..],item.Parent);
            row[16]=(byte)((item.Folder?1:0)|(item.Deleted?2:0));
            BinaryPrimitives.WriteUInt16LittleEndian(row[17..],checked((ushort)n));
            if(Utf8.GetBytes(item.Name,row[NameBytes..])!=n)throw Invalid();
            remaining=remaining[row.Length..];
        }
        long[]? rented=null;
        Span<long> ranges=blocks<=128?stackalloc long[blocks]:(rented=ArrayPool<long>.Shared.Rent(blocks)).AsSpan(0,blocks);
        try
        {
            WriteContents(remaining,contents,ranges,reuse);
            CheckRanges(ranges);
        }
        finally
        {
            if(rented!=null)
            {
                ranges.Clear();
                ArrayPool<long>.Shared.Return(rented);
            }
        }
        var trailer=result.AsSpan(bodyLength,32);
        if(reuse && size>=65536)
        {
            // The manifest ends in SHA256(body). The seal covers the whole
            // manifest, including that trailer. GetCurrentHash leaves the
            // running hash intact, so large commits read the body just once.
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(body);
            hash.GetCurrentHash(trailer);
            hash.AppendData(trailer);
            digest=hash.GetHashAndReset();
        }
        else SHA256.HashData(body,trailer);
        return result;
    }

    static void WriteContents(Span<byte> remaining,ReadOnlySpan<WorkspaceContent> contents,Span<long> ranges,bool reuse)
    {
        foreach(var item in contents)
        {
            var record=remaining[..SizeOf(item)];
            remaining=remaining[record.Length..];
            BinaryPrimitives.WriteUInt64LittleEndian(record,item.Key);
            BinaryPrimitives.WriteUInt32LittleEndian(record[8..],item.Attributes);
            BinaryPrimitives.WriteUInt64LittleEndian(record[12..],item.Creation);
            BinaryPrimitives.WriteUInt64LittleEndian(record[20..],item.Access);
            BinaryPrimitives.WriteUInt64LittleEndian(record[28..],item.Write);
            BinaryPrimitives.WriteUInt64LittleEndian(record[36..],item.Change);
            record[44]=(byte)(item.Data==null?0:1);
            if(item.Data is not {} data)continue;
            var header=record[ContentBytes..];
            BinaryPrimitives.WriteInt64LittleEndian(header,data.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..],data.SourceLimit);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..],data.BlockCount);
            if(data.BlockCount==0)continue;

            var rows=header[DataBytes..];
            var positions=ranges[..data.BlockCount];
            ranges=ranges[data.BlockCount..];
            if(reuse && data.TryWriteRows(rows,positions))continue;
            int i=0;
            foreach(var (number,chunk) in data.PageIndex)
            {
                data.Pack(number,chunk,rows[..BlockBytes],out positions[i++]);
                rows=rows[BlockBytes..];
            }
            if(!rows.IsEmpty)throw Invalid();
        }
        if(!remaining.IsEmpty || !ranges.IsEmpty)throw Invalid();
    }

    ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> rest=bytes;
        internal int Remaining=>rest.Length;
        internal ReadOnlySpan<byte> Take(int n)
        {
            if((uint)n>(uint)rest.Length)throw Invalid();
            var value=rest[..n];
            rest=rest[n..];
            return value;
        }
        internal byte Flag()=>Take(1)[0];
        internal int Count()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long Signed()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal ulong Number()=>BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        internal string Text()
        {
            int n=BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            if(n>255*3)throw Invalid();
            try{return Utf8.GetString(Take(n));}
            catch(DecoderFallbackException){throw Invalid();}
        }
    }

    internal static WorkspaceManifest Decode(byte[] input)
    {
        if(input is not {Length:>=Envelope and <=WideLimit} || !HasSignature(input))
            throw Invalid();
        bool wide=IsWide(input),extended=input.AsSpan().StartsWith(Extended);
        if(!wide && input.Length>Limit)throw Invalid();
        int blockLimit=wide?WorkspaceData.WideBlocks:extended?WorkspaceData.MaxBlocks:WorkspaceData.LegacyBlocks;
        bool largeTable=false,needsWide=input.Length>Limit;
        var body=input.AsSpan(0,input.Length-32);
        if(!SHA256.HashData(body).AsSpan().SequenceEqual(input.AsSpan(^32)))
            throw new InvalidDataException("本地工作区清单摘要不匹配。");
        var reader=new Cursor(body[8..]);
        ulong next=reader.Number();
        int nameCount=reader.Count(),contentCount=reader.Count();
        Header(next,nameCount,contentCount,input.Length);
        if(wide)WideCounts(nameCount,contentCount);
        var names=new WorkspaceName[nameCount];
        ulong previous=0;
        for(int i=0;i<names.Length;i++)
        {
            ulong key=reader.Number(),parent=reader.Number();
            byte flags=reader.Flag();
            if(flags>3)throw Invalid();
            var item=new WorkspaceName(key,parent,reader.Text(),(flags&1)!=0,(flags&2)!=0);
            CheckName(item,previous,next);
            names[i]=item;
            previous=key;
        }
        if(contentCount*ContentBytes>reader.Remaining)throw Invalid();
        var contents=new WorkspaceContent[contentCount];
        List<long> ranges=[];
        previous=0;
        for(int i=0;i<contents.Length;i++)
        {
            ulong key=reader.Number();
            uint attrs=BinaryPrimitives.ReadUInt32LittleEndian(reader.Take(4));
            ulong created=reader.Number(),access=reader.Number(),write=reader.Number(),change=reader.Number();
            byte kind=reader.Flag();
            if(kind>1)throw Invalid();
            WorkspaceData? data=null;
            if(kind==1)
            {
                long length=reader.Signed(),limit=reader.Signed();
                int count=reader.Count();
                if(count<0 || count>blockLimit ||
                    (long)count*BlockBytes+(contents.Length-i-1L)*ContentBytes>reader.Remaining)
                    throw Invalid();
                largeTable|=count>WorkspaceData.LegacyBlocks;
                needsWide|=count>WorkspaceData.MaxBlocks;
                var pages=new SortedDictionary<long,WorkspaceChunk>();
                long last=-1;
                for(int j=0;j<count;j++)
                {
                    long number=reader.Signed(),offset=reader.Signed();
                    int n=reader.Count();
                    if(number<=last)throw Invalid();
                    var chunk=new WorkspaceChunk(offset,n,Convert.ToHexString(reader.Take(32)));
                    pages.Add(number,chunk);
                    ranges.Add(Range(chunk));
                    last=number;
                }
                data=WorkspaceData.FromPages(length,limit,pages,wide);
            }
            var item=new WorkspaceContent(key,attrs,created,access,write,change,data);
            CheckContent(item,previous,next,encoding:false);
            contents[i]=item;
            previous=key;
        }
        // Require one canonical representation for a given page table.
        if(reader.Remaining!=0 || needsWide!=wide || (!wide && largeTable!=extended))throw Invalid();
        Pair(names,contents);
        if(wide)WideShape(names,contents);
        CheckRanges(CollectionsMarshal.AsSpan(ranges));
        return new(next,names,contents);
    }
}
