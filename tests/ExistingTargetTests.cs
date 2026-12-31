using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Target=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication.Target;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class ExistingStore(byte[] seed)
    {
        internal readonly byte[] Bytes=seed.ToArray();
        internal readonly List<(Stage Stage,int Block)> Writes=[];
        internal readonly List<Stage> Flushes=[];
        internal Action<Stage>? OnFlush;
        internal Func<Stage,int,int>? OnRead,OnWrite;

        internal Target Start(ExistingVolume initial)=>
            new(initial,Bytes.Length,Write,Flush,Read);
        int Read(Stage stage,long at,Span<byte> data)
        {
            int n=OnRead?.Invoke(stage,data.Length)??data.Length;
            if(n>=0)Bytes.AsSpan((int)at,n).CopyTo(data);
            return Math.Abs(n);
        }
        int Write(Stage stage,long at,ReadOnlySpan<byte> data)
        {
            Require(at%4096==0 && data.Length==4096 && (at==0)==(stage==Stage.Clean),
                "exact aligned transfer");
            int n=OnWrite?.Invoke(stage,data.Length)??data.Length;
            Writes.Add((stage,(int)(at/4096)));
            data[..n].CopyTo(Bytes.AsSpan((int)at));
            return n;
        }
        void Flush(Stage stage)
        {
            Flushes.Add(stage);
            OnFlush?.Invoke(stage);
        }
    }

    public static void ExistingTargetTests()
    {
        int start=count;
        var order=Enum.GetValues<Stage>().Where(s=>s is >Stage.Blank and <Stage.Clean).ToArray();
        foreach(bool fold in new[]{false,true})
        {
            var seed=ExistingFixture(fold);
            var model=new ExistingVolume(seed);
            var store=new ExistingStore(seed);
            var target=store.Start(model);
            var history=new Dictionary<ulong,byte[]>{{4,Contents(model.View,"dir/file")}};
            for(int i=5;i<=26;i++)
            {
                byte[] data=ExistingBody(i,ExistingLength(i));
                var change=new Publication(new(model,20,data,ExistingStamp+(ulong)i*1000));
                store.Writes.Clear();
                store.Flushes.Clear();
                target.Advance(change);
                model=change.Verified;
                var writes=order.SelectMany(s=>change.Pages(s).Select(at=>(s,at)));
                Require(store.Writes.SequenceEqual(writes) && store.Flushes.SequenceEqual(order),
                    "every proposed transfer and barrier before clean");
                Require(store.Bytes.AsSpan(0,4096).SequenceEqual(seed.AsSpan(0,4096)) &&
                    store.Bytes.AsSpan(4096).SequenceEqual(change.Snapshot(Stage.Clean).AsSpan(4096)),
                    "only primary deferred");
                history[(ulong)i]=data;
                PublishedHistory(store.Bytes,(ulong)i,history,["hardlink","dir/file"]);
                history.Remove((ulong)i-1);
            }
            int before=store.Writes.Count;
            target.Inspect(model);
            target.Finish(model);
            target.VerifyFinished(model);
            Require(store.Writes.Count==before+1 && store.Writes[^1]==(Stage.Clean,0) &&
                store.Flushes[^1]==Stage.Clean && new ExistingVolume(store.Bytes).Digest==model.Digest,
                "one clean primary on drain");
            Reject<InvalidDataException>(()=>target.Finish(model),"no repeated drain");
            Require(ExistingFixture(fold).AsSpan().SequenceEqual(seed),"source not written");
        }

        var source=ExistingFixture(true);
        var first=new ExistingVolume(source);
        var next=new Publication(new(first,20,ExistingBody(5,8193),ExistingStamp));
        var unmodified=new ExistingStore(source);
        var same=unmodified.Start(first);
        same.Finish(first);
        same.VerifyFinished(first);
        Require(unmodified.Writes.Count==0 && unmodified.Flushes.Count==0,"no-op drain");
        unmodified.Bytes[^1]^=42;
        Reject<InvalidDataException>(()=>same.VerifyFinished(first),"post-drain drift");
        Reject<InvalidDataException>(()=>unmodified.Start(first),"damaged opening copy");

        void Fail<T>(Action<ExistingStore,Target,CancellationTokenSource> inject,
            bool clean=false,bool inspect=false) where T:Exception
        {
            using var stop=new CancellationTokenSource();
            var store=new ExistingStore(source);
            var target=store.Start(first);
            if(clean)target.Advance(next);
            inject(store,target,stop);
            Reject<T>(()=>
            {
                if(clean)target.Finish(next.Verified,stop.Token);
                else if(inspect)target.Inspect(first,stop.Token);
                else target.Advance(next,stop.Token);
            },"target fault");
            int total=store.Writes.Count;
            Reject<InvalidDataException>(()=>target.Inspect(clean?next.Verified:first),"permanent failure");
            Require(store.Writes.Count==total && (clean || !store.Writes.Any(w=>w.Block==0)),
                "no retry or early primary");
        }

        foreach(var stage in order.Append(Stage.Clean))
        {
            bool clean=stage==Stage.Clean;
            Fail<IOException>((s,_,_)=>s.OnFlush=t=>
            {
                if(t==stage)throw new IOException("flush fault");
            },clean);
            if(next.Pages(stage).Length==0)continue;
            Fail<IOException>((s,_,_)=>s.OnWrite=(t,n)=>t==stage?n-1:n,clean);
            Fail<EndOfStreamException>((s,_,_)=>s.OnRead=(t,n)=>t==stage?n-1:n,clean);
            Fail<InvalidDataException>((s,_,_)=>s.OnFlush=t=>
            {
                if(t==stage)s.Bytes[next.Pages(t)[0]*4096+43]^=1;
            },clean);
        }
        Fail<InvalidDataException>((s,_,_)=>s.OnRead=(_,n)=>-n);
        Fail<InvalidDataException>((s,_,_)=>s.Bytes[^1]^=1,inspect:true);
        Fail<InvalidDataException>((s,_,_)=>s.OnFlush=t=>
        {
            if(t==Stage.Map)s.Bytes[next.Pages(Stage.Checkpoint).Single()*4096+15]^=1;
            if(t==Stage.Checkpoint)throw new Exception("attempted to overwrite changed page");
        });
        Fail<InvalidDataException>((s,_,_)=>s.OnFlush=t=>
        {
            if(t==Stage.Checkpoint)s.Bytes[^1]^=1;
        });
        Fail<InvalidDataException>((s,target,_)=>s.OnFlush=t=>
        {
            if(t==Stage.Payload)Reject<InvalidDataException>(()=>target.Inspect(first),"nested access");
            if(t>Stage.Payload)throw new Exception("continued after nested access");
        });
        Fail<OperationCanceledException>((s,_,stop)=>s.OnFlush=t=>
        {
            if(t==Stage.Objects)stop.Cancel();
            if(t>Stage.Objects)throw new Exception("continued after cancellation");
        });
        var stale=new ExistingStore(source);
        var other=stale.Start(new ExistingVolume(source));
        Reject<InvalidDataException>(()=>other.Advance(next),"different source object");
        Require(stale.Writes.Count==0,"identity checked before transfer");
        var repeated=stale.Start(first);
        repeated.Advance(next);
        Reject<InvalidDataException>(()=>repeated.Advance(next),"stale publication");
        Console.WriteLine($"PASS  {count-start} staged existing-volume checks");
    }
}
