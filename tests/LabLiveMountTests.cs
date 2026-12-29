using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

// Exactly one fixed seed, one exclusive journal and one disposable physical test
// file. File system callbacks never open their own drive. The external process
// holds the REPORT handle open until the host has inspected each result.
internal static partial class Suite
{
    static partial class CycleCases
    {
        sealed partial class CycleDriveRun
        {
            sealed class StopPoint(LabCycleStage stage)
            {
                internal readonly TaskCompletionSource<int> Arrived=new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal readonly TaskCompletionSource Continue=new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal void Reach(LabCycleStage at,int xid)
                {
                    if(at!=stage)return;
                    Require(Arrived.TrySetResult(xid),"checkpoint barrier reached twice");
                    Continue.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
                }
            }

            sealed class NativeBarrier(LabLiveCycle live,LabLiveTarget target,WorkspaceTree tree)
            {
                readonly object sync=new();
                StopPoint? armed;
                readonly List<object> steps=[];
                internal int Drains {get;private set;}
                internal Exception? Error {get;private set;}
                internal int Accepted=>target.Generation;
                internal long Saved=>live.Generation;
                internal string Digest=>target.CurrentSha256;
                internal void Arm(StopPoint point)
                {
                    lock(sync)
                    {
                        Require(armed==null && Drains==0 && Error==null,"no overlapping probes");
                        armed=point;
                    }
                }
                internal void Publish(bool final)
                {
                    lock(sync)
                    {
                        try
                        {
                            if(Drains!=0 || Error!=null)throw new InvalidOperationException("terminal barrier");
                            long generation=tree.Generation;
                            var plan=live.Prepare();
                            if(plan!=null)
                            {
                                var pause=armed;
                                armed=null;
                                string hash=target.Publish(plan,stage=>pause?.Reach(stage,plan.Generation));
                                var bytes=target.ReadVerified();
                                Require(bytes.Length==Size && Hash(bytes)==hash && plan.FinalSha256==hash &&
                                    plan.Generation==target.Generation,"readback before accepting");
                                // The actual file bytes must parse as a self-contained current APFS.
                                using var view=new BufferSource(bytes);
                                CheckVolume(view,plan.Generation);
                                live.Accept(plan,hash);
                            }
                            else Require(Hash(target.ReadVerified())==Digest,"unchanged barrier");
                            Require(live.Generation==generation && generation==tree.Generation &&
                                tree.CommittedLog.Fingerprint!=null && !target.Failed,"commit bound to this exact log");
                            steps.Add(new{final,generation,xid=Accepted,changed=plan!=null,sha256=Digest});
                            if(final)Drains++;
                        }
                        catch(Exception e){Error=e;throw;}
                    }
                }
                internal (byte[] Data,int Xid,long Generation,string Hash) Capture()
                {
                    lock(sync)
                    {
                        Require(Error==null && !target.Failed && armed==null,"verified capture");
                        return(target.ReadVerified(),Accepted,Saved,Digest);
                    }
                }
                internal string Report(){lock(sync)return JsonSerializer.Serialize(steps);}
            }

            static Catalog CheckVolume(ISource view,int xid)
            {
                var box=new Container(view);
                int n=Math.Min(3,xid);
                Require(view.Length==Size && box.Uuid==ContainerId && box.Latest.Xid==(ulong)xid &&
                    box.Checkpoints.Select(x=>checked((int)x.Xid)).Order().SequenceEqual(
                        Enumerable.Range(xid-n+1,n)),"retained checkpoint list");
                Catalog? current=null;
                foreach(var cp in box.Checkpoints)
                {
                    var selection=box.Inspect(cp);
                    var catalog=selection.Read(selection.Volumes.Single());
                    Require(catalog.Volume.Uuid==VolumeId && catalog.Volume.Xid==cp.Xid &&
                        catalog.Historical==(cp.Xid!=(ulong)xid) && !catalog.Partial &&
                        selection.CheckSpace(catalog) is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0},
                        "all retained checkpoints have complete and consistent allocation");
                    catalog.Verify();
                    if(!catalog.Historical)current=catalog;
                }
                return current??throw new IOException("no current catalog");
            }

