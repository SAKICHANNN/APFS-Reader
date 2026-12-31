using System.Globalization;
using System.Text;
using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Reader.Images;

// Plain directories and singly linked, uncompressed files. Times are UTC
// nanoseconds since 1970. Neither names nor the data plan are host paths.
internal sealed record FreshItem(ulong Id,ulong Parent,string Name,bool Folder,long Length,
    ulong Created,ulong Modified,ulong Changed,ulong Accessed,bool Hidden=false,bool ReadOnly=false,uint FileHints=0);

internal sealed record FreshCatalog(ImageTreeRecord[] Records,ImageTreeRecord[] Extents,
    Dictionary<ulong,ulong> DataStarts,ulong DataBlocks,ulong NextObjectId,ulong Files,ulong Directories)
{
    const ulong First=16,Block=4096,MaxBlocks=(64UL<<30)/Block;
    const int MaxItems=100_000,MaxDepth=256,MaxNames=16<<20;

    sealed class Node(FreshItem item,byte[] key)
    {
        internal readonly FreshItem Item=item;
        internal readonly byte[] Key=key;
        internal readonly List<Node> Children=[];
        internal uint Hash=>ReadUInt32LittleEndian(Key.AsSpan(8))>>10;
        internal int Depth; // 0 unknown, -1 visiting, positive below root
    }

    // Display only a bounded, single-line leaf name. Never echo host paths
    // or split a UTF-16 surrogate pair while reporting an invalid name.
    internal static string Shown(string name)
    {
        if(string.IsNullOrEmpty(name))return "根目录";
        var result=new StringBuilder();
        foreach(var rune in name.EnumerateRunes())
        {
            if(result.Length+rune.Utf16SequenceLength>64){result.Append('…');break;}
            if(rune.Value is '“' or '”' or '/' or '\\' ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned)
                result.Append('�');
            else result.Append(rune.ToString());
        }
        return $"“{result}”";
    }
    static InvalidDataException Invalid(string reason)=>new("无法生成 APFS 目录。"+reason);
    static bool Time(ulong time)=>time is >0 and <=long.MaxValue;

    static Node Checked(FreshItem item)
    {
        if(!Time(item.Created) || !Time(item.Modified) || !Time(item.Changed) || !Time(item.Accessed))
            throw Invalid($"{Shown(item.Name)}的时间超出支持范围。请核对文件日期。");
        if(item.Length is <0 or >(64L<<30) || item.Folder && item.Length!=0)
            throw Invalid($"{Shown(item.Name)}的长度不受支持。单个文件不能超过 64 GiB，请分卷保存。");
        // DirectoryKey preserves the original UTF-8 spelling. As in ImageTree,
        // normalization uses the runtime's Unicode tables and no case folding.
        if(item.Name is not {Length:>0 and <=255})throw Invalid("名称为空或过长。请检查文件和文件夹名称。");
        foreach(var rune in item.Name.EnumerateRunes())
            if(rune.Value is >=0xfdd0 and <=0xfdef || (rune.Value&0xffff)>=0xfffe)
                throw Invalid($"{Shown(item.Name)}含有不支持的 Unicode 字符。请在工作区中改名。");
        try{return new(item,ImageTree.DirectoryKey(item.Parent,item.Name));}
        catch(ArgumentException ex){throw new InvalidDataException($"{Shown(item.Name)}无法编码为 APFS 名称。请改名后重试。",ex);}
    }

    // Resolve in either input order, without recursion or following an
    // unbounded chain repeatedly. Only ID 2 is a legal external parent.
    static void Connect(Dictionary<ulong,Node> nodes)
    {
        var pending=new Stack<Node>();
        foreach(var node in nodes.Values)
        {
            var at=node;
            while(at.Item.Id!=2 && at.Depth==0)
            {
                if(pending.Count==MaxDepth)throw Invalid($"{Shown(node.Item.Name)}所在的目录超过 256 层。请减少目录层级。");
                pending.Push(at);
                at.Depth=-1;
                if(!nodes.TryGetValue(at.Item.Parent,out var parent) || !parent.Item.Folder)
                    throw Invalid($"{Shown(at.Item.Name)}缺少有效的上级目录。请核对原镜像和工作区。");
                parent.Children.Add(at);
                at=parent;
            }
            if(at.Depth<0 || at.Depth+pending.Count>MaxDepth)
                throw Invalid($"{Shown(node.Item.Name)}的目录层级超过 256 层或存在循环。请核对目录结构。");
            int depth=at.Depth;
            while(pending.TryPop(out var child))child.Depth=++depth;
        }
    }

    internal static FreshCatalog Build(IEnumerable<FreshItem> entries,ulong firstDataBlock,ulong stamp,
        bool standalone=false)
    {
        // Callers reserve the complete contiguous data interval and all
        // metadata separately. Every exclusive end must fit a signed byte offset.
        const ulong endLimit=long.MaxValue/Block;
        if(!Time(stamp) || firstDataBlock is 0 or >=endLimit)throw Invalid("卷时间或数据区起点无效。请核对原镜像。");
        if(entries==null || entries.TryGetNonEnumeratedCount(out int count) && count>MaxItems)
            throw Invalid("目录清单无效或超过 10 万项。请核对目录或分批复制文件。");

        Node Special(ulong id,string name)=>Checked(new(id,1,name,true,0,stamp,stamp,stamp,stamp));
        var root=Special(2,"root");
        var special=Special(3,"private-dir");
        var nodes=new Dictionary<ulong,Node>{{2,root}};
        int remaining=MaxNames;
        ulong files=0,folders=0;
        foreach(var item in entries)
        {
            if(item==null || item.Id is <First or >=First+MaxItems || item.Parent!=2 && item.Parent<First ||
               nodes.Count>MaxItems || nodes.ContainsKey(item.Id))throw Invalid("目录项编号无效或重复。请核对原镜像和工作区。");
            if(item.Hidden && !standalone)throw Invalid("此卷的提交格式不支持隐藏属性。");
            if(item.ReadOnly && (!standalone || item.Folder))throw Invalid("仅独立镜像中的普通文件支持只读属性。");
            if(item.FileHints!=0 && (!standalone || !WindowsFileHints.Valid(item.FileHints,item.Folder)))
                throw Invalid("Unsupported Windows file attributes for this image.");
            var node=Checked(item);
            remaining-=node.Key.Length-13;
            if(remaining<0)throw Invalid("全部名称的 UTF-8 编码总长超过 16 MiB。请缩短名称或分批复制。");
            nodes.Add(item.Id,node);
            if(item.Folder)folders++;else files++;
        }
        ulong next=First+files+folders;
        if(nodes.Keys.Any(id=>id>=next))throw Invalid("目录项编号不连续。请核对原镜像和工作区。");
        Connect(nodes);

        // Apple File System Reference (2020-06-22), pp. 73–80, 102–111.
        // Use the same directory order in the planner and its on-disk index.
        var catalog=new List<ImageTreeRecord>();
        var extents=new List<ImageTreeRecord>();
        var starts=new Dictionary<ulong,ulong>();
        ulong blocks=0;
        void Children(List<Node> children)
        {
            children.Sort((a,b)=>ImageTree.DirectoryOrder(a.Key,b.Key));
            Node? previous=null;
            foreach(var child in children)
            {
                if(previous?.Hash==child.Hash && (!standalone || previous.Item.Name==child.Item.Name ||
                    !previous.Item.Name.IsNormalized() || !child.Item.Name.IsNormalized()))
                    throw Invalid($"{Shown(previous.Item.Name)}与{Shown(child.Item.Name)}在同一目录中发生名称冲突。"+
                        "请在工作区中给其中一项改名，或将它移到其他文件夹。");
                previous=child;
                var value=new byte[18];
                Put64(value,0,child.Item.Id);
                Put64(value,8,child.Item.Created);
                Put16(value,16,child.Item.Folder?4:8);
                catalog.Add(new(child.Key,value));
            }
        }
        void Emit(Node node)
        {
            var item=node.Item;
            ulong length=(ulong)item.Length;
            ulong pages=(length+Block-1)/Block;
            if(pages>MaxBlocks-blocks || pages>endLimit-firstDataBlock-blocks)
                throw Invalid("文件占用的数据块超过镜像可寻址范围。请保留原镜像和工作区，分批复制文件。");
            catalog.Add(new(Key(3,item.Id),Inode(node,pages*Block)));
            if(item.FileHints!=0)catalog.Add(Hint(item.Id,item.FileHints,item.Folder));
            if(pages!=0)
            {
                // One unencrypted run per nonempty file. File extents use
                // aligned bytes; physical references use blocks (APFS_KIND_NEW).
                ulong start=firstDataBlock+blocks;
                starts.Add(item.Id,start);
                catalog.Add(new(Key(6,item.Id),[1,0,0,0]));
                var run=new byte[24];
                Put64(run,0,pages*Block);
                Put64(run,8,start);
                catalog.Add(new(Key(8,item.Id,16),run)); // logical offset and crypto ID zero
                var reference=new byte[20];
                Put64(reference,0,(1UL<<60)|pages);
                Put64(reference,8,item.Id);
                Put32(reference,16,1);
                extents.Add(new(Key(2,start),reference));
                blocks+=pages;
            }
            Children(node.Children);
        }

        Children([root,special]); // both entries belong to the synthetic parent ID 1
        Emit(root);
        Emit(special);
        for(ulong id=First;id<next;id++)Emit(nodes[id]);
        return new(catalog.ToArray(),extents.ToArray(),starts,blocks,next,files,folders);
    }

    static byte[] Inode(Node node,ulong allocated)
    {
        var item=node.Item;
        var name=node.Key.AsSpan(12); // includes the terminating NUL
        int fields=allocated==0?1:2;
        int start=96+4*fields,padded=(name.Length+7)&~7;
        int used=padded+(allocated==0?0:40);
        var value=new byte[start+used];
        Put64(value,0,item.Parent);
        Put64(value,8,item.Id); // private_id == file ID, including empty files
        Put64(value,16,item.Created);
        Put64(value,24,item.Modified);
        Put64(value,32,item.Changed);
        Put64(value,40,item.Accessed);
        Put64(value,48,0x8000); // INODE_NO_RSRC_FORK
        Put32(value,56,item.Folder?(uint)node.Children.Count:1u);
        if(item.Hidden)Put32(value,68,Apfs.Core.InodeInfo.HiddenFlag);
        Put32(value,72,1000);Put32(value,76,1000); // match the independent blank volume
        Put16(value,80,item.Folder?0x41ed:item.ReadOnly?Apfs.Mount.WorkspaceTree.ReadOnlyFileMode:0x81a4);

        // As on an empty volume, xf_used_data counts the padded
        // data only. Descriptors precede the individually aligned fields.
        Put16(value,92,fields);Put16(value,94,used);
        value[96]=4;value[97]=2;Put16(value,98,name.Length);
        name.CopyTo(value.AsSpan(start));
        if(allocated!=0)
        {
            value[100]=8;value[101]=32;Put16(value,102,40);
            int stream=start+padded;
            Put64(value,stream,(ulong)item.Length);
            Put64(value,stream+8,allocated);
            Put64(value,stream+24,(ulong)item.Length); // total bytes written
        }
        return value;
    }

    internal static ImageTreeRecord Hint(ulong id,uint bits,bool folder)
    {
        // APFS_TYPE_XATTR follows the inode and precedes data stream records.
        int count=Encoding.UTF8.GetByteCount(WindowsFileHints.Name)+1;
        var key=Key(4,id,10+count);
        Put16(key,8,count);
        Encoding.UTF8.GetBytes(WindowsFileHints.Name,key.AsSpan(10));
        byte[] value=new byte[4+WindowsFileHints.Length];
        Put16(value,0,2); // XATTR_DATA_EMBEDDED
        Put16(value,2,WindowsFileHints.Length);
        WindowsFileHints.Write(value.AsSpan(4),bits,folder);
        return new(key,value);
    }

    static byte[] Key(ulong type,ulong id,int length=8)
    {
        var key=new byte[length];
        Put64(key,0,(type<<60)|id);
        return key;
    }
    static void Put64(byte[] b,int at,ulong v)=>WriteUInt64LittleEndian(b.AsSpan(at),v);
    static void Put32(byte[] b,int at,uint v)=>WriteUInt32LittleEndian(b.AsSpan(at),v);
    static void Put16(byte[] b,int at,int v)=>WriteUInt16LittleEndian(b.AsSpan(at),checked((ushort)v));
}
