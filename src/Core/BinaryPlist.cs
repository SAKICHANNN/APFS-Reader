using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Bounded metadata only. The object table is a graph, not a stream of
// nested values. Keep data blobs as slices of the already bounded input.
internal sealed class BinaryPlist
{
    const int MaxObjects=120_000,MaxDepth=32,MaxText=4*1024*1024;
    static readonly UnicodeEncoding Utf16=new(true,false,true);
    readonly byte[] bytes;
    readonly CancellationToken cancel;
    readonly int root,refWidth;
    readonly Item[] items;
    int remaining,refsLeft=MaxObjects,textLeft=MaxText;

    struct Item
    {
        public int Start,End,Height,Weight;
        public object? Value;
    }

    internal static Dictionary<string,object> Read(byte[] data,CancellationToken token=default)=>
        Root(data,token) as Dictionary<string,object> ??
            throw new InvalidDataException("二进制属性表的根对象必须是字典。");

    internal static object[] ReadArray(byte[] data,CancellationToken token)=>
        Root(data,token) as object[] ??
            throw new InvalidDataException("二进制属性表的根对象必须是数组。");

    static object Root(byte[] data,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parser=new BinaryPlist(data,token);
        var value=parser.Resolve(parser.root,1);
        Need(parser.remaining==0,"二进制属性表包含未被引用的对象。");
        return value;
    }

    BinaryPlist(byte[] data,CancellationToken token)
    {
        if(data.Length<42 || !data.AsSpan().StartsWith("bplist00"u8))
            throw new NotSupportedException("仅支持包含完整对象表和索引的 bplist00 二进制属性表。");
        bytes=data;
        cancel=token;
        ReadOnlySpan<byte> trailer=data.AsSpan(^32);
        int offsetWidth=trailer[6];
        refWidth=trailer[7];
        ulong count=ReadUInt64BigEndian(trailer[8..]),top=ReadUInt64BigEndian(trailer[16..]);
        ulong table=ReadUInt64BigEndian(trailer[24..]);
        Need(!trailer[..6].ContainsAnyExcept((byte)0) &&
            offsetWidth is >=1 and <=8 && refWidth is >=1 and <=8 &&
            count is >0 and <=MaxObjects && top<count && table>=8+count && table<(ulong)data.Length &&
            table+count*(ulong)offsetWidth==(ulong)(data.Length-32) &&
            Fits(count,refWidth) && Fits(table,offsetWidth),"二进制属性表的索引、长度或对象数量无效。");
        root=(int)top;
        remaining=(int)count;
        items=new Item[remaining];
        var offsets=new int[remaining];
        var ids=new int[remaining];
        for(int i=0;i<remaining;i++)
        {
            if((i&511)==0)cancel.ThrowIfCancellationRequested();
            ulong at=Unsigned(data.AsSpan((int)table+i*offsetWidth,offsetWidth));
            Need(at>=8 && at<table,"二进制属性表的对象偏移越界。");
            ids[i]=i;
            offsets[i]=(int)at;
        }
        // Physical order need not match reference order. Bound each object
        // by its successor so a length cannot swallow another object's bytes.
        Array.Sort(offsets,ids);
        CheckFill(data.AsSpan(8,offsets[0]-8));
        for(int i=0;i<remaining;i++)
        {
            int end=i+1<remaining?offsets[i+1]:(int)table;
            Need(offsets[i]<end,"二进制属性表存在重复的对象偏移。");
            items[ids[i]]=new(){Start=offsets[i],End=end};
        }
    }

    static bool Fits(ulong n,int width)=>width==8 || n<(1UL<<(8*width));
    static ulong Unsigned(ReadOnlySpan<byte> bytes)
    {
        ulong result=0;
        foreach(byte b in bytes)result=(result<<8)|b;
        return result;
    }
    static void CheckFill(ReadOnlySpan<byte> data)=>
        Need(!data.ContainsAnyExcept((byte)0x0f),"二进制属性表含有多余的对象数据。");

