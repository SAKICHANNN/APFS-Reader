using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceCutoffTests(string root)
    {
        MountRuntime.Prepare();
        WorkspaceCalls.Cutoffs(root);
    }

    static partial class WorkspaceCalls
    {
        // A delayed notification is intentionally absent. Poll the latch
        // using only memory, just like the physical source before delivery.
        sealed class Cutoff(byte[] bytes):ISource,ISourceInterruption
        {
            internal bool Lost;
            internal byte[]? Copied;
            internal WorkspaceTree.Node? Written;
            public string? InterruptionReason
            {
                get
                {
                    if(Copied!=null && Copied.AsSpan().ContainsAnyExcept((byte)0) || Written?.Length==3)Lost=true;
                    return Lost?"synthetic source cutoff":null;
                }
            }
            public long Length=>bytes.Length;
            public void Read(long offset,Span<byte> destination)
            {
                Require(!Lost,"no further source I/O");
                bytes.AsSpan(checked((int)offset),destination.Length).CopyTo(destination);
            }
            public void Dispose(){}
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Cutoffs(string root)
        {
            const string identity="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
            byte[] data=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
            Require(Convert.ToHexString(SHA256.HashData(data))==identity,"fixed synthetic source");
            var dir=System.IO.Directory.CreateDirectory(Path.Combine(root,"scratch","cutoff-"+Guid.NewGuid().ToString("N")));
            Console.WriteLine("LAB synthetic source cutoffs "+dir.FullName);
            int failed=0,passed=0;
            void Test(string name,Action<Cutoff,Catalog,string> check)
            {
                try
                {
                    using var source=new Cutoff(data);
                    var s=new Container(source).OpenBest();
                    var catalog=s.Read(s.Volumes.Single());
                    Require(s.CheckSpace(catalog).Consistent,"fixture allocation");
                    check(source,catalog,Path.Combine(dir.FullName,name));
                    Console.WriteLine("PASS "+name);
                    passed++;
                }
                catch(Exception ex)
                {
                    Console.WriteLine("FAIL "+name+" "+ex.Message);
                    failed++;
                }
            }

            Test("healthy-control",(_,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,barrier:true,identity:identity);
                int publishes=0;
                lab.Barrier=final=>Require(final==(++publishes==2),"one explicit and one final flush");
                var h=lab.New(@"\accepted");
                byte[] output=new byte[3];
                Require(lab.Put(h,[3,4,5])==0 && lab.Get(h,output,out uint got)==0 && got==3 &&
                    output is [3,4,5] && lab.Counters.Writes==1 && lab.Counters.Reads==1,"healthy transfer");
                bool sampled=false;
                lab.Fs.ReadState(()=>sampled=true);
                Require(sampled && lab.Fs.GetVolumeInfo(out var info)==0 && info.FreeSize>0 &&
                    lab.Fs.Flush(h.Node,h.Desc,out var file)==0 && file.FileSize==3,"healthy status and barrier");
                lab.Close(h);
                Require(lab.Fs.Drain() && publishes==2 && lab.Stops==0,"healthy drain");
            });
            foreach(string phase in new[]{"before-data-flush","after-data-flush","before-seal-flush","after-seal-flush","write-return"})
            Test(phase,(source,catalog,path)=>
            {
                long generation,writes;
                int result,flushes=0;
                bool blocked;
                using(var lab=new Lab(catalog,path,identity:identity))
                {
                    var h=lab.New(@"\record");
                    Require(lab.Put(h,[1,2])==0,"prior durable contents");
                    generation=lab.Log.Generation;
                    writes=lab.Counters.Writes;
                    lab.Log.StartFingerprint();
                    lab.File.AfterRecord=seal=>
                    {
                        if(phase==(seal?"before-seal-flush":"before-data-flush"))source.Lost=true;
                    };
                    lab.File.AfterFlush=()=>
                    {
                        if(phase==(++flushes==1?"after-data-flush":"after-seal-flush"))source.Lost=true;
                    };
                    if(phase=="write-return")source.Written=(WorkspaceTree.Node)h.Node;
                    result=lab.Put(h,[3,4,5]);
                    blocked=source.Lost && result!=0 && lab.Counters.Writes==writes &&
                        lab.Fs.Flush(h.Node,h.Desc,out _)!=0 && lab.Put(h,[8])!=0;
                    lab.Close(h);
                    blocked&=!lab.Fs.Drain();
                }

                // Reopen the physical log in a new, healthy synthetic view.
                using var fresh=new Cutoff(data);
                var s=new Container(fresh).OpenBest();
                var c=s.Read(s.Volumes.Single());
                Require(s.CheckSpace(c).Consistent,"replay allocation");
                using var replay=new Lab(c,path,false,identity:identity);
                var file=replay.Open(@"\record",R);
                byte[] recovered=replay.Bytes(file);
                replay.Close(file);
                bool sealedRecord=phase is "before-seal-flush" or "after-seal-flush" or "write-return";
                Console.WriteLine($"  {phase} status={result:X8} flushes={flushes} generation={replay.Log.Generation} "+
                    $"tail={replay.Log.RecoveredTailBytes} bytes={Convert.ToHexString(recovered)}");
                Require(blocked,"no write, flush, retry or drain acknowledgement");
                Require(replay.Log.Generation==generation+(sealedRecord?1:0) &&
                    (sealedRecord?recovered is [3,4,5] && replay.Log.RecoveredTailBytes==0 && flushes==2:
                    recovered is [1,2] && replay.Log.RecoveredTailBytes>0 && flushes==(phase=="before-data-flush"?0:1)),
                    "actual recovered seal boundary");
            });

            foreach(bool local in new[]{false,true})
            Test(local?"local-read-return":"source-read-return",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,identity:identity);
                var h=local?lab.New(@"\local"):lab.Open(@"\读取测试\分段数据.bin",R);
                if(local)Require(lab.Put(h,[1,2,3,4])==0,"cached local write");
                byte[] target=source.Copied=new byte[4];
                int result=lab.Get(h,target,out uint count);
                lab.Close(h);
                Require(source.Lost && result==STATUS_DEVICE_NOT_CONNECTED && count==0 && lab.Counters.Reads==0 &&
                    !target.AsSpan().ContainsAnyExcept((byte)0) && !lab.Fs.Drain(),
                    $"read after copy status={result:X8} bytes={count}");
            });
            Test("second-read-window",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,identity:identity);
                var h=lab.New(@"\windows");
                byte[] contents=new byte[(1<<20)+31];
                contents.AsSpan().Fill(23);
                Require(lab.Put(h,contents)==0,"two-window fixture");
                byte[] target=source.Copied=new byte[contents.Length];
                int status=lab.Get(h,target,out uint got);
                lab.Close(h);
                Require(source.Lost && status!=0 && got==0 && !target.AsSpan().ContainsAnyExcept((byte)0) &&
                    lab.Counters.Reads==0 && lab.Counters.Activity.ActiveReads==0 && !lab.Fs.Drain(),
                    "first window cleared after later failure");
            });
            Test("directory-return",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,identity:identity);
                var h=lab.Open(@"\",R,Directory);
                byte[] target=source.Copied=new byte[8192];
                var pin=GCHandle.Alloc(target,GCHandleType.Pinned);
                try
                {
                    int status=lab.Fs.ReadDirectory(h.Node,h.Desc,null!,null!,pin.AddrOfPinnedObject(),(uint)target.Length,out uint n);
                    Require(status==STATUS_DEVICE_NOT_CONNECTED && source.Lost && n==0,$"directory status={status:X8} count={n}");
                }
                finally{pin.Free();lab.Close(h);}
            });
            Test("status-sampling",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,identity:identity);
                Reject<IOException>(()=>lab.Fs.ReadState(()=>source.Lost=true),"lost during status snapshot");
            });
            Test("volume-space",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,identity:identity);
                lab.SpaceProbe=()=>source.Lost=true;
                Require(lab.Fs.GetVolumeInfo(out var info)==STATUS_DEVICE_NOT_CONNECTED && info.TotalSize==0 &&
                    info.FreeSize==0,"late volume-space loss");
            });
            Test("observer-isolation",(_,catalog,path)=>
            {
                int calls=0;
                catalog.Invalidated+=_=>throw new InvalidOperationException("unrelated listener failed");
                catalog.Invalidated+=_=>calls++;
                catalog.Invalidate(new IOException("first loss"));
                catalog.Invalidate(new IOException("later loss"));
                Require(catalog.Faulted && catalog.Failure=="first loss" && calls==1,"all observers notified exactly once");
            });
            Test("flush-cutoff",(source,catalog,path)=>
            {
                using var lab=new Lab(catalog,path,barrier:true,identity:identity);
                int publishes=0;
                lab.Barrier=_=>publishes++;
                lab.File.AfterFlush=()=>source.Lost=true;
                Require(lab.Fs.Flush(null!,null!,out _)!=0 && publishes==0 && !lab.Fs.Drain(),
                    "no publication after local flush coincides with source loss");
            });
            Require(failed==0,$"cutoff cases: {failed} failed, {passed} passed");
        }
    }
}
