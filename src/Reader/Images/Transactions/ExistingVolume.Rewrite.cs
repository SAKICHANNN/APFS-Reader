using Apfs.Reader.Images;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        readonly record struct Extent(int First,int Count);

        static void AppendRun(List<Extent> runs,int first,int count)
        {
            Need(first>0 && count>0 && count<=int.MaxValue-first,"invalid data extent");
            if(runs.Count>0 && runs[^1].First!=0 && runs[^1].First+runs[^1].Count==first)
                runs[^1]=new(runs[^1].First,runs[^1].Count+count);
            else runs.Add(new(first,count));
        }

        // Zero is a hole marker only in logical file maps. It must
        // never reach the physical read, ownership or retirement paths.
        static void AppendLogical(List<Extent> runs,int first,int count)
        {
            if(first!=0){AppendRun(runs,first,count);return;}
            Need(count>0,"empty hole");
            if(runs.Count>0 && runs[^1].First==0)
                runs[^1]=new(0,checked(runs[^1].Count+count));
            else runs.Add(new(0,count));
        }

        // Walk old extents in logical order. Never keep a physical page
        // from a different owner or offset. A large unchanged prefix and
        // suffix cost one record per physical run, even past 4 GiB.
        sealed partial class Rewrite(Revision plan,ulong id,List<Extent> previous)
        {
            readonly List<Extent> result=[];
            int index,used,logical;
            bool More=>index<previous.Count;
            int First=>previous[index].First==0?0:previous[index].First+used;
            internal ulong HoleBytes{get;private set;}
            ReadOnlySpan<byte> PriorPage()=>!More?default:First==0?EmptyPage:plan.source.Page(First);
            int Remaining=>previous[index].Count-used;

            void Consume(int count,bool keep)
            {
                while(count>0)
                {
                    plan.cancel.ThrowIfCancellationRequested();
                    Need(More,"missing old extent");
                    int n=Math.Min(count,Remaining);
                    if(keep)
                    {
                        AppendLogical(result,First,n);
                        logical+=n;
                    }
                    else if(First!=0)AppendRun(plan.removed,First,n);
                    used+=n;
                    count-=n;
                    if(used==previous[index].Count){index++;used=0;}
                }
            }

            int Put(ReadOnlySpan<byte> page,ReadOnlySpan<byte> prior,JournalBlock? record=null,int offset=0)
            {
                plan.cancel.ThrowIfCancellationRequested();
                Need(page.Length==B && prior.Length==(More?B:0),"incomplete data page");
                if(More && prior.SequenceEqual(page))
                {
                    Consume(1,true);
                    return -1;
                }
                int previousPage=More && First!=0?First:-1;
                if(More)Consume(1,false);
                // Keep the digest of the exact padded bytes observed through
                // the saved tree. Check it against the journal-backed overlay
                // before transferring even one page to the staged image.
                if(plan.payload.Count>=plan.payloadLimit)
                    throw new NotSupportedException($"The change exceeds {(long)plan.payloadLimit*B>>20} MiB of data pages.");
                int address=plan.TakeDataPage(previousPage,prior);
                if(record!=null)
                    plan.payload.Add(address,new(new(null,record,offset),SHA256.HashData(page)));
                else
                {
                    bool buffered=page.ContainsAnyExcept((byte)0);
                    if(buffered && ++plan.bufferedPages>PrivatePayload/B)
                        throw new NotSupportedException("Too much changed data outside the pinned workspace.");
                    var bytes=buffered?page.ToArray():EmptyPage;
                    plan.payload.Add(address,new(new(bytes,null,0),null));
                }
                AppendRun(result,address,1);
                logical++;
                return address;
            }

            internal void Write(ReadOnlySpan<byte> bytes,long length,long? patch)
            {
                int start=(int)(patch.GetValueOrDefault()%B);
                if(patch.HasValue)Consume((int)(patch.Value/B),true);
                Span<byte> page=stackalloc byte[B];
                while(!bytes.IsEmpty)
                {
                    int n=Math.Min(bytes.Length,B-start);
                    ReadOnlySpan<byte> prior=PriorPage();
                    if(patch.HasValue)
                    {
                        Need(More,"missing patch page");
                        prior.CopyTo(page);
                    }
                    else page.Clear();
                    bytes[..n].CopyTo(page[start..]);
                    // Do not expose a nonzero old tail on the edited page.
                    long valid=length-(long)logical*B;
                    if(valid<B)page[(int)valid..].Clear();
                    Put(page,prior);
                    bytes=bytes[n..];
                    start=0;
                }
                if(patch.HasValue)while(More)Consume(Remaining,true);
            }

            internal void Finish(long length)
            {
                while(More)Consume(Remaining,false);
                Need(logical==(length+B-1)/B,"incomplete output mapping");
                ulong offset=0;
                foreach(var extent in result)
                {
                    plan.cancel.ThrowIfCancellationRequested();
                    ulong size=(ulong)extent.Count*B;
                    plan.rows.Add(new(Words((8UL<<60)|id,offset),Words(size,(ulong)extent.First,0)));
                    if(extent.First==0)
                    {
                        HoleBytes+=size;
                        offset+=size;
                        continue;
                    }
                    var owner=new byte[20];
                    W64(owner,0,(1UL<<60)|(uint)extent.Count);W64(owner,8,id);W32(owner,16,1);
                    Need(plan.refs.TryAdd(extent.First,new(Words((2UL<<60)|(uint)extent.First),owner)),
                        "new extent alias");
                    offset+=size;
                }
                Need(offset==(ulong)logical*B,"output byte count");
            }
        }

        DeferredRun[] Retirements()
        {
            var all=source.objects.Where(n=>n!=source.Volume.SnapshotTree)
                .Select(n=>new Extent(n,1)).Concat(removed).OrderBy(r=>r.First);
            var merged=new List<Extent>();
            foreach(var r in all)
            {
                cancel.ThrowIfCancellationRequested();
                Need(source.allocation.Ordinary(r.First,r.Count) &&
                    (merged.Count==0 || merged[^1].First+merged[^1].Count<=r.First),"duplicate or invalid release");
                AppendRun(merged,r.First,r.Count);
            }
            return merged.Select(r=>new DeferredRun(xid,r.First,r.Count)).ToArray();
        }
    }
}
