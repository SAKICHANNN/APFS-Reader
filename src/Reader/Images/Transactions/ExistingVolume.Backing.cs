using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A record offset and its checked digest keep an old payload available
    // even after its filename, logical range or journal generation changes.
    sealed record JournalBlock(WorkspaceLog Log,WorkspaceChunk Chunk);
    readonly record struct Slot(byte[]? Bytes,JournalBlock? Record,int Offset)
    {
        internal bool Complete(bool payload)=>Record==null?
            Bytes is {Length:B} && Offset==0:
            payload && Bytes==null && Offset>=0 && Offset<=WorkspaceData.Page-B &&
            Offset%B==0 && Offset<Record.Chunk.Length && Record.Chunk.Length<=WorkspaceData.Page;
    }

    static readonly byte[] EmptyPage=new byte[B];
    internal int JournalPages=>image.JournalPages;

    // A transfer and its readback use separate windows. No reference to
    // this buffer survives a pass. A view copies out under its own lock.
    sealed class JournalWindow:IDisposable
    {
        JournalBlock? last;
        byte[]? decoded;

        internal ReadOnlySpan<byte> Read(Slot slot)
        {
            if(slot.Bytes!=null)return slot.Bytes;
            var record=slot.Record??throw new InvalidDataException("Missing committed data record.");
            Need(!record.Log.FailureObserved,"journal no longer available");
            decoded??=new byte[WorkspaceData.Page];
            if(!ReferenceEquals(record,last))
            {
                last=null;
                var bytes=decoded.AsSpan();
                bytes[record.Chunk.Length..].Clear();
                record.Log.Read(record.Chunk,bytes[..record.Chunk.Length]);
                last=record;
            }
            return decoded.AsSpan(slot.Offset,B);
        }

        public void Dispose()
        {
            last=null;
            if(decoded!=null)Array.Clear(decoded);
        }
    }

    sealed partial class Pages
    {
        // A private index per view. Copy the top level and just the touched
        // groups. With 4 KiB pages each group addresses 1 MiB of image data.
        const int Width=256;
        readonly Slot[]?[] groups;
        internal int JournalPages {get;}

        Slot Lookup(int page)=>groups.Length==0?default:groups[page/Width]?[page%Width]??default;

        readonly JournalWindow cache=new();

        void Copy(Slot slot,int from,Span<byte> dest)
        {
            if(slot.Bytes!=null)slot.Bytes.AsSpan(from,dest.Length).CopyTo(dest);
            else lock(cache)cache.Read(slot).Slice(from,dest.Length).CopyTo(dest);
        }

        internal Pages Apply(List<(PublicationStage Stage,int At,Slot Page)> writes,
            PublicationStage stage,PublicationStage from=PublicationStage.Blank)
        {
            var next=groups.Length==0?new Slot[checked((int)((Length+B*Width-1)/(B*Width)))][]:groups.ToArray();
            int count=JournalPages;
            foreach(var write in writes)
            {
                if(write.Stage<from)continue;
                if(write.Stage>stage)break;
                int index=write.At/Width;
                var group=next[index];
                if(group==null)next[index]=group=new Slot[Width];
                else if(groups.Length!=0 && ReferenceEquals(group,groups[index]))
                    next[index]=group=group.ToArray();
                ref var slot=ref group[write.At%Width];
                if(slot.Record!=null)count--;
                slot=write.Page;
                if(slot.Record!=null)count++;
            }
            Need(count>=0,"incomplete journal page bindings");
            return new(basis,next,count);
        }
    }
}
