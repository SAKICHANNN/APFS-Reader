using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ContinuationTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() &&
            File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local continuation tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("CONTINUATION  "+folder.Folder);
        string Save(int mib,string name,byte[] image)
        {
            var path=Path.Combine(folder.Folder,$"continuation-{mib}-{name}.apfs");
            using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(image);
            file.Flush(true);
            return path;
        }
        foreach(int mib in new[]{4,16,64})CycleCases.Continuation(mib,Save);
        CycleCases.ContinuationMemory();
        Console.WriteLine($"PASS  {count-before} native continuation checks");
    }

    static partial class CycleCases
    {
        // The largest profile exercises the compiler and exact comparison
        // in memory. Keep file-backed reopen fixtures below 100 MiB in total.
        internal static void ContinuationMemory()
        {
            var fixture=VolumeOrigin.Fixture(4);
            var origin=VolumeOrigin.ForLarge(128,fixture.Container,fixture.Volume,fixture.Label,fixture.Created);
            ulong t=origin.Created;
            var row=new VolumeRevision(39,2,"test",[31],t,t,t,t);
            var prior=VolumeTransaction.StartVolume(origin,[row],t+100);
            using var source=new BufferSource(prior.Snapshot(PublicationStage.Clean));
            using var cancel=new CancellationTokenSource();
            source.ReadTrace=(at,_)=>{if(at>0)cancel.Cancel();};
            Reject<OperationCanceledException>(()=>prior.CheckContinuationBytes(source,cancel.Token),"mid-pass cancellation");
            Require(source.Reads==2 && source.Largest==1<<20,"bounded comparison windows");
            source.ReadTrace=null;
            int last=checked((int)source.Length-1);
            source.ChangeByteForTest(last);
            Reject<InvalidDataException>(()=>prior.CheckContinuationBytes(source,default),"last byte differs");
            source.ChangeByteForTest(last);
            prior.CheckContinuationBytes(source,default);
            var edit=row with{Data=[41,42],Modified=t+200,Changed=t+200};
            var next=prior.Next([edit],t+200);
            Require(next.Generation==3 && next.Origin==origin && next.PreviousSha256==prior.FinalSha256,
                "largest profile chain");
            Observe(next.Snapshot(PublicationStage.Clean),[[],[row],[edit]],3);
            Console.WriteLine("128 MiB  in-memory predecessor and retained checkpoints");
        }

        internal static void Continuation(int mib,Func<int,string,byte[],string> fixturePath)
        {
            var fixture=VolumeOrigin.Fixture(4);
            var origin=mib<=16?fixture with{MiB=mib}:
                VolumeOrigin.ForLarge(mib,fixture.Container,fixture.Volume,fixture.Label,fixture.Created);
            ulong t=origin.Created,stamp=t+10000,changed=stamp+10000;
            var data=new byte[65537];
            new Random(2468).NextBytes(data);
            var file=new VolumeRevision(16,74,"a.raw",data,t,t+100,t+200,t+300);
            var keep=file with{Id=23,Parent=2,Name="keep",Data=[1,2,3]};
            var dir=file with{Id=74,Parent=2,Name="照片",Data=null};
            var empty=keep with{Id=90,Name="empty",Data=[]};
            VolumeRevision[] rows=[file,keep,dir,empty];
            var initial=VolumeTransaction.StartVolume(origin,rows,stamp);
            var image=initial.Snapshot(PublicationStage.Clean);
            var path=fixturePath(mib,"original",image);
            var receipt=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,2,initial.FinalSha256);
            using var source=ReopenSource.Open(path,receipt);
            Reject<OperationCanceledException>(()=>source.PrepareContinuation(new(true)),"canceled reconstruction");
            var model=source.PrepareContinuation();
            Require(model.Origin==origin && model.Sha256==receipt.Sha256 && model.Modified==stamp &&
                model.NextObjectId==91 && model.Bytes==image.Length,"original high water, UUIDs, label and time");

            var replacement=new byte[65536+4097];
            new Random(1357).NextBytes(replacement);
            var revised=file with{Data=replacement.ToArray(),Modified=changed,Changed=changed};
            var plan=model.Replace(file.Id,replacement,changed);
            Array.Clear(replacement);
            Require(plan.Generation==3 && plan.NextObjectId==91 && plan.Origin==origin &&
                plan.PreviousSha256==receipt.Sha256 && plan.Modified==changed,"continuation identity and predecessor");
            var result=mib==4?ReplayPlan(plan,image):plan.Snapshot(PublicationStage.Clean);
            // Independent leaf parser and normal reader inspect all three
            // checkpoints, inode fields, stream owners and exact payloads.
            Observe(result,[[],rows,[revised,keep,dir,empty]],3);
            using(var bytes=new BufferSource(result))
            {
                var box=new Container(bytes);
                Require(box.Uuid==origin.Container && box.Checkpoints.Select(c=>c.Xid).SequenceEqual([3UL,2UL,1UL]) &&
                    box.Checkpoints.All(cp=>box.Inspect(cp).Volumes.Single().Uuid==origin.Volume),
                    "all retained checkpoints still identify the same volume");
            }
            Require(plan.FinalSha256==Hash(result),"new image digest");
            Console.WriteLine($"XID 2 -> 3  {mib} MiB  {model.Sha256} -> {plan.FinalSha256}");
            if(mib==4)
            {
                // ReopenEntries requires exact Windows ticks for all current
                // inode times (including the root). APSB modification time
                // and retired-only inputs are separate and must not round.
                void NonTick(VolumeRevision[] items,ulong time,string reason)
                {
                    var model=VolumeTransaction.StartVolume(origin,items,time);
                    using var bytes=new BufferSource(model.Snapshot(PublicationStage.Clean));
                    var box=new Container(bytes);
                    var selected=box.Inspect(box.Latest);
                    var catalog=selected.Read(selected.Volumes.Single());
                    selected.CheckSpace(catalog);
                    WorkspaceProjection.Healthy(catalog,2);
                    Reject<InvalidDataException>(()=>ReopenEntries.Extract(selected,catalog),reason);
                }
                NonTick([keep with{Accessed=t+17}],stamp,"sub-tick current file time is not silently rounded");
                NonTick([keep],stamp+17,"sub-tick root time is not silently rounded");
                var nextPath=fixturePath(mib,"next",result);
                using var successor=ReopenSource.Open(nextPath,receipt with{Xid=3,Sha256=plan.FinalSha256});
                var nextModel=successor.PrepareContinuation();
                Require(nextModel.Sha256==plan.FinalSha256 && nextModel.NextObjectId==plan.NextObjectId &&
                    nextModel.Modified==changed,"reconstructed XID 2 and 3 from retained history");
                var opaque=image.ToArray();
                opaque[^1]=1;
                using var other=ReopenSource.Open(fixturePath(mib,"opaque",opaque),receipt with{Sha256=Hash(opaque)});
                Require(other.Catalog.Stats.VisibleBytes==source.Catalog.Stats.VisibleBytes,"same visible tree");
                Reject<InvalidDataException>(()=>other.PrepareContinuation(),"noncanonical unused suffix with matching digest");

                var truncate=revised with{Data=[]};
                var grow=empty with{Data=[42],Modified=changed,Changed=changed};
                var both=model.Replace([new(empty.Id,[42]),new(file.Id,[])],changed);
                var reverse=model.Replace([new(file.Id,[]),new(empty.Id,[42])],changed);
                Require(both.PreviousSha256==model.Sha256 && both.FinalSha256==reverse.FinalSha256 &&
                    both.FinalSha256!=plan.FinalSha256,"order-independent alternatives from the same source");
                Observe(both.Snapshot(PublicationStage.Clean),[[],rows,[truncate,keep,dir,grow]],3);
                int max=(VolumeTransaction.PayloadPages(mib)-rows.Length-1)*B;
                Require(model.Replace(file.Id,new byte[max],changed).Generation==3,"exact final namespace budget");
                Reject<InvalidDataException>(()=>model.Replace(file.Id,new byte[max+1],changed),"one byte over budget");
                Reject<InvalidDataException>(()=>model.Replace([new(file.Id,[1]),new(file.Id,[2])],changed),"repeated ID");
                Reject<InvalidDataException>(()=>model.Replace([new(file.Id,[1]),new(17,[2])],changed),"atomic invalid set");
                Reject<InvalidDataException>(()=>model.Replace([null!],changed),"null edit");
                Reject<InvalidDataException>(()=>model.Replace([],changed),"empty replacement list");
                Reject<InvalidDataException>(()=>model.Replace(file.Id,null!,changed),"null file data");
                foreach(ulong id in new[]{2UL,3UL,dir.Id,17UL,model.NextObjectId,ulong.MaxValue})
                    Reject<InvalidDataException>(()=>model.Replace(id,[1],changed),"missing, special or directory ID");
                foreach(ulong bad in new[]{0UL,stamp-100,changed+1,ulong.MaxValue})
                    Reject<InvalidDataException>(()=>model.Replace(file.Id,[1],bad),"backdated or unrepresentable time");
                Reject<OperationCanceledException>(()=>model.Replace(file.Id,[1],changed,new(true)),"canceled replacement");
                Require(model.Replace(file.Id,revised.Data!,changed).FinalSha256==plan.FinalSha256,
                    "rejections and prior plans cannot alter the baseline");
            }
            source.Verify();
            source.Dispose();
            Reject<ObjectDisposedException>(()=>model.Replace(file.Id,[1],changed),"retired source");
            Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(image),"original image untouched");
        }
    }
}
