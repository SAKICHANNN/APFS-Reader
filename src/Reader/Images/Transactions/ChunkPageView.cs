using Apfs.Core;
using Apfs.Reader.Images;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

// The provider must be immutable and available for the lifetime of every
// view retaining any part of its extent. Offsets are relative to the original
// body, including after a later overlay splits it into disjoint ranges.
internal delegate int ChunkPageRead(long offset,Span<byte> destination);
internal sealed record ChunkPageExtent(int Block,long Length,ChunkPageRead Read)
{
    internal static ChunkPageExtent Zero(int block,long bytes)=>new(block,bytes,
        static (_,dest)=>{dest.Clear();return dest.Length;});
}

// Immutable sparse snapshots. No caller-supplied ISource, path or device.
// The flat index retains only visible pieces, never the preceding view.
internal sealed class ChunkPageView:ISource
{
    const int B=4096;
    readonly object gate=new();
    readonly record struct Run(long Start,long End,byte[]? Bytes,ChunkPageExtent? Body);

    // Each live view owns one reference. Only the canonical empty FreshImage
    // is shared, so releasing any ancestor cannot close a descendant's source.
    sealed class Root(FreshImage source)
    {
        internal readonly FreshImage Image=source;
        int references=1;
        internal void AddRef()=>Interlocked.Increment(ref references);
        internal void Release()
        {
            if(Interlocked.Decrement(ref references)==0)Image.Dispose();
        }
    }

    Root? root;
    Run[] runs;
    bool failed,reading;
    public long Length {get;}
    internal bool Failed {get{lock(gate)return failed;}}
    internal int RangeCount {get{lock(gate)return runs.Length;}}

    ChunkPageView(Root root,Run[] runs)
    {
        this.root=root;
        this.runs=runs;
        Length=root.Image.Length;
    }

    internal static ChunkPageView Blank(int mib,Guid container,Guid volume,string label,ulong created)
    {
        var image=new FreshImage(mib,container,volume,label,created,[],
            static (_,_,_)=>throw new InvalidDataException("Unexpected payload in a blank image."));
        return new(new Root(image),[]);
    }

    internal static ChunkPageView Blank(ChunkLayout layout,Guid container,Guid volume,string label,ulong created)
    {
        var blank=Blank(layout.MiB,container,volume,label,created);
        try
        {
            layout.ValidateBlank(blank.Ready().Image);
            return blank;
        }
        catch{blank.Dispose();throw;}
    }

    Root Ready()
    {
        ObjectDisposedException.ThrowIf(root==null,this);
        if(failed)throw new InvalidDataException("Cannot reuse a failed page view.");
        return root;
    }

    // A batch is unordered and must not overlap itself, including each
    // extent's zero-padded final page. Later complete pages are unchanged.
    // Use an explicit Zero extent when the transaction must erase those too.
    internal ChunkPageView Overlay(IReadOnlyDictionary<int,byte[]> pages,IReadOnlyList<ChunkPageExtent>? extents=null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        lock(gate)
        {
            Ready();
            long count=(long)pages.Count+(extents?.Count??0);
            if(count<0 || count>Length/B)throw new InvalidDataException("Invalid overlay count.");
            var changes=new List<Run>();
            foreach(var (block,data) in pages)
            {
                long start=(long)block*B;
                if(start<0 || start>Length-B || data?.Length!=B || changes.Count>=count)
                    throw new InvalidDataException("Invalid overlay page.");
                changes.Add(new(start,start+B,data,null));
            }
            if(extents!=null)
            foreach(var body in extents)
            {
                if(body?.Read==null || body.Block<0 || body.Length<=0 || changes.Count>=count)
                    throw new InvalidDataException("Invalid overlay body.");
                long start=(long)body.Block*B;
                if(body.Length>Length-start)throw new InvalidDataException("Overlay extent outside volume.");
                changes.Add(new(start,start+(body.Length+B-1)/B*B,null,body));
            }
            if(changes.Count!=count)throw new InvalidDataException("Unstable overlay input.");
            changes.Sort(static (a,b)=>a.Start.CompareTo(b.Start));
            for(int i=1;i<changes.Count;i++)
                if(changes[i].Start<changes[i-1].End)throw new InvalidDataException("Overlapping overlay ranges.");
            for(int i=0;i<changes.Count;i++)
                if(changes[i].Bytes is {} data)changes[i]=changes[i] with {Bytes=data.ToArray()};

            var owner=Ready();
            var next=new ChunkPageView(owner,Merge(changes));
            owner.AddRef();
            return next;
        }
    }

