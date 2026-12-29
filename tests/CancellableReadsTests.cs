using Apfs.Core;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Route the synthetic fork through the same ISource boundary as an extent.
    sealed class CancelReadSource(VirtualPageFork? fork=null):ISource,IBufferedSource,ISourceInterruption
    {
        public long Length=>1L<<32;
        public string? InterruptionReason {get;set;}
        internal int Reads,Passes,Checks;
        internal bool Closed;
        internal CancellationToken Verified,Started;
        internal Action<long>? AfterRead;
        internal Action? AfterVerify,AfterPass;
        public void Dispose()=>Closed=true;
        public void Read(long offset,Span<byte> destination)
        {
            Reads++;
            if(fork!=null)fork.Read(this,offset,destination);
            else destination.Fill((byte)(offset/4096));
            AfterRead?.Invoke(offset);
        }
        public void BeginPass(bool checkLayout,CancellationToken cancel)
        {
            Require(!checkLayout,"data reads do not start a layout check");
            Passes++;Started=cancel;AfterPass?.Invoke();
        }
        internal void Verify(CancellationToken cancel)
        {
            Checks++;Verified=cancel;AfterVerify?.Invoke();
        }
    }

    internal static void CancellableReadsTests()
    {
        static (Catalog,Entry) OpenFile(CancelReadSource source,Compression? decoder=null)
        {
            var blocks=new Blocks(source,4096,source.Length/4096);
            var runs=new ExtentData([new(0,4096,4096),new(4096,12288,4096)],8192,source.Length,4096,0,blocks.Access);
            long size=decoder==null?8192:VirtualPageFork.Logical;
            var root=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
            var file=new Entry(root,"data","data",16,EntryKind.File,size,null,null,decoder??(Content)runs,null)
            {
                Attributes=[new MacAttribute("sample",8192,runs,null)]
            };
            root.Populate([file]);
            var volume=new VolumeHeader(1,20,2,"Synthetic",Guid.Empty,1,0,0,null,3,4,0,1,null);
            var catalog=new Catalog(blocks,volume,new ScanLog(),root,new CatalogStats(0,0,0,1,0,1,1,0,0,size),
                false,source.Verify,new AllocationReport(false,0,0,0,0,0,0,"synthetic"),DetachedIndex.Empty,[]);
            return (catalog,file);
        }

        using var active=new CancellationTokenSource();
        foreach(bool legacy in new[]{true,false})
        {
            var fork=new VirtualPageFork(legacy);
            using var source=new CancelReadSource(fork);
            var (catalog,file)=OpenFile(source,new Compression(legacy?4:10,new TestResource(),fork.Stored,VirtualPageFork.Logical));
            using var stop=new CancellationTokenSource();
            source.AfterRead=at=>{if(at==fork.Slot(0))stop.Cancel();};
            byte[] bytes=[91,92,93];
            Reject<OperationCanceledException>(()=>catalog.ReadCancellable(file,0,bytes.AsSpan(1,1),stop.Token),
                "cancel at first descriptor page");
            Require(source.Reads==(legacy?3:1) && fork.PayloadCalls==0,
                $"stop at first page, got {source.Reads} reads, {fork.PayloadCalls} payloads");
            Require(bytes is [91,0,93] && !catalog.Faulted && !source.Closed,"clear just the failed slice and keep source");
            Require(source.Verified==stop.Token && source.Started==stop.Token,"forward verify and pass tokens");

            // A nonzero tail seek only revisits its own page after a complete proof.
            // The canceled first page must not have installed such a proof.
            source.AfterRead=null;
            fork.SetStart(1,-(VirtualPageFork.Unit+1));
            long tail=file.Length-1;
            Reject<InvalidDataException>(()=>catalog.ReadCancellable(file,tail,bytes.AsSpan(0,1),active.Token),
                "retry must notice a bad early descriptor");
            Require(bytes[0]==0 && fork.PayloadCalls==0 && !catalog.Faulted,"malformed table before any payload");
            fork.SetStart(1,0);
            catalog.ReadCancellable(file,tail,bytes.AsSpan(0,1),active.Token);
            Require(bytes[0]==fork.Expected(VirtualPageFork.Count-1) && fork.PayloadCalls==1 && source.Passes==1,
                "valid tail retry after interrupted proof");
        }

        foreach(string phase in new[]{"before","verify","pass","first","last","error","signal"})
        {
            using var source=new CancelReadSource();
            var (catalog,file)=OpenFile(source);
            using var stop=new CancellationTokenSource();
            int events=0;
            catalog.Invalidated+=_=>events++;
            if(phase=="before")stop.Cancel();
            if(phase=="verify")source.AfterVerify=stop.Cancel;
            if(phase=="pass")source.AfterPass=stop.Cancel;
            source.AfterRead=at=>
            {
                if(phase=="first" || phase=="last" && at==12288)stop.Cancel();
                if(phase=="error" && at==12288){stop.Cancel();throw new IOException("source read failed");}
                if(phase=="signal" && at==12288){source.InterruptionReason="source disconnected";stop.Cancel();}
            };
            byte[] buffer=new byte[8192];
            buffer.AsSpan().Fill(42);
            void Read()=>catalog.ReadCancellable(file,0,buffer,stop.Token);
            if(phase is "error" or "signal")
            {
                Reject<IOException>(Read,"a simultaneous cancellation does not mask an I/O error");
                Reject<IOException>(()=>catalog.Read(file,0,buffer),"I/O failure remains latched");
                Require(catalog.Faulted && events==1 && source.Reads==2,"source failure invalidates once");
            }
            else
            {
                Reject<OperationCanceledException>(Read,phase);
                Require(!catalog.Faulted && events==0 && source.Checks==(phase=="before"?0:1) &&
                    source.Passes==(phase is "before" or "verify"?0:1) &&
                    source.Reads==(phase=="last"?2:phase=="first"?1:0),"stop at "+phase);
            }
            Require(!source.Closed && !buffer.AsSpan().ContainsAnyExcept((byte)0),"failed read cleared at "+phase);
        }

        using var plain=new CancelReadSource();
        var (tree,entry)=OpenFile(plain);
        byte[] two=new byte[2];
        tree.ReadCancellable(entry,4095,two,active.Token);
        Require(two is [1,3] && plain.Reads==2,"noncontiguous extents");
        tree.ReadCancellable(entry,4095,two,active.Token,entry.Attributes[0]);
        Require(two is [1,3] && plain.Reads==4,"attribute read");
        Reject<ArgumentException>(()=>tree.ReadCancellable(entry,0,two,active.Token,new MacAttribute("sample",2,null,null)),
            "unrelated attribute");
        Require(two is [0,0] && plain.Reads==4 && !tree.Faulted,"caller errors never read or invalidate");
        void Pair()
        {
            tree.Read(entry,4095,two);
            tree.ReadCancellable(entry,4095,two,default);
        }
        for(int i=0;i<512;i++)Pair();
        long before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<4096;i++)Pair();
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        Require(allocated==0 && two is [1,3],"no per-read allocation without cancellation");
        Console.WriteLine($"PASS  cancellable catalog reads, cold retry, extent and I/O boundaries, 8192 ordinary reads allocated {allocated} bytes");
    }
}
