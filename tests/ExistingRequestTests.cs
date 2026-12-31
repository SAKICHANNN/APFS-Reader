using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingRequestTests()
    {
        MountRuntime.Prepare();
        int start=count;
        CheckCopyBudget();
        string root=ExistingScratch("existing-request-");
        foreach(bool fold in new[]{false,true})WorkspaceCalls.EditRequest(root,fold);
        Console.WriteLine($"PASS  {count-start} existing drive requests and receipts without a mount");
    }

    static void CheckCopyBudget()
    {
        const long m=1L<<20;
        foreach(long size in new[]{4*m,4*m+4096,512*m,512*m+4096,513*m,516*m,1024*m-4096,
            1024*m,1024*m+4096,2048*m,4096*m-4096,4096*m,4096*m+4096,8192*m,16384*m-4096,16384*m,16384*m+4096,
            32768*m,48000*m,48000*m+4096,65536*m-4096,65536*m})
        {
            long rounded=size<=512*m?size:(size-1)/(4*m)*(4*m)+4*m;
            var full=NativeVolumes.CopyBudget(size,rounded);
            long limit=size>=16384*m?2048*m:size>=4096*m?512*m:size>=1024*m?256*m:128*m;
            Require(ExistingVolume.JournalLimit(size)==limit && ExistingVolume.ReplayLimit(size)==2*limit,
                "edit and replay limits in bytes");
            Require(full.Growth==0 && full.Minimum>rounded+Math.Min(size,limit)+128*m,"full image charge");
            if(size<=512*m)continue;
            var sparse=NativeVolumes.CopyBudget(size,12*m);
            var almost=NativeVolumes.CopyBudget(size,rounded-4*m);
            Require(sparse.Growth==limit+8*m && sparse.Minimum==full.Minimum-rounded+limit+20*m &&
                almost.Growth==4*m && almost.Minimum==full.Minimum,"sparse edit headroom");
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(size,rounded+4*m),"band beyond EOF");
            if(size!=rounded)
                Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(size,size),"undercharged final band");
        }
        foreach(long size in new[]{long.MinValue,4*m-4096,512*m+1,1024*m-1,8192*m+512,65536*m-1,
            65536*m+4096,long.MaxValue})
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(size,4*m),"invalid file size");
        foreach(long seed in new[]{0L,-1,1,4*m+4096,1028*m})
            Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(1024*m,seed),"bad sparse charge");
        Reject<InvalidDataException>(()=>NativeVolumes.CopyBudget(512*m,4*m),"short dense charge");
    }

    static partial class WorkspaceCalls
    {
        // The actual manager/worker serializer, without a pipe, letter probe or host.
        static DrivePipe.Message Wire(DrivePipe.Message message)
        {
            using var stream=new MemoryStream();
            DrivePipe.Send(stream,message,default).GetAwaiter().GetResult();
            stream.Position=0;
            return DrivePipe.Receive(stream,default).GetAwaiter().GetResult();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void EditRequest(string root,bool fold)
        {
            string prefix=Path.Combine(root,fold?"folded":"sensitive");
            string input=prefix+"-source.apfs",target=prefix+"-copy.apfs";
            string journal=NativeVolumes.WorkspacePath(target);
            var seed=ExistingFixture(fold);
            WriteSeed(input,seed);
            static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            string digest=Hash(input),other=new('B',64);
            Reject<ArgumentException>(()=>NativeVolumes.PreviewCopy(input,input),"same path");
            Reject<IOException>(()=>NativeVolumes.PreviewCopy(input,Path.ChangeExtension(target,".img")),
                "refuse a disk target for a flat source");
            Reject<OperationCanceledException>(()=>NativeVolumes.PreviewCopy(input,target,cancel:new(true)),"cancel");
            Reject<ArgumentException>(()=>NativeVolumes.PreviewCopy(input,target,new string('0',64)),"bad hash");
            Reject<InvalidDataException>(()=>NativeVolumes.PreviewCopy(input,target,other),"wrong hash");
            var plan=NativeVolumes.PreviewCopy(input,target,digest.ToLowerInvariant());
            Require(plan.Image==input && plan.Destination==target && plan.SourceSha256==digest &&
                plan.Workspace==journal && !plan.UsesSparseStorage && plan.SeedBytes==seed.Length &&
                plan.ImageBytes==seed.Length && plan.MinimumFreeBytes>plan.ImageBytes+
                    plan.EditBytes+(128L<<20) && plan.EditBytes>0,"checked file names and separate budgets");
            Reject<ArgumentException>(()=>plan.Request('A'),"no reserved letter");
            var planned=plan.Request('q');
            var r=Wire(new("open",Request:planned)).Request!.Validate(true);
            Require(r is {NativeExistingBytes:4194304,Letter:'Q',Checkpoint:4,ExpectedVolumeXid:4} &&
                r.Images.Single()==input && r.NativeBaseSha256==digest && r.NativeTarget==target &&
                r.Workspace==journal && !File.Exists(target) && !File.Exists(journal),"check creates nothing");
            foreach(var invalid in new[]
            {
                r with{NativeExistingBytes=null},r with{NativeExistingBytes=1},
                r with{NativeExistingBytes=4L*1024*1024+1},r with{NativeExistingBytes=(64L<<30)+4096},
                r with{NativeBaseSha256=null},r with{NativeBaseSha256=digest.ToLowerInvariant()},
                r with{NativeBaseSha256=new string('0',64)},r with{Checkpoint=null},r with{ExpectedVolumeXid=5},
                r with{Checkpoint=int.MaxValue,ExpectedVolumeXid=int.MaxValue},r with{Volume=r.ExpectedContainer},
                r with{ExpectedContainer=null},r with{Volume=null},r with{HistoryBytes=4L<<20},
                r with{CheckSpace=false},r with{Partition=2},r with{Letter=null},r with{Workspace=null},
                r with{CreateWorkspace=false},r with{Workspace=journal+".apfswork"},r with{ResourceStreams=true},
                r with{AllowPartial=true},r with{NativeTarget=input,Workspace=NativeVolumes.WorkspacePath(input)},
                r with{Snapshot=4},r with{Images=[input,target]},r with{NativeTarget=null},
                new DriveRequest{Images=[input],NativeExistingBytes=4L<<20}
            })Reject<ArgumentException>(()=>invalid.Validate(true),"mixed request");

            using var host=Session.Image(input);
            var (_,view,volume)=r.SelectVolume(host,default);
            var catalog=host.Read(volume);
            Require(host.CheckSpace().Consistent,"space review before worker staging");
            foreach(var mismatch in new[]{r with{NativeExistingBytes=8L<<20},r with{Volume=Guid.NewGuid()},
                r with{ExpectedContainer=Guid.NewGuid()},r with{Images=[prefix+"-other.apfs"]},
                r with{ExpectedVolumeXid=3,Checkpoint=3}})
                Reject<InvalidDataException>(()=>NativeVolumes.PrepareExisting(mismatch,host,default),"selection changed");
            Reject<IOException>(()=>NativeVolumes.PrepareExisting(r with{NativeBaseSha256=other},host,default),
                "original changed");
            Reject<OperationCanceledException>(()=>NativeVolumes.PrepareExisting(r,host,new(true)),"worker canceled");
            Require(!File.Exists(journal) && !File.Exists(target),"no files on failed selection");
            using(var bound=new FreshImageFile.CopySource(input,target,session:host))
            using(var otherSession=Session.Image(input))
            {
                Reject<InvalidDataException>(()=>bound.Take(input,target,null),"cannot drop the session");
                Reject<InvalidDataException>(()=>bound.Take(input,target,otherSession),"cannot switch sessions");
                bound.Dispose();
                Reject<InvalidOperationException>(()=>bound.Take(input,target,host),"released source");
            }
            var initial=new DriveStatus
            {
                SessionId=Guid.NewGuid(),HostPid=Environment.ProcessId,Letter='Q',StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(input),VolumeName=volume.Name,
                ContainerId=view.Container.Uuid,VolumeId=volume.Uuid,VolumeSerialNumber=123,VolumeXid=volume.Xid,
                Checkpoint=view.Selection.Checkpoint.Xid,Partition=1,Capacity=catalog.Capacity,ReadOnly=false,
                WorkspaceName=Path.GetFileName(journal)
            };
            DriveStatus ended;
            NativePreparationStep[] expectedSteps=[NativePreparationStep.CheckingSource,
                NativePreparationStep.CheckingWorkspace,NativePreparationStep.WritingImage,
                NativePreparationStep.ReadingImage,NativePreparationStep.ComparingImage];
            var messages=new List<string>();
            var (pin,log,tree,image)=NativeVolumes.PrepareExisting(r,host,default,new(messages.Add));
            using(pin)
            using(log)
            using(image)
            {
                var passes=messages.Select(line=>
                {
                    Require(NativeVolumes.TryReadPreparation(line,out var step,out int percent),
                        "phase and percent only");
                    return (step,percent);
                }).ToArray();
                Require(passes.Select(p=>p.step).Distinct().SequenceEqual(expectedSteps) &&
                    passes.GroupBy(p=>p.step).All(g=>g.First().percent==0 && g.Last().percent==100) &&
                    passes.Zip(passes.Skip(1)).All(p=>p.First.step<p.Second.step ||
                        p.First.step==p.Second.step && p.First.percent<p.Second.percent),
                    "five ordered progress passes");
                var counters=new MountCounters();
                var fs=new WorkspaceFileSystem(tree,123,counters,counters.Fail,pending:true,publish:image.Flush);
                DriveStatus Sample(bool closed=false)=>Wire(new("state",Status:NativeVolumes.Describe(
                    initial.SampleWorkspace(counters,log,tree.ReportedFreeBytes,closed),image,tree,closed))).Status!;
                var ready=Sample();
                foreach(var (size,minutes) in new (long,int)[]{((512L<<20)+4096,15),(513L<<20,15),
                    (4L<<30,15),((4L<<30)+4096,30),(8L<<30,30),((8L<<30)+4096,45),(16L<<30,60),
                    ((16L<<30)+4096,60),(32L<<30,60),((64L<<30)-4096,60),(64L<<30,60)})
                {
                    var resized=Wire(new("open",Request:r with{NativeExistingBytes=size})).Request!.Validate(true);
                    var status=ready with{Capacity=size,NativeCapacityBytes=size};
                    Require(resized.NativeExistingBytes==size && !NativeVolumes.Ready(resized,ready) &&
                        DriveController.FinalWait(status)==TimeSpan.FromMinutes(minutes),
                        "aligned private image request and bounded detach");
                }
                Require(NativeVolumes.Ready(r,ready) && ready.NativeExistingSha256==digest &&
                    !NativeVolumes.Ordinary(ready) && !NativeVolumes.HasPublicationReceipt(ready) &&
                    ready.VolumeName==plan.VolumeName && ready.NativeFreeBytes==plan.EditBytes &&
                    ready.NativeCapacityBytes==plan.ImageBytes && ready.VolumeId==plan.VolumeId &&
                    ready.ContainerId==plan.ContainerId && ready.Checkpoint==plan.Checkpoint &&
                    !File.Exists(target),"pending checked copy");
                foreach(var candidate in new[]{ready with{SourceName="different.apfs"},
                    ready with{NativeExistingSha256=other},ready with{NativeExistingSha256=null},
                    ready with{NativeTargetName="another.apfs"},ready with{Capacity=8L<<20,NativeCapacityBytes=8L<<20},
                    ready with{NativeXid=5},ready with{NativeGeneration=1},ready with{WorkspaceBytes=8192}})
                    Require(!NativeVolumes.Ready(r,candidate),"bind the exact new drive");
                fs.Activate();
                if(!fold)
                {
                    Require(fs.Open(@"\empty",0,Edit,out var n,out var h,out _,out _)==0,"open original");
                    Require(fs.SetFileSize(n,h,4097,false,out _)==0 && fs.Flush(n,h,out _)==0,"flush extension");
                    fs.Cleanup(n,h,@"\empty",0);
                    fs.Close(n,h);
                    var active=Sample();
                    Require(active.NativeXid==5 && active.NativeSha256==null && DriveController.SameDrive(ready,active) &&
                        !NativeVolumes.Ready(r,active) && !File.Exists(target),"active update");
                }
                Require(fs.Drain(),"final drain");
                ended=Sample(true);
                Require(DriveController.SameDrive(ready,ended) && NativeVolumes.HasPublicationReceipt(ended) &&
                    !DriveController.SameDrive(ready,ended with{NativeExistingSha256=other}) &&
                    !NativeVolumes.Valid(ended,false) && (ended.NativeSha256==digest)==fold,"clean release");
                foreach(var bad in new[]{ended with{NativeExistingSha256=null},ended with{NativePreviousSha256=digest},
                    ended with{NativeHistoryStartXid=4},ended with{NativeHistoryKey=other},
                    ended with{NativeContainerId=Guid.NewGuid()},ended with{NativeVolumeId=Guid.NewGuid()},
                    ended with{LocalDrive=true},ended with{PublishedWorkspace=true},ended with{NativeXid=3},
                    ended with{Snapshot=4},ended with{NativeFreeBytes=1},ended with{NativeCapacityBytes=1},
                    ended with{SourceName=@"folder\private.apfs"},ended with{WorkspaceSha256=digest},
                    ended with{WorkspaceSha256=ended.NativeSha256},ended with{NativeSha256=fold?other:digest},
                    ended with{NativeXid=99},ended with{WorkspaceSha256=null},ended with{Errors=1}})
                    Require(!NativeVolumes.HasPublicationReceipt(bad),"do not accept an unrelated publication");
                Reject<InvalidOperationException>(()=>NativeVolumeReceipt.Capture(ended),"not generated history");
                image.Commit();
            }
            if(!fold)
            {
                // Keep interrupted drafts separate from the six published
                // files consumed by the independent CLI preview check.
                string abort=Path.Combine(ExistingScratch("copy-cancel-"),"sensitive");
                foreach(var pass in expectedSteps)
                foreach(int edge in new[]{0,100})
                {
                    string canceled=abort+"-cancel-"+pass+"-"+edge+".apfs";
                    string changes=NativeVolumes.WorkspacePath(canceled);
                    using var trial=Session.Image(input);
                    var selection=trial.Inspect(trial.Layout.Single());
                    trial.Read(selection.Selection.Volumes.Single());
                    Require(trial.CheckSpace().Consistent,"cancellation input");
                    using var stop=new CancellationTokenSource();
                    var meter=new NativeVolumes.PreparationMeter(message=>
                    {
                        if(NativeVolumes.TryReadPreparation(message,out var step,out int percent) &&
                            pass==step && edge==percent)stop.Cancel();
                    });
                    Reject<OperationCanceledException>(()=>
                    {
                        var attempt=NativeVolumes.PrepareExisting(r with{NativeTarget=canceled,Workspace=changes},
                            trial,stop.Token,meter);
                        using(attempt.Pin)
                        using(attempt.Log)
                        using(attempt.Image)throw new Exception("A canceled copy reached the ready state.");
                    },"cancellation at "+pass+" "+edge);
                    Require(stop.IsCancellationRequested && !File.Exists(canceled) && Hash(input)==digest,
                        "cancellation never publishes a final name");
                    Require(File.Exists(changes)==(pass>=NativePreparationStep.WritingImage),
                        "both source passes precede journal creation");
                    if(File.Exists(changes))
                    {
                        using var logFile=new FileStream(changes,FileMode.Open,FileAccess.Read,FileShare.None);
                        Require(logFile.Length==4096,"only an unlocked initial journal can remain");
                    }
                }
            }
            var check=ImageWorkspaceReceipt.Capture(ended);
            Require(check.WorkspaceSha256==Hash(journal) && Hash(target)==ended.NativeSha256 &&
                Hash(input)==digest && !File.Exists(NativeVolumes.BasePath(target)),"all stored bytes");
            Reject<IOException>(()=>NativeVolumes.PreviewCopy(input,target),"destination occupied");
            var again=NativeVolumes.PreviewCopy(target,prefix+"-next.apfs",ended.NativeSha256).Request('Q');
            Require(again.NativeBaseSha256==ended.NativeSha256 && again.Volume==r.Volume &&
                again.ExpectedContainer==r.ExpectedContainer && again.Checkpoint==(ulong)ended.NativeXid!,
                "saved copy can be selected for the next edit");
            Console.WriteLine($"COPY  {Path.GetFileName(root)} {Path.GetFileName(prefix)} {digest} "+
                $"{ended.WorkspaceSha256} {ended.NativeSha256} {ended.NativeXid}");
        }
    }
}