    Run[] Merge(List<Run> changes)
    {
        if(changes.Count==0)return runs;
        var result=new List<Run>();
        int i=0;
        foreach(var old in runs)
        {
            long pos=old.Start;
            while(i<changes.Count && changes[i].Start<old.End)
            {
                var update=changes[i];
                if(pos<update.Start)result.Add(old with {Start=pos,End=update.Start});
                // An update spanning several old ranges is emitted only once,
                // when its right edge has been reached.
                if(update.End>old.End){pos=old.End;break;}
                result.Add(update);
                pos=Math.Max(pos,update.End);
                i++;
            }
            if(pos<old.End)result.Add(old with {Start=pos});
        }
        while(i<changes.Count)result.Add(changes[i++]);
        return result.ToArray();
    }

    int FirstAfter(long offset)
    {
        int lo=0,hi=runs.Length;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(runs[mid].End<=offset)lo=mid+1;
            else hi=mid;
        }
        return lo;
    }

    public void Read(long offset,Span<byte> destination)
    {
        lock(gate)
        {
            try
            {
                var owner=Ready();
                if(reading)throw new InvalidOperationException("Recursive page read.");
                if(offset<0 || offset>Length-destination.Length)throw new ArgumentOutOfRangeException(nameof(offset));
                reading=true;
                try{ReadRanges(owner.Image,offset,destination);}
                finally{reading=false;}
            }
            catch
            {
                failed=true;
                destination.Clear();
                throw;
            }
        }
    }

    void ReadRanges(FreshImage image,long at,Span<byte> tail)
    {
        int i=FirstAfter(at);
        while(!tail.IsEmpty)
        {
            int count;
            if(i==runs.Length || at<runs[i].Start)
            {
                count=i==runs.Length?tail.Length:(int)Math.Min(tail.Length,runs[i].Start-at);
                image.Read(at,tail[..count]);
            }
            else
            {
                var run=runs[i++];
                count=(int)Math.Min(tail.Length,run.End-at);
                if(run.Bytes is {} page)
                    page.AsSpan((int)(at-run.Start),count).CopyTo(tail);
                else
                {
                    var body=run.Body!;
                    long offset=at-(long)body.Block*B;
                    int data=(int)Math.Clamp(body.Length-offset,0,count);
                    if(data>0 && body.Read(offset,tail[..data])!=data)
                        throw new EndOfStreamException("Incomplete extent payload.");
                    Ready(); // A provider cannot hide a recursive failure or disposal.
                    tail[data..count].Clear();
                }
            }
            at+=count;
            tail=tail[count..];
        }
    }

    internal byte[] Page(int block)
    {
        var result=new byte[B];
        Read((long)block*B,result);
        return result;
    }

    // Cancellation between complete reads abandons just the hash pass.
    // A failure from a provider, including cancellation inside it, poisons
    // that view. Never cache a digest across independent verification passes.
    internal string Sha256(CancellationToken cancel=default,Action<long,long>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[1<<20];
        try
        {
            progress?.Invoke(0,Length);
            for(long pos=0;pos<Length;pos+=buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                var part=buffer.AsSpan(0,(int)Math.Min(Length-pos,buffer.Length));
                Read(pos,part);
                cancel.ThrowIfCancellationRequested();
                hash.AppendData(part);
                long end=pos+part.Length;
                if(end==Length || end%(16<<20)==0)progress?.Invoke(end,Length);
            }
            cancel.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally{buffer.AsSpan().Clear();}
    }

    public void Dispose()
    {
        lock(gate)
        {
            root?.Release();
            root=null;
            runs=[];
        }
    }
}
