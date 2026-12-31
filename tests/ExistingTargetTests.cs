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
        internal readonly List<(long At,int Bytes)> PayloadRuns=[],PayloadReads=[];
        internal Action<Stage>? OnFlush;
        internal Func<Stage,int,int>? OnRead,OnWrite;

        internal Target Start(ExistingVolume initial)=>
            new(initial,Bytes.Length,Write,Flush,Read);
        internal int Read(Stage stage,long at,Span<byte> data)
        {
            if(stage==Stage.Payload)PayloadReads.Add((at,data.Length));
            int n=OnRead?.Invoke(stage,data.Length)??data.Length;
            if(n>=0)Bytes.AsSpan((int)at,n).CopyTo(data);
            return Math.Abs(n);
        }
        internal int Write(Stage stage,long at,ReadOnlySpan<byte> data)
        {
            Require(at%4096==0 && data.Length>0 && data.Length%4096==0 && (at==0)==(stage==Stage.Clean) &&
                (stage==Stage.Payload?at%(1<<20)+data.Length<=1<<20:data.Length==4096),"exact aligned transfer");
            if(stage==Stage.Payload)PayloadRuns.Add((at,data.Length));
            int n=OnWrite?.Invoke(stage,data.Length)??data.Length;
            for(int i=0;i<data.Length;i+=4096)Writes.Add((stage,(int)((at+i)/4096)));
            data[..n].CopyTo(Bytes.AsSpan((int)at));
            return n;
        }
        internal void Flush(Stage stage)
        {
            Flushes.Add(stage);
            OnFlush?.Invoke(stage);
        }
    }

    static void PayloadRuns(byte[] seed,ExistingVolume first)
    {
        var edit=new Publication(new(first,20,ExistingBody(93,2*MiB+337),ExistingStamp));
        var pages=edit.Pages(Stage.Payload);
        var expected=new List<(long At,int Bytes)>();
        foreach(int page in pages)
        {
            long at=page*4096L;
            if(expected.Count>0 && expected[^1].At+expected[^1].Bytes==at && at%MiB!=0)
                expected[^1]=(expected[^1].At,expected[^1].Bytes+4096);
            else expected.Add((at,4096));
        }
        Require(expected.Count>=3 && expected.Count*10<pages.Length && expected.Any(p=>p.Bytes==MiB),
            "more than one aligned transfer window");
        var ok=new ExistingStore(seed);
        var good=ok.Start(first);
        good.Advance(edit);
        good.Finish(edit.Verified);
        good.VerifyFinished(edit.Verified);
        Require(ok.PayloadRuns.SequenceEqual(expected) && ok.PayloadReads.SequenceEqual(expected.Concat(expected)) &&
            ok.Bytes.SequenceEqual(edit.Snapshot(Stage.Clean)),"old bytes and fresh post-barrier reads cover each run");

        int middle=expected.FindIndex(run=>run.Bytes==MiB);
        var chosen=expected[middle];
        void Fault<T>(int writes,bool flushed,Action<ExistingStore,CancellationTokenSource> inject) where T:Exception
        {
            var store=new ExistingStore(seed);
            using var cancel=new CancellationTokenSource();
            var target=store.Start(first);
            inject(store,cancel);
            Reject<T>(()=>target.Advance(edit,cancel.Token),"grouped transfer fault");
            Require(store.PayloadRuns.SequenceEqual(expected.Take(writes)) &&
                store.Flushes.Contains(Stage.Payload)==flushed && store.Flushes.All(s=>s<=Stage.Payload) &&
                !store.Writes.Any(w=>w.Stage>Stage.Payload) && store.Bytes.AsSpan(0,4096).SequenceEqual(seed.AsSpan(0,4096)),
                "no later run, metadata or primary after failure");
            Reject<InvalidDataException>(()=>target.Advance(edit),"failed transfer cannot restart");
        }

        Fault<EndOfStreamException>(middle,false,(s,_)=>s.OnRead=(stage,n)=>
            stage==Stage.Payload && s.PayloadReads.Count==middle+1?n-1:n);
        Fault<InvalidDataException>(middle,false,(s,_)=>s.OnRead=(stage,n)=>
            stage==Stage.Payload && s.PayloadReads.Count==middle+1?-n:n);
        Fault<IOException>(middle+1,false,(s,_)=>s.OnWrite=(stage,n)=>
            stage==Stage.Payload && s.PayloadRuns.Count==middle+1?n-1:n);
        Fault<OperationCanceledException>(middle+1,false,(s,stop)=>s.OnWrite=(stage,n)=>
        {
            if(stage==Stage.Payload && s.PayloadRuns.Count==middle+1)stop.Cancel();
            return n;
        });
        Fault<InvalidDataException>(expected.Count,true,(s,_)=>s.OnFlush=stage=>
        {
            if(stage==Stage.Payload)s.Bytes[chosen.At+chosen.Bytes-1]^=1;
        });
        Fault<EndOfStreamException>(expected.Count,true,(s,_)=>s.OnRead=(stage,n)=>
            stage==Stage.Payload && s.PayloadReads.Count==expected.Count+middle+1?n-1:n);
        Fault<InvalidDataException>(expected.Count,true,(s,_)=>s.OnRead=(stage,n)=>
            stage==Stage.Payload && s.PayloadReads.Count==expected.Count+middle+1?-n:n);
        Console.WriteLine($"RUNS  {pages.Length} payload pages in {expected.Count} transfers and two read passes");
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
            long seen=0;
            using var measured=System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);
            void Observe(long at,ReadOnlySpan<byte> bytes)
            {
                Require(at==seen && bytes.Length==Target.Window,"contiguous expected stream");
                measured.AppendData(bytes);
                seen+=bytes.Length;
            }
            target.Finish(model,measure:Observe);
            Require(seen==model.Length && Convert.ToHexString(measured.GetHashAndReset())==model.Digest,
                "clean comparison covers exactly the planned bytes");
            seen=0;
            target.VerifyFinished(model,measure:Observe);
            Require(seen==model.Length && Convert.ToHexString(measured.GetHashAndReset())==model.Digest,
                "release checks a second independent stream");
            Require(store.Writes.Count==before+1 && store.Writes[^1]==(Stage.Clean,0) &&
                store.Flushes[^1]==Stage.Clean && new ExistingVolume(store.Bytes).Digest==model.Digest,
                "one clean primary on drain");
            Reject<InvalidDataException>(()=>target.Finish(model),"no repeated drain");
            Require(ExistingFixture(fold).AsSpan().SequenceEqual(seed),"source not written");
        }

        var source=ExistingFixture(true);
        var first=new ExistingVolume(source);
        PayloadRuns(source,first);
        var next=new Publication(new(first,20,ExistingBody(5,8193),ExistingStamp));
        var unmodified=new ExistingStore(source);
        var same=unmodified.Start(first);
        same.Finish(first);
        same.VerifyFinished(first);
        Require(unmodified.Writes.Count==0 && unmodified.Flushes.Count==0,"no-op drain");
        unmodified.Bytes[^1]^=42;
        Reject<InvalidDataException>(()=>same.VerifyFinished(first),"post-drain drift");
        Reject<InvalidDataException>(()=>unmodified.Start(first),"damaged opening copy");

        foreach(bool release in new[]{false,true})
        {
            var damaged=new ExistingStore(source);
            var bound=damaged.Start(first);
            if(release)bound.Finish(first);
            long seen=0;
            void Damage(long at,ReadOnlySpan<byte> data)
            {
                Require(at==seen && data.SequenceEqual(source.AsSpan((int)at,data.Length)),"expected source bytes");
                seen+=data.Length;
                if(seen==source.Length)damaged.Bytes[^1]^=1;
            }
            if(release)Reject<InvalidDataException>(()=>bound.VerifyFinished(first,measure:Damage),"release tail drift");
            else Reject<InvalidDataException>(()=>bound.Finish(first,measure:Damage),"drain tail drift");
            Require(seen==first.Length,"damage after measuring the last planned byte");
            damaged.Bytes[^1]^=1;
            Reject<InvalidDataException>(()=>bound.VerifyFinished(first),"no retry after failed comparison");
        }
        var interrupted=new ExistingStore(source).Start(first);
        using(var stop=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>interrupted.Finish(first,stop.Token,
                (at,bytes)=>{if(at+bytes.Length==first.Length)stop.Cancel();}),"cancel during last measurement");
            Reject<InvalidDataException>(()=>interrupted.Finish(first),"measurement cancellation is final");
        }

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
