using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class ProbePartition(byte[] bytes):ISource,ISourceInterruption,IBufferedSource
    {
        internal int Reads,Passes,Closes;
        internal long Size=bytes.Length;
        internal Action? After;
        internal Action? Begin;
        internal bool Short;
        public long Length=>Size;
        public string? InterruptionReason {get;set;}
        public void Read(long offset,Span<byte> destination)
        {
            Require(Closes==0 && offset%VerifiedSlice.Block==0 &&
                destination.Length==Math.Min(VerifiedSlice.Block,bytes.Length-offset),"whole bounded window");
            Interlocked.Increment(ref Reads);
            bytes.AsSpan(checked((int)offset),destination.Length-(Short?1:0)).CopyTo(destination);
            After?.Invoke();
        }
        public void BeginPass(bool layout,CancellationToken cancel)
        {
            Passes++;
            Begin?.Invoke();
        }
        public void Dispose()=>Closes++;
    }

    internal static void VerifiedSliceTests(string root)
    {
        const int block=VerifiedSlice.Block;
        byte[] bytes=new byte[2*block+17];
        new Random(597).NextBytes(bytes);
        string sha=Convert.ToHexString(SHA256.HashData(bytes));
        byte[] output=new byte[block+23];
        void Empty()=>Require(!output.AsSpan().ContainsAnyExcept((byte)0),"no caller bytes after rejected read");
        void Dirty()=>output.AsSpan().Fill(77);

        var src=new ProbePartition(bytes);
        Reject<ArgumentOutOfRangeException>(()=>VerifiedSlice.Open(src,0),"empty");
        Reject<ArgumentOutOfRangeException>(()=>VerifiedSlice.Open(src,long.MaxValue),"excessive length");
        Reject<ArgumentException>(()=>VerifiedSlice.Open(src,bytes.Length,"f"),"not a digest");
        Reject<IOException>(()=>VerifiedSlice.Open(src,bytes.Length-1),"wrong length");
        Require(src.Reads==0,"refuse malformed binding before I/O");
        Reject<IOException>(()=>VerifiedSlice.Open(src,src.Length,new string('f',64)),"wrong digest");
        Require(src.Reads==3 && src.Closes==0,"identity mismatch stops before another pass");
        src=new(bytes);
        var reports=new List<ScanProgress>();
        using(var view=VerifiedSlice.Open(src,src.Length,sha.ToLowerInvariant(),progress:new OnLocalProgress(reports.Add)))
        {
            Require(src.Passes==2 && src.Reads==6 && view.Length==bytes.Length && view.Sha256==sha &&
                reports.Count(x=>x.Count==bytes.Length && x.Total==bytes.Length)==2,"two complete independent passes");
            ((IBufferedSource)view).BeginPass(true,default);
            view.Read(view.Length,[]);
            Dirty();
            Reject<InvalidDataException>(()=>view.Read(long.MaxValue,output),"end overflow");Empty();
            Dirty();
            Reject<InvalidDataException>(()=>view.Read(-1,output),"negative offset");Empty();
            Reject<InvalidDataException>(()=>view.Read(view.Length,output),"past EOF");
            Require(src.Reads==6 && src.Passes==3 && view.InterruptionReason==null,"caller errors leave view intact");
            view.Read(block-6,output);
            Require(src.Reads==9 && output.AsSpan().SequenceEqual(bytes.AsSpan(block-6)),"unaligned three windows to EOF");
            byte[] tail=new byte[1];
            view.Read(bytes.Length-1,tail);
            Require(src.Reads==10 && tail[0]==bytes[^1],"last byte");

            // Mutate immediately after returning the exact verified range. A
            // second unverified source read would copy the changed byte.
            byte original=bytes[12];
            src.After=()=>bytes[12]^=1;
            view.Read(12,tail);
            Require(src.Reads==11 && tail[0]==original && bytes[12]!=original,"same-buffer delivery");
            bytes[12]=original;
            src.After=null;
            using var stop=new CancellationTokenSource();
            src.After=()=>{if(src.Reads==13)stop.Cancel();};
            Dirty();
            Reject<OperationCanceledException>(()=>view.Read(block-6,output,stop.Token),"cancel second window");Empty();
            src.After=null;
            view.Read(block-6,output);
            Require(view.InterruptionReason==null && output.AsSpan().SequenceEqual(bytes.AsSpan(block-6)),"clean retry after cancellation");
            view.Dispose();
            Dirty();
            Reject<ObjectDisposedException>(()=>view.Read(0,output),"closed view");Empty();
        }
        Require(src.Closes==0,"view never owns underlying source");
        foreach(int size in new[]{1,block,block+1})
        {
            var raw=bytes[..size];
            using var exact=VerifiedSlice.Open(new ProbePartition(raw),size);
            var got=new byte[size];
            exact.Read(0,got);
            Require(got.AsSpan().SequenceEqual(raw),"unaligned/exact final block");
        }
        Console.WriteLine("PASS  exact partition identity, whole checked windows, range and cancellation contracts");

        src=new(bytes);
        src.After=()=>{if(src.Reads==3)bytes[block]^=1;};
        Reject<IOException>(()=>VerifiedSlice.Open(src,src.Length),"silent change between passes");
        bytes[block]^=1;
        Require(src.Reads==5 && src.Closes==0,"second pass mismatch is terminal");
        src=new(bytes){Short=true};
        Reject<IOException>(()=>VerifiedSlice.Open(src,src.Length),"repeatable silent short fill");
        src=new(bytes);
        using(var view=VerifiedSlice.Open(src,bytes.Length))
        {
            bytes[block-1]^=1;
            byte[] first=[7];
            Reject<IOException>(()=>view.Read(0,first),"change outside requested span but within same window");
            bytes[block-1]^=1;
            Require(first[0]==0 && view.InterruptionReason!=null,"no span escapes a changed window");
        }
        src=new(bytes);
        using(var view=VerifiedSlice.Open(src,bytes.Length))
        using(var stop=new CancellationTokenSource())
        {
            src.After=()=>{stop.Cancel();src.InterruptionReason="removed";};
            Dirty();
            Reject<IOException>(()=>view.Read(0,output,stop.Token),"cancellation cannot hide channel loss");
            Empty();
            Require(view.InterruptionReason=="removed","disconnect remains terminal");
        }
        src=new(bytes);
        using(var view=VerifiedSlice.Open(src,bytes.Length))
        {
            src.After=view.Dispose;
            Dirty();
            Reject<ObjectDisposedException>(()=>view.Read(0,output),"dispose during a source read");
            Empty();
            Require(src.Closes==0,"in-flight disposal still borrows");
        }
        src=new(bytes);
        using(var stop=new CancellationTokenSource())
        {
            src.After=()=>{if(src.Reads==4)stop.Cancel();};
            Reject<OperationCanceledException>(()=>VerifiedSlice.Open(src,src.Length,cancel:stop.Token),"cancel during confirmation");
            Require(src.Reads==4 && src.Closes==0,"no more reads after cancellation");
        }
        src=new(bytes);
        src.After=()=>{if(src.Reads==6)src.InterruptionReason="offline";};
        Reject<IOException>(()=>VerifiedSlice.Open(src,src.Length),"disconnect at last byte");
        src=new(bytes);
        Reject<IOException>(()=>VerifiedSlice.Open(src,src.Length,progress:new OnLocalProgress(p=>
        {
            if(p.Count==bytes.Length && src.Passes==2)src.Size--;
        })),"final progress callback changes underlying size");
        foreach(string kind in new[]{"data","length","eof","disconnect","explicit","recursive","begin","io"})
        {
            src=new(bytes);
            using var view=VerifiedSlice.Open(src,bytes.Length);
            int events=0;
            bool delivered=false;
            view.Invalidated+=_=>{
                events++;
                Empty();
                Require(view.InterruptionReason!=null,"failure visible before notification");
                Reject<IOException>(()=>view.Read(0,new byte[1]),"subscriber cannot retry");
                delivered=true;
            };
            if(kind=="data")bytes[2*block-1]^=1;
            if(kind=="begin")src.Begin=()=>throw new IOException("pass failed");
            src.After=()=>
            {
                if(src.Reads!=8)return;
                switch(kind)
                {
                    case "length":src.Size--;break;
                    case "eof":throw new EndOfStreamException();
                    case "disconnect":src.InterruptionReason="removed";break;
                    case "explicit":view.Invalidate(new IOException("offline"));break;
                    case "recursive":
                        Reject<IOException>(()=>view.Read(0,new byte[1]),"nested read rejected");
                        break;
                    case "io":throw new InvalidDataException("incomplete");
                }
            };
            if(kind=="begin")Reject<IOException>(()=>((IBufferedSource)view).BeginPass(true,default),kind);
            else
            {
                Dirty();
                Reject<IOException>(()=>view.Read(block-6,output),kind);
            }
            Empty();
            if(kind=="data")bytes[2*block-1]^=1;
            src.After=null;src.Size=bytes.Length;src.InterruptionReason=null;
            int reads=src.Reads;
            view.Invalidate(new IOException("second failure"));
            Dirty();
            Reject<IOException>(()=>view.Read(0,output),"repair cannot clear "+kind);Empty();
            Require(delivered && events==1 && src.Reads==reads && reads==(kind=="begin"?6:8),"one fault and no more I/O "+kind);
        }
        Console.WriteLine("PASS  confirmation failures, silent mutation, EOF, length, disconnect, re-entry and failure latch");
        ConcurrentSlice(bytes);
        VerifiedIndex(bytes,sha);
        LargePartitionIndex();
        VerifiedWorkspace(root);
    }

    static void ConcurrentSlice(byte[] bytes)
    {
        var source=new ProbePartition(bytes);
        using var view=VerifiedSlice.Open(source,bytes.Length);
        Parallel.For(0,32,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
        {
            var data=new byte[1203];
            int at=i%2==0?VerifiedSlice.Block-i*13:i*2777;
            view.Read(at,data);
            Require(data.AsSpan().SequenceEqual(bytes.AsSpan(at,data.Length)),"concurrent checked range");
        });
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var limit=TimeSpan.FromSeconds(5);
        int events=0;
        view.Invalidated+=_=>throw new InvalidOperationException("subscriber failed");
        view.Invalidated+=_=>
        {
            Reject<IOException>(()=>view.Read(0,new byte[1]),"external observer must not wait on blocked I/O");
            Interlocked.Increment(ref events);
        };
        source.After=()=>{entered.Set();Require(release.Wait(limit),"release in-flight reader");};
        byte[] output=[3,4],waiting=[1,2];
        var first=Task.Run(()=>Reject<IOException>(()=>view.Read(0,output),"disconnect during transfer"));
        try
        {
            Require(entered.Wait(limit),"in-flight reader reached source");
            using var cancelled=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Reject<OperationCanceledException>(()=>view.Read(0,waiting,cancelled.Token),"cancel waiter");
            Require(waiting is [0,0] && view.InterruptionReason==null,"waiter cancellation independent of owner");
            view.Invalidate(new IOException("channel closed"));
            Require(view.InterruptionReason=="channel closed" && events==1 && !first.IsCompleted,
                "immediate external latch and observer delivery");
        }
        finally{release.Set();}
        Require(first.Wait(limit) && output is [0,0] && events==1,"reject bytes returned after concurrent stop");
        Console.WriteLine("PASS  concurrent ranges, cancelled waiter, loss during read");
    }
}
