using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Feed the fixed timeline through a memory-only implementation of the
    // bridge protocol. The tests never create a pipe, process or power hook.
    sealed class SessionChannel(byte[] image,Action? afterClose=null):MemoryStream
    {
        internal int Requests,Closes;
        internal bool Break;
        int offset,length;
        bool header;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancel=default)
        {
            cancel.ThrowIfCancellationRequested();
            Require(!header && buffer.Length==16 && ReadUInt32LittleEndian(buffer.Span[12..])==++Requests,
                "ordered helper request");
            offset=checked((int)ReadInt64LittleEndian(buffer.Span));
            length=ReadInt32LittleEndian(buffer.Span[8..]);
            Bounds.Require(image.Length,offset,length);
            header=true;
            return ValueTask.CompletedTask;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancel=default)
        {
            cancel.ThrowIfCancellationRequested();
            if(Break)return new(0);
            if(header)
            {
                Require(buffer.Length==16,"bridge header");
                WriteUInt32LittleEndian(buffer.Span,0x31524f41);
                WriteInt32LittleEndian(buffer.Span[4..],0);
                WriteInt32LittleEndian(buffer.Span[8..],length);
                WriteUInt32LittleEndian(buffer.Span[12..],(uint)Requests);
                header=false;
            }
            else
            {
                Require(length==buffer.Length,"bridge payload");
                image.AsMemory(offset,length).CopyTo(buffer);
            }
            return new(buffer.Length);
        }
        protected override void Dispose(bool disposing)
        {
            bool first=disposing && Interlocked.Increment(ref Closes)==1;
            base.Dispose(disposing);
            if(first)afterClose?.Invoke();
        }
    }

    public static async Task SessionPowerChecks()
    {
        var image=File.ReadAllBytes(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        Require(Convert.ToHexStringLower(SHA256.HashData(image))==
            "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7","synthetic timeline pin");
        var limit=TimeSpan.FromSeconds(5);
        var target=TestTarget(512);
        static void Interrupted(Action operation)
        {
            try{operation();}
            catch(IOException ex) when(ex.Message.Contains(DevicePower.Message,StringComparison.Ordinal)){return;}
            throw new Exception("Interrupted session did not report the power transition");
        }
        using(var ordinary=new Session(new BufferSource(image),"image","synthetic"))
        {
            var view=ordinary.Inspect(ordinary.Layout.Single());
            var catalog=ordinary.Read(view.Selection.Volumes.Single());
            Require(ordinary.HelperExit==null && ordinary.InterruptionReason==null &&
                !ordinary.Failed && !catalog.Faulted,"images have no helper or power state");
        }
        foreach(string kind in new[]{"power","cancel","exit"})
        {
            using var power=DevicePower.ForCheck(out var send);
            var child=new ExitSignal(30000,kind=="exit");
            using var channel=new SessionChannel(image);
            using var source=PartitionSource.ForExitCheck(channel,target,child.Watch,power);
            if(kind=="power")send(4);
            var cancel=new CancellationToken(kind=="cancel");
            try{using var unexpected=Session.FinishPhysical(source,cancel);throw new Exception("opened stale helper");}
            catch(Exception ex) when(ex is IOException or OperationCanceledException)
            {
                Require(kind switch
                {
                    "cancel"=>ex is OperationCanceledException o && o.CancellationToken==cancel,
                    "power"=>ex.Message==DevicePower.Message,
                    _=>ex.Message.Contains("助手已退出")
                },"initialization failure reason");
                var task=Session.GetHelperExit(new IOException("wrapped",ex));
                Require(task==source.HelperExit && task==PartitionSource.GetHelperExit(ex) &&
                    task.IsCompleted==(kind=="exit") && channel.Closes==1,"original open failure and exit observation");
                child.Fire();
                Require(await task!.WaitAsync(limit)==HelperExitStatus.Confirmed &&
                    source.InterruptedBeforeClose==(kind!="cancel"),"helper evidence after failed open");
            }
        }

        foreach(uint kind in new uint[]{4,7,18})
        {
            using var power=DevicePower.ForCheck(out var send);
            var child=new ExitSignal(30000);
            using var channel=new SessionChannel(image);
            using var source=PartitionSource.ForExitCheck(channel,target,child.Watch,power);
            // Hold delivery immediately before the Session subscriber, not by
            // sleeping or starving the thread pool. The native latch is set.
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume=new ManualResetEventSlim();
            source.Interrupted+=()=>{entered.TrySetResult();resume.Wait(limit);};
            using var session=Session.FinishPhysical(source);
            var view=session.Inspect(session.Layout.Single());
            var v=view.Selection.Volumes.Single();
            var tree=session.Read(v);
            var pair=session.CompareVersions(16);
            var file=tree.Find(@"读取测试\分段数据.bin")!;
            int errors=0,invalidations=0;
            var notified=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var invalidated=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Error+=text=>{Interlocked.Increment(ref errors);notified.TrySetResult(text);};
            tree.Invalidated+=_=>{Interlocked.Increment(ref invalidations);invalidated.TrySetResult();};
            var slots=new TailBudget();
            var counters=new MountCounters();
            using var tail=new DecodedTail(tree,file,slots,counters);
            tree.Verify();
            tail.Read(file,0,new byte[1],0);
            tail.Read(file,1,new byte[1],1);
            Require(counters.DecodedTailBytes==1 && slots.Active==1 && session.ReviewStillApplies(pair),
                "primed cached handle and version pair");
            int requests=channel.Requests;
            try
            {
                send(kind);
                Require(session.Failed && tree.Faulted && pair.ReferenceTree.Faulted,"immediate current and reference latch");
                await entered.Task.WaitAsync(limit);
                Require(errors==0 && invalidations==0 && session.InterruptionReason==DevicePower.Message &&
                    tree.Failure==DevicePower.Message && !session.ReviewStillApplies(pair) &&
                    session.HelperExit==source.HelperExit && !source.HelperExit.IsCompleted,"pending notification and exit");
                Interrupted(()=>tree.Verify(false));
                Interrupted(()=>tail.Read(file,2,new byte[1],2));
                Interrupted(()=>session.Plan([file]));
                Interrupted(()=>session.Read(v));
                Interrupted(()=>session.Inspect(view.Partition));
                Interrupted(()=>session.CheckSpace());
                Interrupted(()=>session.OpenReference(pair));
                Interrupted(()=>session.SaveIndex(""));
                Require(channel.Requests==requests && slots.Active==0 && counters.DecodedTailBytes==1 &&
                    errors==0 && invalidations==0,"no cached delivery, I/O, side effects or synchronous events");
            }
            finally{resume.Set();}
            Require(await notified.Task.WaitAsync(limit)==DevicePower.Message,"power reason reaches session listener");
            await invalidated.Task.WaitAsync(limit);
            child.Fire();
            await child.Released.Task.WaitAsync(limit);
            session.Dispose();session.Dispose();
            Require(await session.HelperExit! ==HelperExitStatus.Confirmed && errors==1 && invalidations==1 &&
                channel.Closes==1 && source.InterruptedBeforeClose,"one invalidation, one channel close and independent confirmation");
        }

        foreach(bool insideSession in new[]{false,true})
        using(var channel=new SessionChannel(image))
        {
            var child=new ExitSignal(150);
            using var source=PartitionSource.ForExitCheck(channel,target,child.Watch);
            using var session=Session.FinishPhysical(source);
            var view=session.Inspect(session.Layout.Single());
            var tree=session.Read(view.Selection.Volumes.Single());
            var notified=new TaskCompletionSource<(string Message,bool Closed)>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Error+=text=>
            {
                // Same-thread lock reentry could mask a callback-under-lock bug.
                var close=Task.Factory.StartNew(session.Dispose,CancellationToken.None,
                    TaskCreationOptions.LongRunning,TaskScheduler.Default);
                notified.TrySetResult((text,close.Wait(TimeSpan.FromSeconds(2))));
            };
            channel.Break=true;
            if(insideSession)Reject<IOException>(()=>session.Preview(view.Partition),"EOF in session verification");
            else Reject<IOException>(()=>source.Read(0,new byte[8]),"channel EOF");
            var (message,closed)=await notified.Task.WaitAsync(limit);
            Require(closed,"error listener may close the session on another thread");
            Require(message==session.InterruptionReason && message.Contains("设备连接中断") &&
                !message.Contains("助手已退出") && tree.Faulted && session.Failed,"EOF without exit notification");
            Require(await session.HelperExit!.WaitAsync(limit)==HelperExitStatus.TimedOut &&
                channel.Closes==1 && source.InterruptedBeforeClose,"unresponsive helper and reentrant close");
            child.Fire();
            Require(await source.HelperExit==HelperExitStatus.TimedOut,"late event cannot change outcome");
        }
        Console.WriteLine("PASS  synthetic session handoff, power latch, cached tail, versions, EOF and helper exit");
    }
}
