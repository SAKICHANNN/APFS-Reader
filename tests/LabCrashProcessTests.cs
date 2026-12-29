using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCrashProcessTests(string root)
    {
        int start=count;
        Require(root=="artifacts","fixed test directory only");
        CycleCases.CrashProcesses();
        Console.WriteLine($"PASS  {count-start} process interruption checks");
    }

    public static int LabCrashChild()
    {
        try{return CycleCases.CrashChild();}
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }

    static partial class CycleCases
    {
        const int InterruptedExit=73;
        const string Boot="APFS_CYCLE_CHILD_NONCE";
        static readonly Guid Module=typeof(Suite).Module.ModuleVersionId;
        // On the intentional child exit only, keep the open container rooted
        // until OS teardown. Neither Dispose nor the cut batch's Flush runs.
        static LabLiveTarget? abandoned;
        sealed class Cut:Exception;

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(SafeProcessHandle process,int kind,[Out] nint[] data,
            int length,out int used);
        [DllImport("kernel32.dll")]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
        [DllImport("kernel32.dll")]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);

        static string LocalRunner()
        {
            string project=Environment.CurrentDirectory,exe=Environment.ProcessPath!;
            Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(project,dedicated:true) &&
                Assembly.GetEntryAssembly()==typeof(Suite).Assembly &&
                new[]{"Debug","Release"}.Any(config=>exe.Equals(Path.Combine(project,"tests","bin",config,
                    "net10.0-windows","Apfs.Tests.exe"),StringComparison.OrdinalIgnoreCase)) &&
                Path.ChangeExtension(exe,"dll").Equals(typeof(Suite).Assembly.Location,StringComparison.OrdinalIgnoreCase),
                "launch the local test apphost from this worktree");
            return exe;
        }

        // Fixed-size packets on a private, same-user local channel. The only
        // inherited value is a random nonce. No path or command line is parsed.
        static string Channel(Guid nonce)=>"APFSReader-cycle-test-"+nonce.ToString("N");
        static byte[] Receive(PipeStream pipe,int length)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var bytes=new byte[length];
            pipe.ReadExactlyAsync(bytes,timeout.Token).AsTask().GetAwaiter().GetResult();
            return bytes;
        }
        static void Send(PipeStream pipe,byte[] bytes)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            pipe.WriteAsync(bytes,timeout.Token).AsTask().GetAwaiter().GetResult();
        }

        static LabCycleOrigin CrashOrigin(Guid nonce)=>LabCycleOrigin.Fixture(4) with{Container=nonce};
        static LabCycle CrashPlan(Guid nonce,LabLiveTarget? target,out LabCycleRevision[][] rows)
        {
            rows=new LabCycleRevision[8][];
            rows[0]=[];
            for(int xid=2;xid<=8;xid++)rows[xid-1]=Sized(xid,xid==7?100:150);
            var cycle=LabCycle.Start(CrashOrigin(nonce),rows[1]);
            for(int xid=2;xid<=7;xid++)
            {
                target?.Publish(cycle);
                cycle=cycle.Next(rows[xid]);
            }
            return cycle;
        }

        internal static int CrashChild()
        {
            var nonce=Guid.ParseExact(Environment.GetEnvironmentVariable(Boot)??"","N");
            Require(nonce!=Guid.Empty && abandoned==null,"missing one-shot child challenge");
            string exe=LocalRunner();
            using var pipe=new NamedPipeClientStream(".",Channel(nonce),PipeDirection.InOut,
                PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            pipe.Connect(10000);
            using var self=Process.GetCurrentProcess();
            var info=new nint[6];
            int size=info.Length*IntPtr.Size;
            Require(NtQueryInformationProcess(self.SafeHandle,0,info,size,out int used)==0 && used==size &&
                info[4]==self.Id && info[5]>0 && info[5]<=int.MaxValue,"unknown parent");
            Require(GetNamedPipeServerProcessId(pipe.SafePipeHandle,out uint server) && info[5]==server,
                "pipe not owned by actual parent");
            using var parent=Process.GetProcessById((int)server);
            Require(!parent.HasExited && parent.StartTime<=self.StartTime &&
                string.Equals(parent.MainModule?.FileName,exe,StringComparison.OrdinalIgnoreCase),"parent apphost mismatch");
            Send(pipe,[..nonce.ToByteArray(),..Module.ToByteArray()]);
            var ack=Receive(pipe,33);
            var stop=(LabCycleStage)ack[32];
            Require(new Guid(ack.AsSpan(0,16))==nonce && new Guid(ack.AsSpan(16,16))==Module &&
                Enum.IsDefined(stop) && !parent.HasExited,"parent did not authorize this child");

            var target=new LabLiveTarget(CrashOrigin(nonce));
            try
            {
                var plan=CrashPlan(nonce,target,out _);
                Require(target.Generation==7 && target.CurrentSha256==plan.PreviousSha256 &&
                    Hash(target.ReadVerified())==plan.PreviousSha256,"verified predecessor");
                byte[] journal=LabCycleJournal.Encode(plan);
                Guid record=Guid.NewGuid();
                using(var pin=WorkspaceFileGuard.Open(Path.Combine(target.Folder,record.ToString("N")+".apfswork"),true))
                {
                    Require(pin.Stream.Length==0 && pin.AvailableBytes()>=journal.Length+(128L<<20),"new journal space");
                    pin.Stream.Write(journal);
                    pin.Stream.Flush(true);
                    var read=new byte[journal.Length];
                    pin.Stream.Position=0;
                    pin.Stream.ReadExactly(read);
                    Require(pin.Stream.Length==journal.Length && read.AsSpan().SequenceEqual(journal),"durable recovery record");
                }
                Guid folder=Guid.ParseExact(Path.GetFileName(target.Folder)["fresh-apfs-".Length..],"N");
                Guid file=Guid.ParseExact(Path.GetFileNameWithoutExtension(target.FileName),"N");
                Send(pipe,[..folder.ToByteArray(),..file.ToByteArray(),..record.ToByteArray()]);
                Require(Receive(pipe,32).AsSpan().SequenceEqual(Convert.FromHexString(Hash(journal))) &&
                    !parent.HasExited,"parent did not verify this journal");
                if(stop!=LabCycleStage.Blank)
                {
                    try
                    {
                        target.Publish(plan,stage=>{if(stage==stop)throw new Cut();});
                        throw new InvalidOperationException("missed interruption");
                    }
                    catch(Cut){Require(target.Failed,"interrupted transaction did not latch");}
                }
                Require(target.Generation==7 && target.CurrentSha256==plan.PreviousSha256,"no false acknowledgement");
                abandoned=target;
                return InterruptedExit;
            }
            finally{if(abandoned==null)target.Dispose();}
        }

        internal static void CrashProcesses()
        {
            string exe=LocalRunner();
            using var bin=new InputPath(Path.GetDirectoryName(exe)!);
            using var apphost=bin.OpenFile("Apfs.Tests.exe",true);
            using var assembly=bin.OpenFile("Apfs.Tests.dll",true);
            var seen=new HashSet<Guid>();
            long total=0;
            foreach(var stop in Enum.GetValues<LabCycleStage>())
            {
                Guid nonce=Guid.NewGuid();
                // Parent generates its own trusted record before the child
                // starts, independent of every byte the latter will report.
                var plan=CrashPlan(nonce,null,out var rows);
                var journal=LabCycleJournal.Encode(plan);
                string trusted=Hash(journal);
                total+=journal.Length+plan.ExpectedSize;
                Require(total<110L<<20 && plan.Generation==8 && CurrentRun(plan.Snapshot(LabCycleStage.Clean)).Start==91,
                    "bounded cut on a real reuse generation");
                using var pipe=new NamedPipeServerStream(Channel(nonce),PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous);
                var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,
                    WorkingDirectory=Environment.CurrentDirectory,RedirectStandardOutput=true,RedirectStandardError=true};
                start.ArgumentList.Add("lab-crash-child");
                start.Environment[Boot]=nonce.ToString("N");
                using var child=Process.Start(start)??throw new IOException("cannot start isolated child");
                var stdout=child.StandardOutput.ReadToEndAsync();
                var stderr=child.StandardError.ReadToEndAsync();
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var connected=pipe.WaitForConnectionAsync(timeout.Token);
                if(Task.WhenAny(connected,child.WaitForExitAsync(timeout.Token)).GetAwaiter().GetResult()!=connected)
                    throw new IOException(child.HasExited?"child startup: "+stderr.GetAwaiter().GetResult():"child handshake timeout");
                connected.GetAwaiter().GetResult();
                Require(GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint client) && client==child.Id &&
                    !child.HasExited && string.Equals(child.MainModule?.FileName,exe,StringComparison.OrdinalIgnoreCase),
                    "not the exact test child");
                var hello=Receive(pipe,32);
                Require(new Guid(hello.AsSpan(0,16))==nonce && new Guid(hello.AsSpan(16))==Module,"wrong child or assembly");
                Send(pipe,[..hello,(byte)stop]);
                var ids=Receive(pipe,48);
                Guid folder=new(ids.AsSpan(0,16)),container=new(ids.AsSpan(16,16)),record=new(ids.AsSpan(32,16));
                Require(new[]{folder,container,record}.All(id=>id!=Guid.Empty && seen.Add(id)) && !child.HasExited,
                    "unexpected test file identities");
                string dir=Path.Combine(Environment.CurrentDirectory,"artifacts","scratch","fresh-apfs-"+folder.ToString("N"));
                using var pin=new InputPath(dir);
                string name=container.ToString("N")+".apfswork",log=record.ToString("N")+".apfswork";
                using var held=new ImageSource(Path.Combine(dir,log));
                Require(held.Length==journal.Length,"journal size before release");
                var bytes=new byte[journal.Length];
                held.Read(0,bytes);
                Require(bytes.AsSpan().SequenceEqual(journal) && Hash(bytes)==trusted,"independent journal before release");
                Console.WriteLine($"CUT  {stop}  {Path.GetFileName(dir)}  {name}  {log}  {trusted}");
                Send(pipe,Convert.FromHexString(trusted));
                Require(child.WaitForExit(60000) && Task.WaitAll([stdout,stderr],5000),"child did not exit cleanly");
                Require(child.ExitCode==InterruptedExit && stdout.Result=="" && stderr.Result=="",
                    $"missing intentional exit: {child.ExitCode} {stdout.Result} {stderr.Result}");

                using var file=new ImageSource(Path.Combine(dir,name));
                Require(file.Length==plan.ExpectedSize,"physical container size");
                var raw=new byte[file.Length];
                file.Read(0,raw);
                var expected=plan.Snapshot(stop);
                Require(file.SameFile && raw.AsSpan().SequenceEqual(expected) && Hash(raw)==Hash(expected),
                    "unexpected persisted stage "+stop);
                held.Read(0,bytes);
                Require(held.SameFile && Hash(bytes)==trusted,"journal remained pinned through child exit");
                var result=LabCycleJournal.Recover(bytes,trusted,raw);
                Require(result.LastComplete==stop && result.ObservedSha256==Hash(raw) &&
                    result.PreviousSha256==plan.PreviousSha256 && result.FinalSha256==plan.FinalSha256 &&
                    result.Rollback.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Blank)) &&
                    result.Forward.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Clean)),"exact recovered endpoints");
                if(stop==LabCycleStage.Blank)Observe(raw,rows,7);
                else if(stop<LabCycleStage.Checkpoint)PriorReads(raw,rows,7);
                else Observe(raw,rows,8);
                Observe(result.Rollback,rows,7);
                Observe(result.Forward,rows,8);
                Console.WriteLine($"RECOVERED  {stop}  {result.State}  {result.ObservedSha256}  {result.PreviousSha256}  {result.FinalSha256}");
            }
            Console.WriteLine($"CRASHFILES  {total} bytes");
        }
    }
}