            FreshReceipt StoreLive(NativeBarrier sink,int phase,string label)
            {
                // Snapshot taken before letting the client close or modify any further handles.
                var state=sink.Capture();
                string file=label+".apfs";
                Require(Hash(state.Data)==state.Hash && state.Xid>1 && state.Generation>0,"fully accepted mirror");
                using(var fresh=FreshImageFile.Create(Local(file),Size))
                {
                    fresh.Append(state.Data);
                    using(var view=fresh.Seal())
                    {
                        Require(fresh.Sha256==state.Hash,"independent sealed copy");
                        CatalogCheck(CheckVolume(view,state.Xid),phase,false,(ulong)state.Xid);
                    }
                    fresh.Commit();
                }
                var receipt=new FreshReceipt(file,state.Hash,Payloads(phase).Select(p=>
                    new FreshAppFile(Original(p.Key),p.Value.Length,Hash(p.Value))).ToArray());
                using(var view=new ImageSource(Local(file)))
                {
                    CatalogCheck(CheckVolume(view,state.Xid),phase,false,(ulong)state.Xid);
                    byte[] bytes=new byte[Size];
                    view.Read(0,bytes);
                    Require(view.SameFile && state.Data.AsSpan().SequenceEqual(bytes),"exported mirror not changed");
                }
                Record(file+".json",JsonSerializer.Serialize(receipt));
                Console.WriteLine($"{file}  {state.Hash}  XID {state.Xid}  log {state.Generation}");
                return receipt;
            }

            // Only query the drive just created by this host. No file opens
            // with write access and no raw device paths on the probe thread.
            static long ProbeVolume(int phase,char letter,string device,uint serial,long capacity,long free)
            {
                if(Mapping(letter)!=device)throw new IOException("Drive changed before query.");
                var volume=new DriveInfo(letter.ToString());
                var elapsed=Stopwatch.StartNew();
                switch(phase)
                {
                    case 2:DriveLetters.CheckWorkspace(letter,serial);break;
                    case 3:
                        if(volume.AvailableFreeSpace!=free || volume.TotalSize!=capacity)
                            throw new IOException("Stale drive space.");
                        break;
                    case 4:
                        if(string.IsNullOrWhiteSpace(volume.VolumeLabel) || volume.DriveFormat!="APFS-LOCAL")
                            throw new IOException("Unexpected Windows volume.");
                        break;
                    case 5:
                        if(!volume.IsReady || !volume.RootDirectory.Exists)throw new IOException("Drive root not ready.");
                        break;
                    default:throw new ArgumentOutOfRangeException(nameof(phase));
                }
                elapsed.Stop();
                if(Mapping(letter)!=device)throw new IOException("Drive changed after query.");
                return elapsed.ElapsedMilliseconds;
            }

