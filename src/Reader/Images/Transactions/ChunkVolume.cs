using Apfs.Core;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Compiles only changes to an internally generated, initially empty image.
// No caller-provided image, path or device can become a starting state.
// Each successor owns its view and at most three selectable catalogs. The
// caller keeps providers immutable and alive for *all* remaining view ranges.
internal sealed partial class ChunkVolume:IDisposable
{
    const int B=ChunkLayout.BlockSize;
    sealed record Identity(ChunkLayout Layout,Guid Container,Guid Volume,string Label,ulong Created);
    sealed record Delta(object Parent,ChunkRingPages Ring,Dictionary<int,byte[]> Objects,SortedDictionary<int,byte[]> Space);
    readonly Identity identity;
    readonly ChunkFrame[] frames;
    readonly ChunkCatalog[] states;
    readonly Delta? delta;
    readonly Dictionary<long,byte[]> fingerprints=[];
    internal ChunkPageView View {get;}
    internal ChunkVerification Verification {get;}
    // Tokens bind one generation only, without retaining a parent chain.
    internal object VersionToken {get;}=new();
    internal bool Follows(object token)=>delta!=null && ReferenceEquals(delta.Parent,token) &&
        Verification.Mode==ChunkReadMode.Full;
    internal ulong Modified=>states.Length==0?identity.Created:states[^1].Modified;
    internal long Xid=>frames[^1].Xid;
    internal ulong NextObjectId=>states.Length==0?16:states[^1].NextObjectId;
    internal ChunkLayout Layout=>identity.Layout;

    ChunkVolume(Identity identity,ChunkFrame[] frames,ChunkCatalog[] states,Delta? delta,
        ChunkPageView view,ChunkReadMode mode,CancellationToken cancel,ChunkVolume? prior=null)
    {
        this.identity=identity;
        this.frames=frames;
        this.states=states;
        this.delta=delta;
        View=view;
        try
        {
            // A changed provider must not be accepted as both the expected
            // bytes and the actual ones, even after a later edit removes it.
            Verification=Inspect(view,mode,cancel,(xid,hashes)=>
            {
                if(prior!=null && xid<Xid)
                {
                    prior.CheckPayload(xid,hashes);
                    hashes=prior.fingerprints[xid];
                }
                fingerprints.Add(xid,hashes);
            });
            cancel.ThrowIfCancellationRequested();
        }
        catch{view.Dispose();throw;}
    }

    internal static ChunkVolume Create(int mib,Guid container,Guid volume,string label,ulong created,
        CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        var g=ChunkLayout.For(mib);
        var id=new Identity(g,container,volume,label,created);
        ChunkFrame[] frames=[new(1,g.Catalog,g.First)];
        return new(id,frames,[],null,ChunkPageView.Blank(g,container,volume,label,created),ChunkReadMode.Full,cancel);
    }

    void CheckPayload(long xid,byte[] hashes)
    {
        Need(fingerprints.TryGetValue(xid,out var expected) && hashes.AsSpan().SequenceEqual(expected),
            "changed checkpoint payload");
    }

    internal ChunkVerification Verify(ISource source,ChunkReadMode mode=ChunkReadMode.Full,
        CancellationToken cancel=default)=>
        Inspect(source,mode,cancel,Verification.Mode==ChunkReadMode.Full?CheckPayload:null);

    ChunkVerification Inspect(ISource source,ChunkReadMode mode,CancellationToken cancel,
        Action<long,byte[]>? record)
    {
        cancel.ThrowIfCancellationRequested();
        byte[] Read(int block)
        {
            cancel.ThrowIfCancellationRequested();
            var bytes=new byte[B];
            source.Read(Layout.Offset(block),bytes);
            return bytes;
        }
        Need(source.Length==Layout.Length && Enum.IsDefined(mode),"source length or mode");
        ChunkRing.Verify(Layout,Read,frames);
        ChunkSpace.Verify(Layout,Read,frames);
        return ChunkVerify.Verify(Layout,source,identity.Container,identity.Volume,identity.Label,
            identity.Created,states,mode,cancel,record);
    }

