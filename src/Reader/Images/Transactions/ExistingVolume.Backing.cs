using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // Only an active owner holds the exact journal open until release.
    // A record offset and its checked digest keep an old payload available
    // even after its filename, logical range or journal generation changes.
    sealed record JournalBlock(WorkspaceLog Log,WorkspaceChunk Chunk);
    readonly record struct JournalSlice(JournalBlock Block,int Offset);
    internal int JournalPages=>image.JournalPages;

    sealed partial class Pages
    {
        // A private index per view. Copy the top level and just the touched
        // groups. With 4 KiB pages each group addresses 1 MiB of image data.
        const int Width=256;
        static readonly byte[] EmptyPage=new byte[B];
        readonly record struct Slot(byte[]? Bytes,JournalBlock? Record,int Offset);
        readonly Slot[]?[] groups;
        internal int JournalPages {get;}

        Slot Lookup(int page)=>groups.Length==0?default:groups[page/Width]?[page%Width]??default;

        // Only one decoded journal block per view. Never expose a borrowed
        // pointer to the scratch buffer or read from the staging file.
        readonly object gate=new();
        JournalBlock? last;
        byte[]? decoded;

        void Copy(Slot slot,int from,Span<byte> dest)
        {
            if(slot.Bytes!=null)
            {
                slot.Bytes.AsSpan(from,dest.Length).CopyTo(dest);
                return;
            }
            var record=slot.Record??throw new InvalidDataException("Missing committed data record.");
            lock(gate)
            {
                decoded??=new byte[WorkspaceData.Page];
                if(!ReferenceEquals(record,last))
                {
                    last=null;
                    var bytes=decoded.AsSpan();
                    bytes[record.Chunk.Length..].Clear();
                    record.Log.Read(record.Chunk,bytes[..record.Chunk.Length]);
                    last=record;
                }
                decoded.AsSpan(slot.Offset+from,dest.Length).CopyTo(dest);
            }
        }

        internal Pages Apply(List<(PublicationStage Stage,int At,byte[] Bytes)> writes,
            PublicationStage stage,PublicationStage from=PublicationStage.Blank,
            Dictionary<int,JournalSlice>? records=null)
        {
            var next=groups.Length==0?new Slot[checked((int)((Length+B*Width-1)/(B*Width)))][]:groups.ToArray();
            int count=JournalPages,used=0;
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
                if(write.Stage==PublicationStage.Payload && records!=null && records.TryGetValue(write.At,out var part))
                {
                    Need(part.Offset>=0 && part.Offset<=WorkspaceData.Page-B && part.Offset%B==0 &&
                        part.Offset<part.Block.Chunk.Length,"journal page bounds");
                    slot=new(null,part.Block,part.Offset);
                    used++;
                    count++;
                }
                else if(write.Stage==PublicationStage.Payload && !write.Bytes.AsSpan().ContainsAnyExcept((byte)0))
                    slot=new(EmptyPage,null,0);
                else slot=new(write.Bytes,null,0);
            }
            Need(count>=0 && used==(records?.Count??0),"incomplete journal page bindings");
            return new(basis,next,count);
        }
    }
}