    static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> data,int length)
    {
        Need(length<=data.Length,"二进制属性表的对象被截断或重叠。");
        var result=data[..length];
        data=data[length..];
        return result;
    }
    static int Count(int nibble,ref ReadOnlySpan<byte> data)
    {
        if(nibble<15)return nibble;
        byte marker=Take(ref data,1)[0];
        Need(marker is >=0x10 and <=0x13,"二进制属性表的扩展长度类型无效。");
        ulong count=Unsigned(Take(ref data,1<<(marker&15)));
        Need(count<=(ulong)data.Length,"二进制属性表的扩展长度越界。");
        return (int)count;
    }

    object Resolve(int id,int depth)
    {
        cancel.ThrowIfCancellationRequested();
        ref var item=ref items[id];
        Need(item.Height>=0,"二进制属性表含有循环引用。");
        Need(depth<=MaxDepth && depth-1+item.Height<=MaxDepth,"二进制属性表嵌套过深。");
        if(item.Value!=null)return item.Value;
        item.Height=-1;
        ReadOnlySpan<byte> data=bytes.AsSpan(item.Start,item.End-item.Start);
        byte marker=Take(ref data,1)[0];
        int n=marker&15,height=1,weight=1;
        object value;
        switch(marker)
        {
            case 0x08:case 0x09:value=marker==0x09;break;
            // In v00 only the 8-byte form is signed within our 64-bit subset.
            case >=0x10 and <=0x12:value=(long)Unsigned(Take(ref data,1<<n));break;
            case 0x13:value=ReadInt64BigEndian(Take(ref data,8));break;
            case 0x22:value=ReadSingleBigEndian(Take(ref data,4));break;
            case 0x23:case 0x33:value=ReadDoubleBigEndian(Take(ref data,8));break;
            case >=0x40 and <=0x4f:
                n=Count(n,ref data);
                int start=item.End-data.Length;
                Take(ref data,n);
                value=new ReadOnlyMemory<byte>(bytes,start,n);
                break;
            case >=0x50 and <=0x6f:
                n=Count(n,ref data);
                Need(n<=textLeft,"二进制属性表的文本总长度超出范围。");
                textLeft-=n;
                if(marker<0x60)
                {
                    var ascii=Take(ref data,n);
                    Need(Ascii.IsValid(ascii),"二进制属性表含有无效的 ASCII 文本。");
                    value=Encoding.ASCII.GetString(ascii);
                }
                else
                {
                    try{value=Utf16.GetString(Take(ref data,n*2));}
                    catch(DecoderFallbackException){throw new InvalidDataException("二进制属性表含有无效的 UTF-16 文本。");}
                }
                break;
            case >=0xa0 and <=0xaf:case >=0xd0 and <=0xdf:
                bool dict=marker>=0xd0;
                n=Count(n,ref data);
                int stride=dict?2:1;
                Need(n<=refsLeft/stride,"二进制属性表的引用数量超出范围。");
                refsLeft-=n*stride;
                var refs=Take(ref data,n*stride*refWidth);
                if(dict)
                {
                    var fields=new Dictionary<string,object>(n,StringComparer.Ordinal);
                    for(int i=0;i<n;i++)
                    {
                        if(Child(refs,i) is not string {Length:>0 and <=256} key || !fields.TryAdd(key,Child(refs,n+i)))
                            throw new InvalidDataException("二进制属性表的字典键无效或重复。");
                    }
                    value=fields;
                }
                else
                {
                    var values=new object[n];
                    for(int i=0;i<n;i++)values[i]=Child(refs,i);
                    value=values;
                }
                break;
            default:throw new NotSupportedException("二进制属性表含有不支持的对象类型或数值宽度。");
        }
        CheckFill(data);
        item.Height=height;
        item.Weight=weight;
        item.Value=value;
        remaining--;
        return value;

        // Count every logical use, including shared dictionaries. Memoizing
        // only by id must not bypass the depth or expanded-size bounds.
        object Child(ReadOnlySpan<byte> refs,int index)
        {
            ulong child=Unsigned(refs.Slice(index*refWidth,refWidth));
            Need(child<(ulong)items.Length,"二进制属性表的对象引用越界。");
            var result=Resolve((int)child,depth+1);
            ref var entry=ref items[(int)child];
            height=Math.Max(height,1+entry.Height);
            weight+=entry.Weight;
            Need(weight<=MaxObjects,"二进制属性表展开后的条目数量超出范围。");
            return result;
        }
    }
}