    // A sampled transaction is usable only for logical boundary tests. It
    // cannot be sent to a sink or serve as an ancestor of a full transaction.
    internal ChunkVolume Next(ulong modified,IReadOnlyList<ChunkItem> items,
        ChunkReadMode mode=ChunkReadMode.Full,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Need(Enum.IsDefined(mode) && (mode==ChunkReadMode.Sample || Verification.Mode==ChunkReadMode.Full),
            "cannot promote sampled transaction");
        var g=Layout;
        long xid=checked(Xid+1);
        var state=ChunkCatalog.Build(g,xid,identity.Created,modified,states.LastOrDefault(),items);
        var encoded=EncodeMain(g,state,frames[^1].End,View.Page,U64(View.Page(0),88),cancel);
        var objects=encoded.Objects;
        int first=g.VolumeStart(xid),cursor=encoded.End;

        var history=frames.Append(new ChunkFrame(xid,first,cursor)).TakeLast(8).ToArray();
        var catalogs=states.Append(state).TakeLast(ChunkLayout.Retained).ToArray();
        byte[] Read(int at)=>objects.TryGetValue(at,out var p)?p:View.Page(at);
        var space=ChunkSpace.Build(g,Read,history);
        var ring=ChunkRing.Build(g,Read,history,encoded.NextOid);
        var pages=new Dictionary<int,byte[]>(objects);
        foreach(var group in new[]{ring.Retired,space,ring.Map,ring.Checkpoint,ring.Clean})
            foreach(var pair in group)pages.Add(pair.Key,pair.Value);
        cancel.ThrowIfCancellationRequested();
        return new(identity,history,catalogs,new(VersionToken,ring,objects,space),View.Overlay(pages,state.Extents),mode,cancel,this);
    }

    // Only use this compiler with canonical blank templates or a previous
    // fully checked main slot. Both publication and read-only reconstruction
    // reproduce the same page layout and virtual object ID sequence.
    sealed record Main(int End,ulong NextOid,Dictionary<int,byte[]> Objects);
    static Main EncodeMain(ChunkLayout g,ChunkCatalog state,int prior,Func<int,byte[]> copy,
        ulong firstOid,CancellationToken cancel)
    {
        long xid=state.Xid;
        var catalog=state.Catalog;
        int first=g.VolumeStart(xid),dataEnd=checked(first+(int)catalog.DataBlocks),cursor=dataEnd;
        var objects=new Dictionary<int,byte[]>();
        ulong nextOid=firstOid;
        int Reserve(int count)
        {
            cancel.ThrowIfCancellationRequested();
            Need(count>0 && count<=first+g.VolumeWidth-cursor &&
                count<=dataEnd+state.Items.Count+16-cursor,"metadata quota");
            int start=cursor;
            cursor+=count;
            return start;
        }
        int Tree(ImageTreeKind kind,IEnumerable<ImageTreeRecord> rows,out ulong[] ids)
        {
            var plan=ImageTree.Plan(kind,rows);
            int start=Reserve(plan.PageCount);
            ids=new ulong[plan.PageCount];
            for(int i=0;i<ids.Length;i++)
                ids[i]=kind==ImageTreeKind.Catalog?(i==0?1027UL:checked(nextOid++)):(ulong)(start+i);
            var pages=plan.Encode((ulong)xid,ids);
            var actual=ImageTree.Decode(kind,ids[0],(ulong)xid,pages).Records;
            var expected=plan.Records;
            Need(pages.Count==ids.Length && actual.Length==expected.Length && actual.Zip(expected).All(p=>
                p.First.Key.AsSpan().SequenceEqual(p.Second.Key) &&
                p.First.Value.AsSpan().SequenceEqual(p.Second.Value)),"tree roundtrip");
            for(int i=0;i<ids.Length;i++)objects.Add(start+i,pages[ids[i]]);
            return start;
        }
        ImageTreeRecord MapEntry(ulong oid,int block)
        {
            var key=new byte[16];
            var value=new byte[16];
            Put(key,0,oid);
            Put(key,8,(ulong)xid);
            WriteInt32LittleEndian(value.AsSpan(4),B);
            Put(value,8,(ulong)block);
            return new(key,value);
        }
        int Map(int from,IEnumerable<ImageTreeRecord> rows)
        {
            int root=Tree(ImageTreeKind.ObjectMap,rows,out _);
            int at=Reserve(1);
            var p=copy(from);
            Put(p,8,(ulong)at);
            Put(p,16,(ulong)xid);
            Put(p,48,(ulong)root);
            Seal(p);
            objects.Add(at,p);
            return at;
        }
        int fs=Tree(ImageTreeKind.Catalog,catalog.Records,out var ids);
        int refs=Tree(ImageTreeKind.ExtentRef,catalog.Extents,out _);
        int map=Map(prior-4,ids.Select((oid,i)=>MapEntry(oid,fs+i)));
        int header=Reserve(1);
        var volume=copy(prior-3);
        UpdateVolume(volume,state,map,refs,header-first);
        objects.Add(header,volume);
        int containerMap=Map(prior-1,[MapEntry(1026,header)]);
        Need(containerMap==cursor-1 && cursor==header+3 && cursor-dataEnd==objects.Count &&
            map==header-1 && g.InMainArea(first,cursor-first),"unexpected main allocation");
        return new(cursor,nextOid,objects);
    }

