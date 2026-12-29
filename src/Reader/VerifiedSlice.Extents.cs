using Apfs.Core;
using System.Buffers;

namespace Apfs.Reader;

internal sealed partial class VerifiedSlice
{
    // One logical read at a time. No read-ahead, no cross-request cache and
    // no on-disk hints. Cap the plan even for a huge, highly fragmented file.
    readonly record struct Piece(long BlockStart,int Skip,int Output,int Count);
    const int PiecesPerBatch=64;

    void TransferExtents(ReadOnlySpan<Run> parts,long offset,Span<byte> destination,CancellationToken cancel)
    {
        Span<Piece> plan=stackalloc Piece[PiecesPerBatch];
        byte[]? buffer=null;
        try
        {
            int used=0,done=0;
            // If a batch boundary falls in a single verification block,
            // the existing buffer still holds precisely these checked bytes.
            long held=-1;
            foreach(var run in parts)
            {
                if(done==destination.Length)break;
                Check(cancel);
                if(run.Logical<0 || offset<run.Logical || run.Physical<0 || offset-run.Logical>=run.Count)
                    throw new InvalidDataException("文件区段超出范围。");
                long within=offset-run.Logical;
                int count=(int)Math.Min(destination.Length-done,run.Count-within);
                offset=checked(offset+count);
                if(run.Physical==0)
                {
                    destination.Slice(done,count).Clear();
                    done+=count;
                    continue;
                }

                long position=checked(run.Physical+within);
                Bounds.Require(Length,position,count);
                buffer??=ArrayPool<byte>.Shared.Rent(Block);
                while(count>0)
                {
                    int skip=(int)(position%Block);
                    int take=Math.Min(Block-skip,count);
                    plan[used++]=new(position-skip,skip,done,take);
                    done+=take;
                    position+=take;
                    count-=take;
                    if(used==plan.Length)
                    {
                        held=ReadPieces(plan,buffer,destination,cancel,held);
                        used=0;
                    }
                }
            }
            if(done!=destination.Length)throw new InvalidDataException("文件数据不完整。");
            if(used!=0)ReadPieces(plan[..used],buffer!,destination,cancel,held);
        }
        finally{if(buffer!=null)ArrayPool<byte>.Shared.Return(buffer,true);}
    }

    long ReadPieces(Span<Piece> pieces,byte[] buffer,Span<byte> destination,CancellationToken cancel,long held)
    {
        // Physical requests follow first use. A failed authentication stops
        // before the next read. Access clears the entire caller slice even
        // when some non-contiguous destinations were already filled.
        for(int i=0;i<pieces.Length;i++)
        {
            if(pieces[i].Count==0)continue;
            long at=pieces[i].BlockStart;
            int length=at==held?(int)Math.Min(Block,Length-at):Fetch(at,buffer,null,cancel);
            var verified=buffer.AsSpan(0,length);
            held=at;
            for(int j=i;j<pieces.Length;j++)
            {
                ref var p=ref pieces[j];
                if(p.Count==0 || p.BlockStart!=at)continue;
                verified.Slice(p.Skip,p.Count).CopyTo(destination[p.Output..]);
                p=default;
            }
            Check(cancel);
        }
        return held;
    }
}
