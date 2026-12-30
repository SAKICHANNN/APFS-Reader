using Apfs.Core;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal delegate int ChunkWrite(PublicationStage stage,long offset,ReadOnlySpan<byte> source);
internal delegate int ChunkRead(PublicationStage stage,long offset,Span<byte> destination);

// One synthetic staging target, one attempt. The caller binds the immutable
// providers and destination, verifies the entire predecessor and transaction
// before Apply, and independently verifies the final target after success.
// No path, handle, retry or entry point for an arbitrary write.
internal sealed class ChunkSink(long length,ChunkWrite write,Action<PublicationStage> flush,ChunkRead read,
    bool keepPrimary=false)
{
    const int B=ChunkLayout.BlockSize,Window=ChunkPayload.Window;
    int state;
    readonly record struct Range(long Offset,long Size,ChunkPageExtent? Body=null);
    sealed record Batch(PublicationStage Stage,Range[] Ranges);

    internal long Apply(ChunkLayout g,IReadOnlyList<ChunkFrame> frames,ChunkRingPages ring,
        IReadOnlyList<ChunkPageExtent> extents,IReadOnlyDictionary<int,byte[]> objects,
        IReadOnlyDictionary<int,byte[]> space,ChunkPageView final,ReadOnlySpan<byte> fingerprints,
        CancellationToken cancel=default)
    {
        if(Interlocked.CompareExchange(ref state,1,0)!=0)
        {
            Interlocked.Exchange(ref state,2);
            throw new InvalidOperationException("Staging target already used.");
        }
        try
        {
            Ready(cancel);
            ArgumentNullException.ThrowIfNull(write);
            ArgumentNullException.ThrowIfNull(flush);
            ArgumentNullException.ThrowIfNull(read);
            ArgumentNullException.ThrowIfNull(g);
            ArgumentNullException.ThrowIfNull(frames);
            ArgumentNullException.ThrowIfNull(ring);
            ArgumentNullException.ThrowIfNull(extents);
            ArgumentNullException.ThrowIfNull(final);
            Need(length==g.Length && length==final.Length,"target size");
            var batches=Plan(g,frames,ring,extents,objects,space,final,cancel);
            Need(fingerprints.Length==batches.Single(b=>b.Stage==PublicationStage.Payload).Ranges
                .Sum(r=>ChunkPayload.Size(r.Body!.Length)),"payload fingerprint count");
            var buffer=new byte[2*Window];
            try
            {
                long bytes=0;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach(var batch in batches)
                {
                    // An open native session keeps the checked block zero
                    // until the final drain. The checkpoint itself is durable
                    // and read back before returning in either mode.
                    if(keepPrimary && batch.Stage==PublicationStage.Clean)break;
                    Transfer(batch,final,buffer,hash,false,fingerprints,cancel);
                    var sent=hash.GetHashAndReset();
                    Ready(cancel);
                    flush(batch.Stage); // Even empty Retired and Payload batches are barriers.
                    Ready(cancel);
                    Transfer(batch,final,buffer,hash,true,fingerprints,cancel);
                    Need(sent.AsSpan().SequenceEqual(hash.GetHashAndReset()),"stage changed across flush");
                    bytes+=batch.Ranges.Sum(r=>r.Size);
                }
                Ready(cancel);
                return bytes;
            }
            finally{Array.Clear(buffer);}
        }
        finally{Interlocked.Exchange(ref state,2);}
    }

    void Ready(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(Volatile.Read(ref state)!=1)throw new InvalidOperationException("Staging target reentered.");
    }

    // The descriptor and allocation checks also validate the eight-frame
    // window, six-slot positions, pool rotation and retained generations.
    static Batch[] Plan(ChunkLayout g,IReadOnlyList<ChunkFrame> frames,ChunkRingPages ring,
        IReadOnlyList<ChunkPageExtent> extents,IReadOnlyDictionary<int,byte[]> objects,
        IReadOnlyDictionary<int,byte[]> space,ChunkPageView final,CancellationToken cancel)
    {
        int count=frames.Count,n=extents.Count;
        Need(count is >=2 and <=8 && n is >=0 and <=1536,"frame or extent count");
        var history=new ChunkFrame[count];
        for(int i=0;i<count;i++)history[i]=frames[i];
        var f=history[^1];
        long xid=f.Xid;
        byte[] Read(int block)
        {
            cancel.ThrowIfCancellationRequested();
            return final.Page(block);
        }
        ChunkRing.Verify(g,Read,history);
        ChunkSpace.Verify(g,Read,history);
        var bodies=new Range[n];
        int cursor=f.Start;
        for(int i=0;i<n;i++)
        {
            var e=extents[i]??throw new InvalidDataException("Null staged extent.");
            Need(e.Block==cursor && e.Read!=null && e.Length>0 && e.Length<=(long)(f.End-cursor-7)*B,
                "noncompact or oversized payload");
            int pages=(int)((e.Length+B-1)/B);
            bodies[i]=new(g.Offset(cursor),(long)pages*B,e);
            cursor+=pages;
        }
        CheckCatalog(f,final,bodies,cursor,cancel);

        // The space writer packs one bitmap for each distinct occupied
        // chunk in the three visible frames, including reserved chunk zero.
        var chunks=new HashSet<int>{0};
        foreach(var row in history.TakeLast(3))
            for(int i=row.Start/ChunkLayout.ChunkSize;i<=(row.End-1)/ChunkLayout.ChunkSize;i++)chunks.Add(i);

        Range Pages(int block,int pages=1)=>new(g.Offset(block),(long)pages*B);
        var scratch=new byte[B];
        Batch Match(PublicationStage stage,IReadOnlyDictionary<int,byte[]> supplied,params Range[] ranges)
        {
            ArgumentNullException.ThrowIfNull(supplied);
            Need(supplied.Count==ranges.Sum(r=>r.Size/B),"wrong page count in "+stage);
            foreach(var range in ranges)
            for(long at=range.Offset;at<range.Offset+range.Size;at+=B)
            {
                cancel.ThrowIfCancellationRequested();
                int block=(int)(at/B);
                final.Read(at,scratch);
                if(!supplied.TryGetValue(block,out var page) || !scratch.AsSpan().SequenceEqual(page))
                    throw new InvalidDataException($"Staged {stage} block {block} differs from final view.");
            }
            // Only canonical ranges survive the callback boundary. Apply
            // reads immutable overlay copies, never caller-owned page arrays.
            return new(stage,ranges);
        }

        Batch[] batches=[
            Match(PublicationStage.Retired,ring.Retired,xid<4?[]:[Pages(g.Nx(xid-3))]),
            new(PublicationStage.Payload,bodies),
            Match(PublicationStage.Objects,objects,Pages(cursor,f.End-cursor)),
            Match(PublicationStage.Space,space,Pages(g.Data(xid),4),Pages(g.Slot(xid)),Pages(g.PoolStart(xid),g.Cibs+chunks.Count)),
            Match(PublicationStage.Map,ring.Map,Pages(g.Map(xid))),
            Match(PublicationStage.Checkpoint,ring.Checkpoint,Pages(g.Nx(xid))),
            Match(PublicationStage.Clean,ring.Clean,Pages(0))];
        long end=0;
        foreach(var run in batches.SelectMany(b=>b.Ranges).OrderBy(r=>r.Offset))
        {
            Need(run.Offset>=end && run.Size>0 && run.Size<=g.Length-run.Offset,"overlap or invalid stage range");
            end=run.Offset+run.Size;
        }
        return batches;
    }

    // The byte length cannot be recovered from aligned ranges alone. Match
    // the active catalog too, even when an incorrect EOF falls in zeroes.
    static void CheckCatalog(ChunkFrame frame,ChunkPageView final,Range[] bodies,int root,CancellationToken cancel)
    {
        var box=new Container(final,cancel);
        Need(box.Latest.Xid==(ulong)frame.Xid,"wrong latest version");
        var view=box.Inspect(box.Latest,cancel);
        Need(view.Volumes.Count==1,"volume count");
        var tree=view.Read(view.Volumes.Single(),cancel);
        Need(!tree.Partial && tree.Log.IsEmpty && tree.Volume.Block==frame.End-3 &&
            tree.Volume.ExtentTree==root+tree.Stats.TreePages && tree.Allocations.Complete &&
            tree.Allocations.Records==bodies.Length,"object suffix or extent count");
        int index=0;
        foreach(var file in tree.Root.Descendants().Where(e=>!e.IsFolder && e.Length!=0).OrderBy(e=>e.ObjectId))
        {
            cancel.ThrowIfCancellationRequested();
            Need(index<bodies.Length,"missing staged file");
            var run=bodies[index++];
            Need(file.Readable && file.Length==run.Body!.Length && file.Data is ExtentData data &&
                data.Parts is [var part] && part.Logical==0 && part.Count==run.Size && part.Physical==run.Offset,
                "payload does not match active file");
        }
        Need(index==bodies.Length,"unexpected staged file");
    }

    void Transfer(Batch batch,ChunkPageView final,byte[] buffer,IncrementalHash hash,bool verify,
        ReadOnlySpan<byte> fingerprints,CancellationToken cancel)
    {
        int index=0;
        foreach(var run in batch.Ranges)
        for(long at=0;at<run.Size;)
        {
            Ready(cancel);
            int size=(int)Math.Min(Window,run.Size-at);
            long offset=run.Offset+at;
            var expected=buffer.AsSpan(0,size);
            var other=buffer.AsSpan(Window,size);
            final.Read(offset,expected);
            Ready(cancel);
            if(verify || run.Body!=null)
            {
                // Never let a lying short reader match stale buffer contents.
                ChunkVerify.PrepareReadback(expected,other);
                if(verify)
                {
                    if(read(batch.Stage,offset,other)!=size)
                        throw new EndOfStreamException($"Short {batch.Stage} readback at {offset}.");
                }
                else
                {
                    var body=run.Body!;
                    int count=(int)Math.Min(size,body.Length-at);
                    ChunkPayload.Check(fingerprints,index++,expected[..count]);
                    if(body.Read(at,other[..count])!=count)
                        throw new EndOfStreamException($"Short staged payload at {offset}.");
                    other[count..].Clear();
                }
                Ready(cancel);
                if(!expected.SequenceEqual(other))
                    throw new InvalidDataException($"Staged {batch.Stage} mismatch at {offset}.");
            }
            hash.AppendData(expected);
            if(!verify)
            {
                Ready(cancel);
                if(write(batch.Stage,offset,expected)!=size)
                    throw new IOException($"Short {batch.Stage} write at {offset}.");
                Ready(cancel);
            }
            at+=size;
        }
    }

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS staging: "+reason);
    }
}