    // Callers must start with an exact, exclusive copy of this transaction's
    // predecessor and discard it on any error. Apply verifies the changed
    // windows. Verify on the resulting target is a separate mandatory check.
    internal long Apply(ChunkSink sink,CancellationToken cancel=default)
    {
        if(delta==null || Verification.Mode!=ChunkReadMode.Full)
            throw new InvalidOperationException("No fully checked delta.");
        return sink.Apply(Layout,frames,delta.Ring,states[^1].Extents,delta.Objects,delta.Space,View,
            fingerprints[Xid],cancel);
    }

    static void UpdateVolume(byte[] p,ChunkCatalog state,int map,int refs,int used)
    {
        ulong added=(ulong)used,removed=checked(U64(p,88)-1);
        Put(p,16,(ulong)state.Xid);
        Put(p,64,state.Modified+2);
        Put(p,88,added+1);
        Put(p,128,(ulong)map);
        Put(p,144,(ulong)refs);
        Put(p,176,state.NextObjectId);
        Put(p,184,state.Catalog.Files);
        Put(p,192,state.Catalog.Directories);
        Put(p,224,checked(U64(p,224)+added));
        Put(p,232,checked(U64(p,232)+removed));
        Put(p,256,state.Modified);
        p.AsSpan(320,7*48).CopyTo(p.AsSpan(368));
        p.AsSpan(320,32).Clear();
        "APFS Reader"u8.CopyTo(p.AsSpan(320));
        Put(p,352,state.Modified+1);
        Put(p,360,(ulong)state.Xid);
        Seal(p);
    }

    static void Seal(Span<byte> page)
    {
        const ulong m=uint.MaxValue;
        ulong a=0,b=0;
        for(int i=8;i<B;i+=4)
        {
            a+=ReadUInt32LittleEndian(page[i..]);
            b+=a;
        }
        ulong lo=m-(a+b)%m;
        Put(page,0,lo|((m-(a+lo)%m)<<32));
    }

    static ulong U64(ReadOnlySpan<byte> p,int at)=>ReadUInt64LittleEndian(p[at..]);
    static void Put(Span<byte> p,int at,ulong v)=>WriteUInt64LittleEndian(p[at..],v);
    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS multi-chunk volume: "+reason);
    }

    public void Dispose()=>View.Dispose();
}
