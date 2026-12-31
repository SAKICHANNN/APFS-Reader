using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        Dictionary<int,JournalSlice>? records;

        sealed record JournalEdit(WorkspaceData? Before,WorkspaceData After,ChunkPageRead Read,WorkspaceLog? Log)
        {
            // The same immutable override supersedes both source limits.
            // Otherwise both generations must inherit exactly the same
            // bytes. Truncate and grow can change that without a new row.
            internal bool SameWindow(long at,int bytes)
            {
                if(Before==null || bytes%B!=0 || at>Before.Length-bytes)return false;
                long index=at/WorkspaceData.Page;
                bool a=Before.PageIndex.TryGetValue(index,out var left);
                bool b=After.PageIndex.TryGetValue(index,out var right);
                if(a || b)return a && b && left==right;
                return Math.Clamp(Before.SourceLimit-at,0,bytes)==Math.Clamp(After.SourceLimit-at,0,bytes);
            }
        }

        sealed partial class Rewrite
        {
            internal ulong WriteJournal(JournalEdit edit)
            {
                var buffer=new byte[WorkspaceData.Page];
                long length=edit.After.Length;
                ulong written=0;
                try
                {
                    for(long at=0;at<length;at+=buffer.Length)
                    {
                        plan.cancel.ThrowIfCancellationRequested();
                        int n=(int)Math.Min(buffer.Length,length-at);
                        if(edit.SameWindow(at,n))
                        {
                            Consume(n/B,true);
                            continue;
                        }
                        Need(edit.Read(at,buffer.AsSpan(0,n))==n,"short committed workspace data");
                        if(n%B!=0)buffer.AsSpan(n,B-n%B).Clear();
                        JournalBlock? block=null;
                        if(edit.Log!=null && edit.After.PageIndex.TryGetValue(at/WorkspaceData.Page,out var chunk))
                            block=new(edit.Log,chunk);
                        for(int i=0;i<n;i+=B)
                        {
                            int address=Put(buffer.AsSpan(i,B),More?plan.source.Page(First):default);
                            if(address<0)continue;
                            written+=(uint)Math.Min(B,n-i);
                            if(block!=null && i<block.Chunk.Length)
                                (plan.records??=[]).Add(address,new(block,i));
                        }
                    }
                    return written;
                }
                finally{Array.Clear(buffer);}
            }
        }
    }
}
