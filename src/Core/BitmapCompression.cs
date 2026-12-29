using static Apfs.Core.Bytes;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Core;

// The byte, distance, mask and instruction streams are independently bounded.
// The history belongs to this one decmpfs member, never to a prior file or read.
internal static class BitmapCompression
{
    const int ChunkMaximum=32768,TableBytes=17;
    static int Number(ReadOnlySpan<byte> data,int at)=>ReadUInt16LittleEndian(data[at..])|(data[at+2]<<16);

    internal static void Expand(ReadOnlySpan<byte> input,Span<byte> output)
    {
        Need(input.StartsWith("ZBM\t"u8),"LZBITMAP 标识不正确。");
        input=input[4..];
        int position=0;
        for(;;)
        {
            Need(input.Length>=6,"LZBITMAP 缺少结束块或块头。");
            int bytes=Number(input,0),count=Number(input,3);
            Need(bytes>=6 && bytes<=input.Length && count<=ChunkMaximum && count<=output.Length-position,
                "LZBITMAP 分块大小无效。");
            if(count==0)
            {
                Need(bytes==6 && input.Length==6 && position==output.Length,
                    "LZBITMAP 结束位置或展开长度不符。");
                return;
            }
            if(count+6==bytes)input.Slice(6,count).CopyTo(output[position..]);
            else DecodeChunk(input[..bytes],output[..(position+count)],position);
            input=input[bytes..];
            position+=count;
        }
    }

    static int Nibble(ReadOnlySpan<byte> commands,int index)
    {
        Need(index<commands.Length*2,"LZBITMAP 指令提前结束。");
        return (commands[index/2]>>((index&1)*4))&15;
    }

    static void DecodeChunk(ReadOnlySpan<byte> chunk,Span<byte> history,int position)
    {
        int end=chunk.Length-TableBytes;
        Need(end>15,"LZBITMAP 缺少指令或模式表。");
        int first=Number(chunk,6),second=Number(chunk,9),third=Number(chunk,12);
        Need(first>=15 && first<=second && second<=third && third<end,"LZBITMAP 分区偏移无效。");
        var literals=chunk[15..first];
        var distances=chunk[first..second];
        var masks=chunk[second..third];
        var commands=chunk[third..end];
        var bits=chunk[end..];
        Span<int> codes=stackalloc int[12];
        for(int i=0;i<codes.Length;i++)
        {
            int shift=10*i;
            int code=(ReadUInt16LittleEndian(bits[(shift/8)..])>>(shift&7))&1023;
            Need(code<768,"LZBITMAP 引用宽度无效。");
            codes[i]=code;
        }
        int literal=0,distance=0,mask=0,instruction=0,back=8;
        while(position<history.Length)
        {
            int index=Nibble(commands,instruction++);
            Need(index!=15,"LZBITMAP 重复指令缺少模式。");
            int remaining=(history.Length-position+7)/8;
            int run=1;
            if(remaining>1 && Nibble(commands,instruction)==15)
            {
                instruction++;
                int more;
                run=4;
                do
                {
                    more=Nibble(commands,instruction++);
                    run+=more;
                    Need(run<=remaining+7,"LZBITMAP 重复次数过多。");
                }while(more==15);
            }
            // Near the last incomplete 64-byte lane the encoder can describe
            // additional masks. No padding is copied into the output.
            for(int group=0;group<run && position<history.Length;group++)
            {
                int code;
                if(index<3)
                {
                    Need(mask<masks.Length,"LZBITMAP 位图提前结束。");
                    code=masks[mask++]|(index<<8);
                }
                else code=codes[index-3];
                int width=code>>8;
                if(width!=0)
                {
                    Need(width<=distances.Length-distance,"LZBITMAP 距离表提前结束。");
                    back=width==2?ReadUInt16LittleEndian(distances[distance..]):distances[distance];
                    distance+=width;
                    Need(back>0,"LZBITMAP 引用距离必须大于零。");
                }
                int length=Math.Min(8,history.Length-position);
                for(int i=0;i<length;i++,position++)
                {
                    if(((code>>i)&1)!=0)
                    {
                        Need(literal<literals.Length,"LZBITMAP 原始字节不足。");
                        history[position]=literals[literal++];
                    }
                    else
                    {
                        Need(back<=position,"LZBITMAP 引用了未写入的字节。");
                        history[position]=history[position-back];
                    }
                }
            }
        }
        Need(literal==literals.Length && distance==distances.Length && mask==masks.Length &&
            commands.Length*2-instruction<=8,"LZBITMAP 各数据区长度不一致。");
    }
}
