using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Real in-process WinFsp host, real NTFS index and private journal. No
    // device discovery or elevation. The only source is this pinned demo fed
    // through SessionChannel. The independent client pins APFS-LOCAL handles.
    public static async Task IndexedDriveTests()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"dedicated private drive tests only");
        const string hash="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        static string Sha(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        byte[] image=File.ReadAllBytes(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        Require(Sha(image)==hash,"fixed session source");
        Guid volume=new Container(new BufferSource(image)).OpenBest().Volumes.Single().Uuid;
        var origin=MockDevice() with{PartitionNumber=7};
        Guid run=Guid.NewGuid();
        string dir=PrivatePartitionFolder();
        string path=Path.Combine(dir,"source.apfsidx"),fullLog=Path.Combine(dir,"本地改动.apfswork");
        PartitionIndexReceipt receipt;
        using(var power=DevicePower.ForCheck(out _))
        using(var pipe=new SessionChannel(image))
        using(var raw=PartitionSource.ForPowerCheck(pipe,origin,power))
        using(var capture=Session.FinishPhysical(raw))
            receipt=capture.CreatePartitionIndex(volume,path,hash,()=>new([origin],[]));

        string PairFile(bool empty)=>Path.Combine(dir,empty?"empty.apfsdevice":"written.apfsdevice");
        string? saved=null,files=null,emptyCode=null,fullCode=null;
        long commits=0;
        foreach(string phase in new[]{"wrong-index","different-checkpoint","empty-new","empty-reopen","write","old-receipt","reopen",
            "stale-pair","paired-reopen","changed-before-active",
            "changed-before-release","exit-at-close"})
        {
            bool empty=phase is "empty-new" or "empty-reopen";
            string log=empty?Path.Combine(dir,"空工作区.apfswork"):fullLog;
            if(phase=="write")saved=null;
            bool create=phase is "wrong-index" or "different-checkpoint" or "empty-new" or "write",probeExit=false;
            char letter="TUVWXYZ".First(DriveLetters.Free);
            var device=create?origin:origin with{DiskNumber=65533};
            var connected=device;
            var chosen=new DeviceVolume(device.PartitionId,receipt.ContainerId,receipt.Checkpoint,
                volume,receipt.VolumeXid,"demo");
            if(phase=="different-checkpoint")chosen=chosen with{Checkpoint=receipt.Checkpoint+1};
            var request=(chosen.Attach(device,letter,path,phase=="wrong-index"?new('A',64):receipt.IndexSha256,
                log,create,phase=="old-receipt"?new('B',64):saved) with{Device=device with{HardwareToken=null}}).Validate(true);
            if(phase is "paired-reopen" or "stale-pair")
            {
                var parsed=DeviceWorkspaceReceipt.Load(PairFile(phase=="stale-pair"));
                Require(parsed.Encode()==(phase=="stale-pair"?emptyCode:fullCode),"exact receipt file after detach");
                Require(parsed.Matches(device,chosen),"current GPT selection matches across a disk number change");
                request=(parsed.Reopen(device,volume,letter,path,log) with{Device=device with{HardwareToken=null}}).Validate(true);
            }
            var child=new ExitSignal(probe:()=>probeExit);
            using var power=DevicePower.ForCheck(out _);
            using var channel=new SessionChannel(image,child.Fire);
            using var raw=PartitionSource.ForExitCheck(channel,device,child.Watch,power);
            using var session=Session.FinishPhysical(raw);
            var host=new HostedDrive();
            var watch=Stopwatch.StartNew();
            string point="prepare";
            string? refusal=null;
            DriveStatus? receiptStatus=null;
            int queries=0;
            DiscoveryReport Inventory(){queries++;return new([connected],[]);}
            try
            {
                await host.PrepareOpened(request,letter,session,Inventory,_=>Task.CompletedTask,default);
                var start=host.Current();
                Require(DeviceWorkspace.Ready(request,start) && start.WorkspaceGeneration==commits &&
                    start.Writes==0 && start.DeviceWorkspace?.PartitionNumber==7,"verified preparation");
                Require(phase is not ("wrong-index" or "different-checkpoint" or "old-receipt" or "stale-pair"),"rejected before attachment");
                point="activate";
                if(phase=="changed-before-active")connected=origin;
                host.Activate();
                var active=DriveController.ActivationResult(start,new("ready",start.SessionId,Status:host.Current()));
                Require(phase!="changed-before-active","must reject before activation");
                DriveLetters.CheckWorkspace(letter,active.VolumeSerialNumber);
                point="client";
                if(phase is "write" or "reopen" or "paired-reopen")
                {
                    string response=await ExternalJournalClient(phase,active,run,dir);
                    if(create)files=response;
                    Require(files==response,"all files independently reopened");
                }
                var last=host.Current();
                Require(last.Errors==0 && DriveController.SameDrive(start,last),"stable identity and no error");
                if(phase=="write")Require(last.Writes>0 && last.BytesWritten>14000 &&
                    last.WorkspaceGeneration>8,"changes recorded in journal");
                else Require(last.Writes==0 && last.WorkspaceGeneration==commits,"reopen only");
                var offer=DriveController.DeviceReleaseOffer(DriveController.DetachRequest(active),last);
                var answer=DriveController.AcceptDeviceRelease(active,offer);
                DriveController.ConfirmDeviceRelease(offer,answer,default);
                Reject<OperationCanceledException>(()=>host.TryDrain(new(true)),"expired release blocked");
                using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                Require(SpinWait.SpinUntil(()=>host.TryDrain(budget.Token),8000),"release test handles");
                point="release";
                if(phase=="changed-before-release")connected=origin;
                if(phase=="exit-at-close")probeExit=true;
                receiptStatus=await host.FinishDetachAsync(last,true);
                Require(empty || phase is "write" or "reopen" or "paired-reopen","no false acknowledgement");
                if(empty)Require(receiptStatus is {WorkspaceBytes:4096,WorkspaceGeneration:0} &&
                    receiptStatus.WorkspaceSha256==start.DeviceWorkspace!.OpeningWorkspaceSha256,
                    "empty journal can be detached and reopened with the original header hash");
                Require(DriveController.ValidReceipt(receiptStatus,true) && DriveController.SameDrive(last,receiptStatus) &&
                    receiptStatus.WorkspaceSha256!=null && !session.InterruptedBeforeClose,"fresh verified detach");
                commits=receiptStatus.WorkspaceGeneration;
                var code=DeviceWorkspaceReceipt.Capture(receiptStatus).Encode();
                if(create)
                {
                    DeviceWorkspaceReceipt.Capture(receiptStatus).SaveNew(PairFile(empty));
                    saved=receiptStatus.WorkspaceSha256;
                    if(empty)emptyCode=code;
                    else fullCode=code;
                }
                else Require(code==(empty?emptyCode:fullCode),"paired receipt stable after closing a read-only client");
                Require(receiptStatus.WorkspaceSha256==saved && commits==last.WorkspaceGeneration,"matching log on reopen");
            }
            catch(Exception error) when(error is IOException or InvalidDataException)
            {
                refusal=error.ToString();
                bool expected=phase switch
                {
                    "wrong-index"=>point=="prepare" && !File.Exists(log) && refusal.Contains("分区索引的长度"),
                    "different-checkpoint"=>point=="prepare" && !File.Exists(log) && refusal.Contains("其他检查点"),
                    "old-receipt" or "stale-pair"=>point=="prepare" && refusal.Contains("工作区摘要与预存"),
                    "changed-before-active"=>point=="activate" && session.Failed && refusal.Contains("连接期间磁盘编号已变化"),
                    "changed-before-release"=>point=="release" && refusal.Contains("连接期间磁盘编号已变化"),
                    "exit-at-close"=>point=="release" && session.InterruptedBeforeClose &&
                        refusal.Contains("只读助手在关闭通道前"),
                    _=>false
                };
                if(!expected)throw;
            }
            finally
            {
                try{await host.CloseAsync();}
                catch(IOException) when(phase=="changed-before-active" && refusal!=null && session.Failed){}
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"owned WinFsp instance released");
                Require(Sha(image)==hash,"read-only partition never changed");
            }
            await child.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(channel.Closes==1 && await raw.HelperExit==HelperExitStatus.Confirmed &&
                child.Releases==1 && (receiptStatus!=null)==(empty || phase is "write" or "reopen" or "paired-reopen") &&
                (refusal!=null)==(receiptStatus==null),"phase exit proof "+phase);
            Require(Sha(File.ReadAllBytes(path))==receipt.IndexSha256 &&
                (saved==null?!File.Exists(log):Sha(File.ReadAllBytes(log))==saved),"external index and journal hashes");
            Console.WriteLine($"{phase}  {letter}  requests={channel.Requests} scans={queries} generation={commits} "+
                $"hash={receiptStatus?.WorkspaceSha256??"withheld"} elapsed={watch.ElapsedMilliseconds}ms");
        }
        await FinalReadSample(run,dir,hash);
        Console.WriteLine("PASS  indexed WinFsp journal with empty release, external writes, rebind, readback and seven rejected transitions including stale device receipt");
    }

    // Deliberately keep the pre-drain inventory stale while a separate
    // Windows process reads the sealed sample through a read-only letter.
    static async Task FinalReadSample(Guid run,string dir,string hash)
    {
        string sample=Path.GetFullPath(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        for(DirectoryInfo? folder=Directory.GetParent(sample);folder!=null;folder=folder.Parent)
            Require((folder.Attributes&FileAttributes.ReparsePoint)==0,"local project sample folder");
        Require((File.GetAttributes(sample)&(FileAttributes.ReparsePoint|FileAttributes.Offline))==0,"local sample only");
        using var held=File.OpenRead(sample);
        Require(held.Length==4194304 && Convert.ToHexString(SHA256.HashData(held))==hash,"held demo original");
        char letter="TUVWXYZ".First(DriveLetters.Free);
        var host=new HostedDrive();
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            var request=new DriveRequest{Images=[sample],Letter=letter}.Validate(true);
            await host.Prepare(request,letter,null,_=>Task.CompletedTask,budget.Token);
            host.Activate(budget.Token);
            var early=host.Current();
            Require(early.ReadOnly && early.SourceKind=="image" && early.Letter==letter &&
                early.HostPid==Environment.ProcessId && early.Capacity==held.Length,"owned read-only demo");
            await ExternalJournalClient("late-read",early,run,dir);
            var seen=host.Current();
            Require(DriveController.SameConnection(early,seen) && seen.BytesRead>=early.BytesRead+24539 &&
                seen.Reads>early.Reads && seen.Errors==0,"Windows reads between query and drain");
            Require(SpinWait.SpinUntil(()=>host.TryDrain(budget.Token),8000),"read-only reader finished");
            var final=await host.FinishDetachAsync(early,false);
            Require(DriveController.SameConnection(early,final) && final.BytesRead>=seen.BytesRead &&
                final.Reads>=seen.Reads && final.DeniedDataRequests>=seen.DeniedDataRequests &&
                final is {ReadOnly:true,ActiveReads:0,OpenReadHandles:0,Errors:0,BytesWritten:0,WorkspaceSha256:null},
                "read-only detach returns final counters from the same volume");
            Console.WriteLine($"FINAL-READ  {letter} {early.BytesRead} {seen.BytesRead} {final.BytesRead}");
        }
        finally
        {
            await host.CloseAsync();
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"read-only letter released");
            held.Position=0;
            Require(Convert.ToHexString(SHA256.HashData(held))==hash,"unchanged demo after late read");
        }
    }

    static async Task<string> ExternalJournalClient(string phase,DriveStatus state,Guid run,string dir)
    {
        string evidence=phase;
        bool late=phase=="late-read";
        Require(state.ReadOnly==late,"client must use the selected surface");
        if(late || phase=="paired-reopen")phase="reopen";
        string script=Path.GetFullPath(Path.Combine("tools","check-workspace-client.py"));
        Require(phase is "write" or "reopen" && File.Exists(script) &&
            (File.GetAttributes(script)&FileAttributes.ReparsePoint)==0,"project client");
        if(late)DriveLetters.CheckVolume(state.Letter,state.VolumeSerialNumber,false);
        else DriveLetters.CheckWorkspace(state.Letter,state.VolumeSerialNumber);
        var start=new ProcessStartInfo("python.exe")
        {
            CreateNoWindow=true,UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true,
            ArgumentList={"-I","-B","-X","utf8",script,phase,state.Letter.ToString(),
                state.VolumeSerialNumber.ToString(CultureInfo.InvariantCulture),run.ToString("D"),late?"--final-read-demo":"--indexed-demo"}
        };
        using var process=Process.Start(start)??throw new IOException("Client unavailable");
        var output=process.StandardOutput.ReadToEndAsync();
        var error=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await process.WaitForExitAsync(timeout.Token);
        string body=await output,problem=await error;
        void Record(string suffix,string text)
        {
            using var stream=new FileStream(Path.Combine(dir,evidence+suffix),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var writer=new StreamWriter(stream);
            writer.Write(text);
        }
        Record(".json",body);
        Record(".stderr",problem);
        if(process.ExitCode!=0 || problem.Length!=0)throw new IOException(problem);
        using var doc=JsonDocument.Parse(body);
        var result=doc.RootElement;
        Require(result.GetProperty("indexedRead").EnumerateArray().Select(h=>h.GetString()).SequenceEqual([
            "aadbc1232133e274c56601fae738e34b97e099b46ff512105d47df86d02adcb7",
            "9128f768d60ed298de587c3eec74ed3a368d43e585f8b452779b64df41b7e25c"]),
            "Windows verified the independent fragmented and sparse samples");
        Console.WriteLine($"MAPPED  {evidence} 2 file digests on verified Windows volume");
        if(late)
        {
            Require(result.GetProperty("phase").GetString()==evidence && result.EnumerateObject().Count()==2,
                "read-only probe cannot run a journal phase");
            DriveLetters.CheckVolume(state.Letter,state.VolumeSerialNumber,false);
            return body;
        }
        var files=result.GetProperty("files");
        Require(result.GetProperty("directory").GetString()=="DriveTest-"+run.ToString("D") &&
            result.GetProperty("phase").GetString()==phase && result.GetProperty("folder").GetString()=="资料 · 保存" &&
            files.EnumerateObject().Count()==3,"external workspace contents");
        DriveLetters.CheckWorkspace(state.Letter,state.VolumeSerialNumber);
        return files.GetRawText();
    }
}
