using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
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
            // Missing bytes beyond a window's inherited or committed
            // prefix are implicit zeros. Only whole pages there are holes.
            // If a truncate discarded old pages, retire their real owners.
            void Gap(int pages)
            {
                int left=pages;
                while(left>0 && More)
                {
                    int n=Math.Min(left,Remaining);
                    Consume(n,false);
                    left-=n;
                }
                AppendLogical(result,0,pages);
                logical=checked(logical+pages);
            }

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
                        bool local=edit.After.PageIndex.TryGetValue(at/WorkspaceData.Page,out var chunk);
                        int prefix=local?chunk.Length:(int)Math.Clamp(edit.After.SourceLimit-at,0,n);
                        Need(prefix>=0 && prefix<=n,"journal window length");
                        if(prefix>0)
                        {
                            Need(edit.Read(at,buffer.AsSpan(0,prefix))==prefix,"short committed workspace data");
                            if(prefix%B!=0)buffer.AsSpan(prefix,B-prefix%B).Clear();
                            JournalBlock? block=local && edit.Log!=null?new(edit.Log,chunk):null;
                            for(int i=0;i<prefix;i+=B)
                            {
                                int address=Put(buffer.AsSpan(i,B),PriorPage(),block,i);
                                if(address>=0)written+=(uint)Math.Min(B,n-i);
                            }
                        }
                        int holes=(n+B-1)/B-(prefix+B-1)/B;
                        if(holes>0)Gap(holes);
                    }
                    return written;
                }
                finally{Array.Clear(buffer);}
            }
        }
    }
}
