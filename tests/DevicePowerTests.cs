using Apfs.Device;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Simulates the existing bridge wire format. No named pipe, process, device,
    // Windows power registration, privilege prompt or mount is involved.
    sealed class PowerChannel:MemoryStream
    {
        uint sequence;
        int length;
        bool header;
        internal int Requests,Closed;
        internal Action<int>? OnPayload;
        internal TaskCompletionSource? Pending;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancel=default)
        {
            cancel.ThrowIfCancellationRequested();
            Require(!header && buffer.Length==16,"one channel request");
            sequence=ReadUInt32LittleEndian(buffer.Span[12..]);
            length=ReadInt32LittleEndian(buffer.Span[8..]);
            Require(sequence==++Requests && length is >0 and <=1024*1024,"ordered bounded channel requests");
            header=true;
            return ValueTask.CompletedTask;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancel=default)
        {
            cancel.ThrowIfCancellationRequested();
            if(header)
            {
                Require(buffer.Length==16,"reply header length");
                WriteUInt32LittleEndian(buffer.Span,0x31524f41);
                WriteInt32LittleEndian(buffer.Span[4..],0);
                WriteInt32LittleEndian(buffer.Span[8..],length);
                WriteUInt32LittleEndian(buffer.Span[12..],sequence);
                header=false;
            }
            else
            {
                Require(buffer.Length==length,"reply data length");
                if(Pending!=null)
                {
                    Pending.TrySetResult();
                    return new(WaitForCancellation(cancel));
                }
                buffer.Span.Fill(0xA5);
                OnPayload?.Invoke(Requests); // Even a successful late reply must be discarded.
            }
            return new(buffer.Length);
        }
        static async Task<int> WaitForCancellation(CancellationToken cancel)
        {
            await Task.Delay(Timeout.Infinite,cancel);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)Interlocked.Exchange(ref Closed,1);
            base.Dispose(disposing);
        }
    }

    // Register only this process's callback, then retire it. No device
    // discovery, privilege request or change to Windows power settings.
    public static void PowerSubscriptionChecks()
    {
        for(int i=0;i<3;i++)
        {
            var watch=DevicePower.Register();
            try
            {
                Require(watch.Registered && !watch.Interrupted && watch.UnregisterResult==null,
                    "live application-scoped power notification");
            }
            finally{watch.Dispose();}
            watch.Dispose();
            Require(!watch.Registered && watch.UnregisterResult==0,"native power notification unregistered");
        }
        Console.WriteLine("PASS  three process-local power subscriptions and verified removal, no sleep requested");
    }

    public static async Task DevicePowerChecks()
    {
        var limit=TimeSpan.FromSeconds(5);
        static void MustStop(PartitionSource source,byte[] result)
        {
            try{source.Read(0,result);}
            catch(IOException ex)when(ex.Message.Contains("重新核对磁盘和分区")){return;}
            throw new Exception("A power-interrupted read was accepted or lost its reason");
        }
        using(var early=DevicePower.ForCheck(out var signal))
        {
            signal(4);
            using var channel=new PowerChannel();
            Reject<IOException>(()=>PartitionSource.ForPowerCheck(channel,TestTarget(512),early).Dispose(),
                "suspend during connection");
            Require(channel.Closed==1 && channel.Requests==0,"no first read after early signal");
        }
        foreach(uint kind in new uint[]{4,7,18})
        {
            using var watch=DevicePower.ForCheck(out var signal);
            using var channel=new PowerChannel();
            using var source=PartitionSource.ForPowerCheck(channel,TestTarget(512),watch);
            using var session=new Apfs.Reader.Session(source,"synthetic","synthetic");
            int interrupted=0,errors=0;
            session.Error+=_=>Interlocked.Increment(ref errors);
            var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.Interrupted+=()=>{Interlocked.Increment(ref interrupted);stopped.TrySetResult();};
            signal(10); // power status change, not suspend or resume
            var bytes=new byte[31];
            source.Read(1,bytes);
            Require(!session.Failed && bytes.All(b=>b==0xA5) && source.InterruptionReason==null,"normal data");
            signal(kind);
            Require(source.Disconnected && session.Failed && source.InterruptionReason==DevicePower.Message,
                "power state latched before worker dispatch");
            Parallel.For(0,64,i=>signal(i%2==0?4u:18u));
            await stopped.Task.WaitAsync(limit);
            MustStop(source,bytes);
            Reject<IOException>(()=>session.Inspect(session.Layout.Single()),"retired session cannot inspect a device");
            Require(channel.Requests==1 && channel.Closed==1 && interrupted==1 && errors==1 && !watch.Registered,
                "one session signal, registration retired, channel closed, no automatic reopen");
        }
        foreach(int chunk in new[]{1,2})
        {
            using var watch=DevicePower.ForCheck(out var signal);
            using var channel=new PowerChannel{OnPayload=i=>{if(i==chunk)signal(18);}};
            using var source=PartitionSource.ForPowerCheck(channel,TestTarget(4096),watch);
            var bytes=new byte[1024*1024+127];
            MustStop(source,bytes);
            Require(bytes.All(b=>b==0) && channel.Requests==chunk,"discard entire interrupted multi-chunk request");
        }
        using(var watch=DevicePower.ForCheck(out var signal))
        using(var channel=new PowerChannel{Pending=new(TaskCreationOptions.RunContinuationsAsynchronously)})
        using(var source=PartitionSource.ForPowerCheck(channel,TestTarget(512),watch))
        {
            var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.Interrupted+=()=>{source.Dispose();ended.TrySetResult();};
            var pending=Task.Run(()=>MustStop(source,new byte[4096]));
            await channel.Pending.Task.WaitAsync(limit);
            signal(4);
            await Task.WhenAll(pending,ended.Task).WaitAsync(limit);
            Require(channel.Closed==1,"pending transfer canceled before reentrant disposal");
        }
        using(var stale=DevicePower.ForCheck(out var oldSignal))
        using(var buffer=new PowerChannel())
        using(var old=PartitionSource.ForPowerCheck(buffer,TestTarget(512),stale))
        {
            int calls=0;
            old.Interrupted+=()=>Interlocked.Increment(ref calls);
            old.Dispose();
            using var fresh=DevicePower.ForCheck(out _);
            using var channel=new PowerChannel();
            using var next=PartitionSource.ForPowerCheck(channel,TestTarget(512),fresh);
            oldSignal(7);
            next.Read(0,new byte[1]);
            Require(!fresh.Interrupted && !stale.Interrupted && calls==0 && !next.Disconnected,
                "retired callback cannot address a replacement session");
        }
        Console.WriteLine("PASS  synthetic power signals, before open, idle, repeated, late data, pending I/O and disposal");
    }
}
