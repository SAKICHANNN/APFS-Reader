using Apfs.Core;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // One immutable base and the latest version of each modified page.
    // No parent chain. A new checkpoint shares previous private pages
    // without cloning every unchanged byte of a large image.
    sealed class Pages:ISource
    {
        readonly ISource basis;
        readonly Dictionary<int,byte[]> changed;
        public long Length=>basis.Length;
        internal Pages(ISource basis):this(basis,[]){}
        Pages(ISource basis,Dictionary<int,byte[]> changes)
        {
            this.basis=basis;
            changed=changes;
        }

        internal Pages Apply(List<(PublicationStage Stage,int At,byte[] Bytes)> writes,
            PublicationStage stage,PublicationStage from=PublicationStage.Blank)
        {
            var next=new Dictionary<int,byte[]>(changed);
            foreach(var write in writes)
            {
                if(write.Stage<from)continue;
                if(write.Stage>stage)break;
                // Only the consumed transaction owns these private arrays.
                // A later write can supersede a retired ring descriptor.
                next[write.At]=write.Bytes;
            }
            return new(basis,next);
        }

        internal ReadOnlySpan<byte> Page(int block)
        {
            Need((uint)block<(ulong)Length/B,"page bounds");
            if(changed.TryGetValue(block,out var bytes))return bytes;
            if(basis is Memory memory)return memory.Page(block);
            var result=new byte[B];
            basis.Read((long)block*B,result);
            return result;
        }

        public void Read(long at,Span<byte> target)
        {
            Bounds.Require(Length,at,target.Length);
            if(target.IsEmpty)return;
            int cursor=0;
            if(changed.Count!=0)
            {
                for(int i=checked((int)(at/B));(long)i*B<at+target.Length;i++)
                {
                    if(!changed.TryGetValue(i,out var bytes))continue;
                    long delta=(long)i*B-at;
                    int from=(int)Math.Max(delta,0),to=(int)Math.Min(delta+B,target.Length);
                    if(cursor<from)basis.Read(at+cursor,target[cursor..from]);
                    bytes.AsSpan((int)(from-delta),to-from).CopyTo(target[from..to]);
                    cursor=to;
                }
            }
            if(cursor<target.Length)basis.Read(at+cursor,target[cursor..]);
        }

        internal string Hash(CancellationToken cancel,Action<long,long>? progress=null,
            Action<long,ReadOnlySpan<byte>>? observe=null)
        {
            cancel.ThrowIfCancellationRequested();
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[observe==null?1<<20:CopyLayout.Unit];
            try
            {
                progress?.Invoke(0,Length);
                for(long at=0;at<Length;at+=buffer.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    var part=buffer.AsSpan(0,(int)Math.Min(buffer.Length,Length-at));
                    Read(at,part);
                    observe?.Invoke(at,part);
                    digest.AppendData(part);
                    long end=at+part.Length;
                    if(end==Length || end%(16<<20)==0)progress?.Invoke(end,Length);
                }
                cancel.ThrowIfCancellationRequested();
                return Convert.ToHexString(digest.GetHashAndReset());
            }
            finally{Array.Clear(buffer);}
        }

        internal byte[] ToArray()
        {
            Need(Length<=128L<<20,"use ranged reads for large images");
            var bytes=new byte[(int)Length];
            Read(0,bytes);
            return bytes;
        }

        // Readers borrow this view. The original owner controls its lifetime.
        public void Dispose(){}
    }
}
