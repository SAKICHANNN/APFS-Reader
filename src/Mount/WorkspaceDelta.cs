using System.Buffers;
using System.Buffers.Binary;

namespace Apfs.Mount;

// A delta references a full checkpoint directly. Group 256-byte segments
// into runs of literals or copies. A copy can align with the start or end
// of the checkpoint, or with a matching record under the directory seal.
internal static class WorkspaceDelta
{
    internal const int MaxBytes=1<<20,MaxRun=64;
    const int Unit=256,Header=3;
    const byte Literal=0,Same=1,Shifted=2,Aligned=3;

    readonly record struct Run(byte Kind,int Offset=0);

    // Keep the existing layout for ordinary workspaces. A large standalone
    // drive opts in only when the extra copy position saves at least a page.
    internal static byte[]? EncodeLocal(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int budget,
        out bool directory)
    {
        var patch=EncodeCore(source,target,budget,true,out int saved,out bool aligned);
        directory=patch!=null && saved>=4096;
        // Without an aligned copy we already ran the ordinary encoder.
        // Even if the budget was exhausted, a second pass would be identical.
        return directory || !aligned?patch:Encode(source,target,budget);
    }

    static Run Match(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int at,
        bool directory,bool alignedCopy,ref WorkspaceAlignment rows)
    {
        int n=Math.Min(Unit,target.Length-at);
        var part=target.Slice(at,n);
        if(at<=source.Length-n && part.SequenceEqual(source.Slice(at,n)))return new(Same);
        int shifted=at+source.Length-target.Length;
        if(shifted!=at && shifted>=0 && part.SequenceEqual(source.Slice(shifted,n)))return new(Shifted);
        // If the first aligned copy starts in the last partial page,
        // even copying the entire suffix cannot pay for an upgrade.
        if(directory && (alignedCopy || target.Length-at>=4096))
        {
            int offset=rows.Offset(source,target,at);
            int aligned=at+offset;
            if(offset!=0 && aligned!=shifted && aligned>=0 && aligned<=source.Length-n &&
                part.SequenceEqual(source.Slice(aligned,n)))return new(Aligned,offset);
        }
        return new(Literal);
    }

    // 满足不了节省目标就回到完整快照。不要为一次小改动预分配整个差量预算。
    internal static byte[]? Encode(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int budget)=>
        EncodeCore(source,target,budget,false,out _,out _);

    static byte[]? EncodeCore(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int budget,
        bool directory,out int saved,out bool aligned)
    {
        saved=0;
        aligned=false;
        if(source.Length is <1 or >16*1024*1024 || target.Length is <1 or >16*1024*1024 || budget<Header)return null;
        budget=Math.Min(budget,MaxBytes);
        var rows=directory?new WorkspaceAlignment(source,target):default;
        var output=new ArrayBufferWriter<byte>();
        for(int start=0;start<target.Length;)
        {
            var run=Match(source,target,start,directory,aligned,ref rows);
            byte kind=run.Kind;
            int end;
            if(kind==Same)
            {
                // Same-position copies always win. Compare contiguous bytes
                // once, rounding down before a mismatched segment. Only the
                // very last segment may have fewer than Unit bytes.
                end=Math.Min(target.Length,start+Unit);
                if(end<target.Length)
                {
                    int equal=source[end..].CommonPrefixLength(target[end..]);
                    end+=equal;
                    if(end!=target.Length)end-=equal%Unit;
                }
            }
            else
            {
                aligned|=kind==Aligned;
                end=start;
                do
                {
                    end=Math.Min(target.Length,end+Unit);
                    if(kind==Literal && end-start>budget-output.WrittenCount-Header)return null;
                }
                while(end<target.Length && Match(source,target,end,directory,aligned,ref rows)==run);
            }
            int size=Header+(kind==Literal?end-start:kind==Aligned?4:0);
            if(size>budget-output.WrittenCount)return null;
            var record=output.GetSpan(size);
            record[0]=kind;
            // 0..65535 表示 1..65536 段，最后一段允许不足 Unit 字节。
            BinaryPrimitives.WriteUInt16LittleEndian(record[1..],checked((ushort)((end-start-1)/Unit)));
            if(kind==Literal)target[start..end].CopyTo(record[Header..]);
            if(kind==Aligned)
            {
                BinaryPrimitives.WriteInt32LittleEndian(record[Header..],start+run.Offset);
                // Each aligned run can split a literal in two.
                saved+=end-start-2*Header-4;
            }
            output.Advance(size);
            start=end;
        }
        return output.WrittenSpan.ToArray();
    }

    static InvalidDataException Invalid()=>new("本地改动差量记录的类型、范围或长度无效。");

    internal static byte[] Decode(ReadOnlySpan<byte> source,ReadOnlySpan<byte> patch,int length,bool directory=false)
    {
        if(source.Length is <1 or >16*1024*1024 || length is <1 or >16*1024*1024 ||
            patch.Length is <Header or >MaxBytes)throw Invalid();
        bool aligned=false;
        int previousOffset=0;
        var target=new byte[length];
        int at=0,previous=-1;
        while(!patch.IsEmpty)
        {
            if(patch.Length<Header)throw Invalid();
            int kind=patch[0],units=BinaryPrimitives.ReadUInt16LittleEndian(patch[1..])+1;
            if(kind>(directory?Aligned:Shifted) || kind==previous && kind!=Aligned ||
                units>(length-at+Unit-1)/Unit)throw Invalid();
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
                if(kind==Aligned)
                {
                    if(patch.Length<4)throw Invalid();
                    start=BinaryPrimitives.ReadInt32LittleEndian(patch);
                    patch=patch[4..];
                    if(start<0 || start>source.Length-n || start==at || start==at+source.Length-length ||
                        previous==Aligned && start-at==previousOffset)throw Invalid();
                    previousOffset=start-at;
                    aligned=true;
                }
                if(start<0 || start>source.Length-n || (kind==Shifted && source.Length==length))throw Invalid();
                source.Slice(start,n).CopyTo(output);
            }
            previous=kind;
            at+=n;
        }
        if(at!=length || directory!=aligned)throw Invalid();
        return target;
    }
}
