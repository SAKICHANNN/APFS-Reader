using System.Buffers;
using System.Buffers.Binary;

namespace Apfs.Mount;

// 一条差量只依赖一张完整检查点快照，绝不引用另一条差量。按 256 字节分段，
// 可沿用同位置、从末尾对齐后的位置，或直接保存原文。合并相邻同类段，
// 使清单中间插入块引用、前部修改长度和时间、末尾更换摘要时仍只需很少原文。
internal static class WorkspaceDelta
{
    internal const int MaxBytes=1<<20,MaxRun=64;
    const int Unit=256,Header=3;
    const byte Literal=0,Same=1,Shifted=2;

    static byte Kind(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int at)
    {
        int n=Math.Min(Unit,target.Length-at);
        var part=target.Slice(at,n);
        if(at<=source.Length-n && part.SequenceEqual(source.Slice(at,n)))return Same;
        int shifted=at+source.Length-target.Length;
        if(shifted!=at && shifted>=0 && part.SequenceEqual(source.Slice(shifted,n)))return Shifted;
        return Literal;
    }

    // 满足不了节省目标就回到完整快照。不要为一次小改动预分配整个差量预算。
    internal static byte[]? Encode(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int budget)
    {
        if(source.Length is <1 or >16*1024*1024 || target.Length is <1 or >16*1024*1024 || budget<Header)return null;
        budget=Math.Min(budget,MaxBytes);
        var output=new ArrayBufferWriter<byte>();
        for(int start=0;start<target.Length;)
        {
            byte kind=Kind(source,target,start);
            int end=start;
            do
            {
                end=Math.Min(target.Length,end+Unit);
                if(kind==Literal && end-start>budget-output.WrittenCount-Header)return null;
            }
            while(end<target.Length && Kind(source,target,end)==kind);
            int size=Header+(kind==Literal?end-start:0);
            if(size>budget-output.WrittenCount)return null;
            var record=output.GetSpan(size);
            record[0]=kind;
            // 0..65535 表示 1..65536 段，最后一段允许不足 Unit 字节。
            BinaryPrimitives.WriteUInt16LittleEndian(record[1..],checked((ushort)((end-start-1)/Unit)));
            if(kind==Literal)target[start..end].CopyTo(record[Header..]);
            output.Advance(size);
            start=end;
        }
        return output.WrittenSpan.ToArray();
    }

    static InvalidDataException Invalid()=>new("本地改动差量记录的类型、范围或长度无效。");

    internal static byte[] Decode(ReadOnlySpan<byte> source,ReadOnlySpan<byte> patch,int length)
    {
        if(source.Length is <1 or >16*1024*1024 || length is <1 or >16*1024*1024 ||
            patch.Length is <Header or >MaxBytes)throw Invalid();
        var target=new byte[length];
        int at=0,previous=-1;
        while(!patch.IsEmpty)
        {
            if(patch.Length<Header)throw Invalid();
            int kind=patch[0],units=BinaryPrimitives.ReadUInt16LittleEndian(patch[1..])+1;
            if(kind>Shifted || kind==previous || units>(length-at+Unit-1)/Unit)throw Invalid();
            patch=patch[Header..];
            int n=Math.Min(units*Unit,length-at);
            var output=target.AsSpan(at,n);
            if(kind==Literal)
            {
                if(patch.Length<n)throw Invalid();
                patch[..n].CopyTo(output);
                patch=patch[n..];
            }
            else
            {
                int start=kind==Same?at:at+source.Length-length;
                if(start<0 || start>source.Length-n || (kind==Shifted && source.Length==length))throw Invalid();
                source.Slice(start,n).CopyTo(output);
            }
            previous=kind;
            at+=n;
        }
        if(at!=length)throw Invalid();
        return target;
    }
}
