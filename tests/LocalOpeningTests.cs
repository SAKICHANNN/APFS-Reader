using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using static Apfs.Reader.NativePreparationStep;

namespace Apfs.Tests;

internal static partial class Suite
{
    static async Task LocalOpeningTests(string folder)
    {
        MountRuntime.Prepare();
        string path=Path.Combine(folder,"Journal.apfswork");
        var pair=LocalDrives.Create(path,"Journal");
        string identity,digest;
        var data=new byte[(2<<20)+137];
        new Random(101).NextBytes(data);
        using(var source=Session.Image(pair.Starter.Path))
        {
            var volume=source.Inspect(source.Layout.Single()).Selection.Volumes.Single();
            var catalog=source.Read(volume);
            source.CheckSpace();
            identity=source.WorkspaceIdentity();
            using var pin=WorkspaceFileGuard.Open(path,false);
            using var log=new WorkspaceLog(pin.Stream,identity,false);
            var tree=new WorkspaceTree(catalog,log,()=>2L<<30);
            string? observed=ImageWorkspaceOpen.Observe(log,pair.InitialWorkspaceSha256,default);
            LocalDrives.Bind(LocalDrives.Connection(path),source,tree,observed,default);
            tree.Write(tree.Create(@"\recording",false,0),0,data);
            log.VerifyCommitted();
            digest=log.Fingerprint!;
        }
        static void CheckStored(string path,string expected)
        {
            using var journal=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None);
            Require(Convert.ToHexString(SHA256.HashData(journal))==expected,"released journal, identical digest");
        }
        CheckStored(path,digest);
        var passes=new List<(NativePreparationStep Step,int Value)>();
        Task Receive(string value)
        {
            Require(NativeVolumes.TryReadPreparation(value,out var step,out int n),"known journal pass");
            passes.Add((step,n));
            return Task.CompletedTask;
        }
        using(var pin=WorkspaceFileGuard.Open(path,false))
        using(var log=new WorkspaceLog(pin.Stream,identity,false))
        {
            long position=pin.Stream.Position;
            foreach(bool last in new[]{false,true})
            {
                using var stop=new CancellationTokenSource();
                long prior=-1;
                Reject<OperationCanceledException>(()=>log.StartFingerprint(stop.Token,(done,total)=>
                {
                    Require(done>prior && total==log.FileBytes && done<=total,"cumulative bytes");
                    prior=done;
                    if(last?done==total:done>0)stop.Cancel();
                }),"cancel journal read");
                Require(log.Fingerprint==null && !log.Faulted && pin.Stream.Position==position &&
                    (prior==log.FileBytes)==last,"never install a cancelled fingerprint");
            }
            string? actual=null;
            await NativeVolumes.DuringPreparation(Receive,default,(meter,token)=>
                actual=ImageWorkspaceOpen.Observe(log,digest,token,meter.Track(CheckingEdits)));
            Require(actual==digest && passes.First()==(CheckingEdits,0) && passes.Last()==(CheckingEdits,100) &&
                passes.All(p=>p.Step==CheckingEdits) && log.Fingerprint==digest && pin.Stream.Position==position,
                "one complete read on resume");
            Reject<InvalidDataException>(()=>ImageWorkspaceOpen.Observe(log,pair.InitialWorkspaceSha256,default),
                "progress cannot override the required check");
        }
        foreach(string? check in new[]{digest,null})
        {
            passes.Clear();
            using var stop=new CancellationTokenSource();
            using var session=await LocalDrives.OpenPreviewAsync(path,check,Receive,stop.Token);
            stop.Cancel();
            Require(session.LocalPreviewDigest==check && passes.Where(p=>p.Value is 0 or 100)
                .SequenceEqual([(CheckingEdits,0),(CheckingEdits,100),(RecheckingEdits,0),(RecheckingEdits,100)]),
                "both full journal passes, no new check for inspection");
            var volume=session.Inspect(session.Layout.Single()).Selection.Volumes.Single();
            var catalog=session.Read(volume);
            var copy=new byte[data.Length];
            catalog.Read(catalog.Find("recording")!,0,copy);
            Require(data.AsSpan().SequenceEqual(copy),"full preview read after progress cancellation");
        }
        foreach(bool cancel in new[]{false,true})
        {
            using var stop=new CancellationTokenSource();
            bool completed=false;
            Task Fail(string message)
            {
                if(!NativeVolumes.TryReadPreparation(message,out var step,out int percent) ||
                    step!=RecheckingEdits || percent!=100)return Task.CompletedTask;
                completed=true;
                if(cancel)stop.Cancel();
                else throw new IOException("simulated late pipe loss");
                return Task.CompletedTask;
            }
            try
            {
                using var unexpected=await LocalDrives.OpenPreviewAsync(path,digest,Fail,stop.Token);
                throw new InvalidOperationException("Failed progress sent a session.");
            }
            catch(OperationCanceledException) when(cancel && stop.IsCancellationRequested){ }
            catch(IOException e) when(!cancel && e.Message=="simulated late pipe loss"){ }
            Require(completed,"failure on the last preview pass");
            CheckStored(path,digest);
        }
        Console.WriteLine("PASS  journal read counters, late failures, both preview passes, unchanged local files");
    }
}
