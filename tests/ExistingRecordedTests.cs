using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class ChangeMemory(string name,List<string> events):Publication.IChangeStore
    {
        internal byte[] Bytes=[];
        internal Func<int,int>? OnAppend,OnRead;
        internal Action? OnFlush;
        internal bool Flushed,ReadBack;
        public long Length=>Bytes.Length;
        public int Append(ReadOnlySpan<byte> bytes)
        {
            events.Add(name+" append");
            Require(Length==0 && !Flushed,"single append");
            int n=OnAppend?.Invoke(bytes.Length)??bytes.Length;
            Bytes=bytes[..n].ToArray();
            return n;
        }
        public void Flush()
        {
            events.Add(name+" flush");
            OnFlush?.Invoke();
            Flushed=true;
        }
        public int Read(long at,Span<byte> bytes)
        {
            if(at==0 && !ReadBack)events.Add(name+" read");
            Require(Flushed && at>=0 && at+bytes.Length<=Length,"read after flush");
            int n=OnRead?.Invoke(bytes.Length)??bytes.Length;
            if(n>=0)Bytes.AsSpan((int)at,n).CopyTo(bytes);
            if(at+n==Length)ReadBack=true;
            return Math.Abs(n);
        }
    }

    static (byte[] Seed,Publication Operation) RecordedCase()
    {
        var initial=new ExistingVolume(HoleSource());
        var first=new Publication(new(initial,16,ExistingBody(51,7*Bs+243),ExistingStamp));
        byte[] seed=first.Snapshot(Stage.Clean);
        var next=new Publication(new(new ExistingVolume(seed),16,ExistingBody(52,141*Bs+37),ExistingStamp+1000));
        return (seed,next);
    }

    public static void ExistingRecorded()
    {
        int start=count,failures=0,recovered=0;
        var (seed,op)=RecordedCase();
        var original=seed.ToArray();
        byte[] final=op.Snapshot(Stage.Clean);
        var expected=op.Capture();
        var order=Enum.GetValues<Stage>().Skip(1).ToArray();
        Require(order.All(s=>op.Pages(s).Length!=0),"nonempty stages including retirement");
        var events=new List<string>();
        var data=new ExistingStore(seed);
        var log=new ChangeMemory("record",events);
        var pin=new ChangeMemory("pin",events);
        var target=new Publication.RecordedTarget(op);
        pin.OnAppend=n=>{Require(log.ReadBack,"record fully checked first");return n;};
        data.OnWrite=(s,n)=>
        {
            Require(log.ReadBack && pin.ReadBack,"both flushed and checked before any transfer");
            if(data.Writes.Count==0)events.Add("target");
            return n;
        };
        var saved=target.Apply(seed.Length,data.Write,data.Flush,data.Read,log,pin);
        Require(events.SequenceEqual(["record append","record flush","record read","pin append","pin flush","pin read","target"]),
            "stable storage ordering");
        Require(data.Flushes.SequenceEqual(order) && data.Writes.SequenceEqual(op.Transfers()) &&
            data.PayloadRuns.Any(w=>w.Bytes>Bs) && data.Bytes.SequenceEqual(final),"exact recorded transfers and barriers");
        Require(saved.Pages==data.Writes.Count && saved.RecordSha256==expected.Sha256 &&
            log.Bytes.SequenceEqual(expected.Bytes) && Convert.ToHexString(pin.Bytes)==expected.Sha256 &&
            saved.ImageSha256==RecordHash(final),"both digests and page count");
        Reject<InvalidDataException>(()=>target.Apply(seed.Length,data.Write,data.Flush,data.Read,log,pin),"single use");
        Require(data.Writes.Count==saved.Pages && data.Flushes.Count==order.Length,"no duplicate transfers");

        void Fault<T>(Action<ExistingStore,ChangeMemory,ChangeMemory,CancellationTokenSource,Action> inject,
            string why,Stage last=Stage.Blank,bool recover=false,bool alias=false,bool drift=false) where T:Exception
        {
            var file=new ExistingStore(seed);
            var journal=new ChangeMemory("record",[]);
            var seal=alias?journal:new ChangeMemory("pin",[]);
            var writer=new Publication.RecordedTarget(op);
            using var stop=new CancellationTokenSource();
            void Run()=>writer.Apply(seed.Length,file.Write,file.Flush,file.Read,journal,seal,stop.Token);
            inject(file,journal,seal,stop,Run);
            byte[] before=file.Bytes.ToArray();
            if(drift)before[0]^=1; // Injected by the pin flush callback.
            Reject<T>(Run,why);
            if(last==Stage.Blank)
                Require(file.Writes.Count==0 && file.Flushes.Count==0 && file.Bytes.SequenceEqual(before),
                    "failure before any mutation "+why);
            else
                Require(file.Writes.Count!=0 && file.Writes.Last().Stage==last &&
                    file.Flushes.All(s=>s<=last) && file.Writes.SequenceEqual(op.Transfers().Take(file.Writes.Count)),
                    "halt at failed stage "+why);
            if(recover)
            {
                var pair=Publication.Recover(file.Bytes,journal.Bytes,Convert.ToHexString(seal.Bytes));
                Require(RecordImage(pair.Original).SequenceEqual(seed) && RecordImage(pair.Revised).SequenceEqual(final) &&
                    pair.AtRevised==file.Bytes.SequenceEqual(final) && pair.AtOriginal==file.Bytes.SequenceEqual(seed),
                    "both endpoints after "+why);
                recovered++;
            }
            int writes=file.Writes.Count,flushes=file.Flushes.Count;
            Reject<InvalidDataException>(()=>writer.Apply(seed.Length,file.Write,file.Flush,file.Read,
                new ChangeMemory("next",[]),new ChangeMemory("seal",[])),"failed target retired "+why);
            Require(writes==file.Writes.Count && flushes==file.Flushes.Count,"no reuse after "+why);
            failures++;
        }

        Fault<InvalidDataException>((_,_,_,_,_)=>{},"shared storage",alias:true);
        Fault<InvalidDataException>((_,r,_,_,_)=>r.Bytes=[1],"nonempty record");
        Fault<InvalidDataException>((_,_,p,_,_)=>p.Bytes=[1],"nonempty pin");
        Fault<InvalidDataException>((_,r,p,_,_)=>r.OnFlush=()=>p.Bytes=[1],"pin claimed mid-operation");
        Fault<InvalidDataException>((f,r,_,_,_)=>
        {
            f.Bytes[^1]^=1;
            r.OnAppend=_=>throw new Exception("wrote record before checking target");
        },"wrong opening bytes");
        Fault<InvalidDataException>((f,_,p,_,_)=>p.OnFlush=()=>f.Bytes[0]^=1,"opening drift during storage",drift:true);
        Fault<EndOfStreamException>((f,_,_,_,_)=>f.OnRead=(_,n)=>n-1,"short opening");
        Fault<OperationCanceledException>((_,_,_,c,_)=>c.Cancel(),"cancel before open");
        Fault<InvalidDataException>((_,r,_,_,nested)=>r.OnFlush=()=>
            Reject<InvalidDataException>(nested,"reject nested apply"),"swallowed nested failure");
        foreach(bool usePin in new[]{false,true})
        {
            ChangeMemory Store(ChangeMemory r,ChangeMemory p)=>usePin?p:r;
            string which=usePin?"pin":"record";
            Fault<IOException>((_,r,p,_,_)=>Store(r,p).OnAppend=n=>n-1,"short "+which);
            Fault<IOException>((_,r,p,_,_)=>Store(r,p).OnFlush=()=>throw new IOException(),"flush "+which);
            Fault<OperationCanceledException>((_,r,p,c,_)=>Store(r,p).OnFlush=c.Cancel,"cancel "+which);
            Fault<EndOfStreamException>((_,r,p,_,_)=>Store(r,p).OnRead=n=>n-1,"short read "+which);
            Fault<InvalidDataException>((_,r,p,_,_)=>Store(r,p).OnRead=n=>-n,"empty read "+which);
            Fault<InvalidDataException>((_,r,p,_,_)=>Store(r,p).OnFlush=()=>Store(r,p).Bytes[^1]^=1,"wrong "+which);
            Fault<InvalidDataException>((_,r,p,_,_)=>
            {
                var store=Store(r,p);
                store.OnFlush=()=>store.Bytes=[..store.Bytes,0];
            },"tail "+which);
            Fault<InvalidDataException>((f,r,p,_,_)=>f.OnFlush=_=>Store(r,p).Bytes[0]^=1,
                "lost "+which,Stage.Retired);
        }

        foreach(var end in order)
            Fault<IOException>((f,_,_,_,_)=>f.OnFlush=s=>{if(s==end)throw new IOException();},
                "interrupted flush "+end,end,true);
        Fault<IOException>((f,_,_,_,_)=>f.OnWrite=(s,n)=>s==Stage.Payload?512:n,
            "short payload",Stage.Payload,true);
        Fault<IOException>((f,_,_,_,_)=>f.OnWrite=(s,n)=>s==Stage.Clean?512:n,
            "torn primary",Stage.Clean,true);
        Fault<OperationCanceledException>((f,_,_,c,_)=>f.OnFlush=s=>{if(s==Stage.Checkpoint)c.Cancel();},
            "cancel before primary",Stage.Checkpoint,true);
        Require(original.SequenceEqual(seed) && op.Capture().Bytes.SequenceEqual(expected.Bytes),
            "opening and plan retained");
        Console.WriteLine($"RECORDED  {failures} fail-stop cases, {recovered} interrupted transactions reconstructed");
        Console.WriteLine($"PASS  {count-start} recorded target checks");
    }
}