            int ExerciseLive(string childScript,FreshReceipt seed,WorkspaceMount mounted,NativeBarrier sink,bool queries)
            {
                char letter=mounted.Letter;
                uint serial=mounted.Serial;
                string nonce=Guid.NewGuid().ToString("D"),device=Mapping(letter);
                using var host=Process.GetCurrentProcess();
                var info=new ProcessStartInfo("python.exe")
                {
                    UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=folder,
                    RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                    StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,
                    StandardErrorEncoding=Encoding.UTF8,ArgumentList={"-I","-B","-X","utf8",childScript}
                };
                using var child=Process.Start(info)??throw new IOException("Cannot start test child.");
                var error=child.StandardError.ReadToEndAsync();
                var transcript=new List<string>();
                var pending=new List<StopPoint>();
                int lateQueries=0;
                void Current()
                {
                    if(sink.Error!=null)throw new IOException("Native barrier failed.",sink.Error);
                    mounted.Check();
                    Require(!child.HasExited && Mapping(letter)==device,"pinned application and mount");
                }
                string Read(Task<string?> task)
                {
                    string? line=task.WaitAsync(TimeSpan.FromSeconds(75)).GetAwaiter().GetResult();
                    if(line==null)throw new IOException("Live client ended without response. "+mounted.Failure,sink.Error);
                    transcript.Add(line);
                    return line;
                }
                try
                {
                    var binding=JsonSerializer.Serialize(new
                    {
                        pid=child.Id,host=host.Id,started=host.StartTime.ToFileTimeUtc(),exe=Environment.ProcessPath,
                        nonce,run,readOnly=false,phase=2,xid=1,letter,serial,device,ids=new Dictionary<string,ulong>(),
                        container=ContainerId,volume=VolumeId,image=seed.SHA256
                    });
                    child.StandardInput.WriteLine(binding);
                    Require(Read(child.StandardOutput.ReadLineAsync())==nonce,"live child challenge");
                    Current();
                    Require(mounted.Tree.Generation==0 && mounted.Counters.Writes==0,"no writes during pending mount");
                    mounted.Activate();
                    child.StandardInput.WriteLine(nonce);
                    int previous=1;
                    for(int phase=2;phase<=5;phase++)
                    {
                        string command="READY "+phase+" "+nonce;
                        Require(Read(child.StandardOutput.ReadLineAsync())==command,"ready for flush "+phase);
                        Current();
                        Require(mounted.Counters.Activity.OpenReadHandles>0 && !mounted.TryDrain(),"active writer forbids detach");
                        var point=new StopPoint(phase%2==0?LabCycleStage.Checkpoint:LabCycleStage.Clean);
                        pending.Add(point);
                        int before=sink.Accepted;
                        sink.Arm(point);
                        var reply=child.StandardOutput.ReadLineAsync();
                        child.StandardInput.WriteLine(command);
                        Task<long>? readVolume=null;
                        bool answered=false;
                        try
                        {
                            int first=Task.WaitAny([point.Arrived.Task,reply],TimeSpan.FromSeconds(30));
                            if(first!=0)throw new IOException($"No in-flight barrier at phase {phase}, winner {first}, "+
                                $"XID {sink.Accepted}, log {mounted.Tree.Generation}/{sink.Saved}.",sink.Error);
                            Require(!reply.Wait(220) && !child.HasExited && sink.Accepted==before &&
                                point.Arrived.Task.Result==before+1,"no success until the checkpoint is verified");
                            if(queries)
                            {
                                var management=Task.Factory.StartNew(()=>
                                {
                                    try{mounted.ReadState(()=>throw new IOException("Stale state during checkpoint."),query:true);}
                                    catch(WorkspacePublishingException){return true;}
                                    return false;
                                },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
                                Require(management.Wait(1500) && management.Result && !mounted.Stopping.IsCompleted &&
                                    mounted.Failure==null,"inventory reports progress without interrupting the host");
                                var quota=mounted.Tree.AdmissionSpace??throw new IOException("No native quota.");
                                int query=phase;
                                readVolume=Task.Factory.StartNew(()=>ProbeVolume(query,letter,device,serial,
                                    quota.CapacityBytes,quota.RemainingBytes),CancellationToken.None,
                                    TaskCreationOptions.LongRunning,TaskScheduler.Default);
                                answered=readVolume.Wait(1500);
                                Require(!reply.IsCompleted && !child.HasExited && sink.Accepted==before &&
                                    !point.Continue.Task.IsCompleted,"query must not release a flush");
                            }
                        }
                        finally{point.Continue.TrySetResult();}
                        if(readVolume!=null)
                        {
                            long ms=readVolume.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                            Console.WriteLine($"QUERY  phase={phase} completedWhileHeld={answered} durationMs={ms}");
                            if(!answered)lateQueries++;
                        }
                        using var response=JsonDocument.Parse(Read(reply));
                        var row=response.RootElement;
                        Current();
                        Require(row.GetProperty("nonce").GetString()==nonce && row.GetProperty("phase").GetInt32()==phase &&
                            row.GetProperty("flushed").GetBoolean(),"response challenge and phase");
                        CheckIds(row.GetProperty("ids").Deserialize<Dictionary<string,ulong>>()!,WorkspaceIds(mounted.Tree,phase));
                        var hashes=Payloads(phase).ToDictionary(p=>p.Key,p=>Hash(p.Value));
                        Require(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(hashes),row.GetProperty("files")),
                            "matching Windows bytes");
                        Require(sink.Accepted>previous && sink.Accepted>=before+1 && sink.Saved==mounted.Tree.Generation &&
                            mounted.Counters.Activity.OpenReadHandles>0,"exact committed generation before application close");
                        StoreLive(sink,phase,"live-"+phase);
                        previous=sink.Accepted;
                        child.StandardInput.WriteLine("NEXT "+phase+" "+nonce);
                    }
                    child.StandardInput.Close();
                    Require(child.WaitForExit(10000) && child.ExitCode==0 && child.StandardOutput.ReadToEnd().Length==0,
                        "live application exit");
                    return lateQueries;
                }
                finally
                {
                    foreach(var point in pending)point.Continue.TrySetResult();
                    child.StandardInput.Close();
                    Record("client.json",JsonSerializer.Serialize(transcript));
                    if(child.WaitForExit(5000) && error.Wait(5000))
                    {
                        Record("client.stderr",error.Result);
                        if(error.Result.Length>0)Console.Error.WriteLine(error.Result);
                    }
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            void ExerciseCallbacks(NativeBarrier sink,WorkspaceTree tree)
            {
                string? error=null;
                var fs=new WorkspaceFileSystem(tree,123,new MountCounters(),e=>error=e,publish:sink.Publish);
                void Sync()
                {
                    int status=fs.Flush(null!,null!,out _);
                    if(status!=0 || error!=null)throw new IOException($"Callback {status:X8} {error}",sink.Error);
                }
                string PathOf(string name)=>Original(name).Replace('/','\\');
                WorkspaceTree.Node Entry(string name)=>tree.Find(PathOf(name))??throw new IOException("Missing "+name);
                void Add(string name,byte[] bytes)=>tree.Write(tree.Create(PathOf(name),false,0),0,bytes);
                Sync();
                Require(sink.Accepted==1 && sink.Saved==0,"clean initial flush");
                for(int phase=2;phase<=5;phase++)
                {
                    var files=Payloads(phase);
                    switch(phase)
                    {
                        case 2:
                            Add(Pin,files[Pin]);
                            tree.Create(PathOf(home),true,0);
                            Add("draft.tmp",files[Report]);
                            tree.Rename(Entry("draft.tmp"),PathOf(Report),false);
                            foreach(var name in new[]{Data,Initial,Again})Add(name,files[name]);
                            break;
                        case 3:
                            tree.Write(Entry(Report),0,files[Report]);
                            tree.Resize(Entry(Data),files[Data].Length);
                            tree.Rename(Entry(Initial),PathOf(Renamed),false);
                            break;
                        case 4:
                            tree.Write(Entry(Report),0,files[Report]);
                            tree.Delete(Entry(Again));
                            break;
                        case 5:
                            Add(Again,files[Again]);
                            break;
                    }
                    Sync();
                    StoreLive(sink,phase,"callback-"+phase);
                    Sync();
                    Require(sink.Accepted==phase && sink.Saved==tree.Generation,"repeated flush does not advance");
                }
                tree.Write(Entry(Report),0,Payloads(5)[Report]);
                Require(sink.Saved<tree.Generation && fs.Drain() && sink.Saved==tree.Generation &&
                    sink.Drains==1 && sink.Accepted==6 && !fs.Drain(),"catch last unflushed change at drain");
            }

            internal void LiveRun(string? childScript,bool queries)
            {
                var origin=LabCycleOrigin.Fixture(4);
                var seed=Save(LabCycle.Start(origin,[]).Snapshot(LabCycleStage.Blank),1,LabCycle.BlankSha256(origin));
                using var source=Session.Image(Local(seed.Image));
                string identity=Open(source,seed,1);
                using var guard=WorkspaceFileGuard.Open(Local("live.apfswork"),true);
                using var log=new WorkspaceLog(guard.Stream,identity,true);
                var tree=new WorkspaceTree(source.Catalog!,log,guard.AvailableBytes);
                if(queries)tree.Bind(new BlankVolumeAdmission(LabCycle.PayloadPages(4)));
                int lateQueries=0;
                var live=new LabLiveCycle(origin,source,tree,guard);
                using var target=new LabLiveTarget(origin);
                var sink=new NativeBarrier(live,target,tree);
                Console.WriteLine("TARGET "+Path.GetFileName(target.Folder));
                char? letter=null;
                try
                {
                    if(childScript==null)ExerciseCallbacks(sink,tree);
                    else
                    {
                        letter="TUVWXYZ".First(DriveLetters.Free);
                        using var mounted=WorkspaceMount.Start(tree,letter.Value,pending:true,publish:sink.Publish);
                        lateQueries=ExerciseLive(childScript,seed,mounted,sink,queries);
                        Require(SpinWait.SpinUntil(mounted.TryDrain,15000),"final barrier with no remaining handles");
                        Require(sink.Drains==1 && sink.Saved==tree.Generation && mounted.Counters.Errors==0 &&
                            !tree.Failed && !target.Failed && !mounted.TryDrain(),"exactly one final barrier");
                    }
                }
                finally
                {
                    Record("barriers.json",sink.Report());
                    if(letter.HasValue)Released(letter.Value);
                }
                StoreLive(sink,5,"final");
                Unchanged(seed,1);
                var receipt=WorkspaceReceipt.Capture(log,guard.Stream,identity,log.Fingerprint);
                Require(receipt.Generation==sink.Saved && live.Prepare()==null && source.WorkspaceIdentity()==identity,
                    "final journal and stable source");
                Record("live.receipt.json",JsonSerializer.Serialize(receipt));
                Require(!queries || childScript!=null && lateQueries==0,"volume queries stalled behind the APFS flush");
            }
        }
    }
}
