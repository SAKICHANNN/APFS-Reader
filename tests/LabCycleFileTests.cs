using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleFileTests(string root)
    {
        int start=count;
        CycleCases.FileRun(root);
        Console.WriteLine($"PASS  {count-start} fresh-file COW checks");
    }

    static partial class CycleCases
    {
        [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
        static extern bool CreateCycleDirectory(string path,nint security);

        const int Size=4<<20;
        static void Expect(bool ok,string reason)
        {
            if(!ok)throw new InvalidDataException("Cycle file: "+reason);
        }
        static string PageHash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));

        // Rehearse an entire transaction before touching a byte on disk. Compare every
        // intermediate state with the separate snapshot implementation, including empty stages.
        static void Rehearse(LabCycle plan,IReadOnlyList<LabCycleBatch> batches,byte[] before,HashSet<int> live)
        {
            Expect(plan.ExpectedSize==Size && before.Length==Size && plan.PreviousSha256==Hash(before) &&
                batches.Count==7,"geometry, batch count or predecessor");
            byte[] trial=(byte[])before.Clone();
            for(int i=0;i<batches.Count;i++)
            {
                var batch=batches[i];
                Expect(batch.Generation==plan.Generation && batch.Stage==(LabCycleStage)(i+1) &&
                    batch.Pages.Count<=Size/B,"stage order");
                int last=-1;
                foreach(var page in batch.Pages)
                {
                    int block=page.Block;
                    Expect(block>last && block<Size/B && !live.Contains(block) && page.After.Length==B &&
                        (block==0)==(batch.Stage==LabCycleStage.Clean),"out of order, protected or invalid block");
                    var dest=trial.AsSpan(block*B,B);
                    Expect(page.BeforeSha256==PageHash(dest),"block preimage");
                    page.After.Span.CopyTo(dest);
                    last=block;
                }
                Expect(trial.AsSpan().SequenceEqual(plan.Snapshot(batch.Stage)),"unexpected changes at "+batch.Stage);
            }
            Expect(Hash(trial)==plan.FinalSha256,"final image hash");
        }

        internal static void FileRun(string root)
        {
            // The lab takes no output path or input image. Accept only the project test
            // runner's own artifacts root and create a unique child without reusing any name.
            string project=Environment.CurrentDirectory;
            string artifacts=Path.Combine(project,"artifacts");
            string localBin=Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar;
            Expect((root=="artifacts" || root==artifacts) &&
                typeof(Suite).Assembly.Location.StartsWith(localBin,StringComparison.OrdinalIgnoreCase),
                "run the local test assembly from its own project directory");
            using var pinned=new InputPath(artifacts);
            string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
            using var scratchPin=new InputPath(scratch);
            string folder=Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create new COW test folder.");
            using var folderPin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            using var trace=new FileStream(Path.Combine(folder,"stages.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            void Record(object item)
            {
                JsonSerializer.Serialize(trace,item);
                trace.WriteByte(10);
                trace.Flush();
            }

            void Export(byte[] bytes,int xid)
            {
                string name=$"cycle-file-{xid:D2}.apfs",path=Path.Combine(folder,name);
                string digest=Hash(bytes);
                using(var fresh=FreshImageFile.Create(path,Size))
                {
                    fresh.Append(bytes);
                    using(var view=fresh.Seal())
                    {
                        byte[] copy=new byte[Size];
                        view.Read(0,copy);
                        Require(fresh.Sha256==digest && copy.AsSpan().SequenceEqual(bytes),"same sealed bytes");
                        CheckVersions(copy,Math.Max(1,xid-2),xid);
                    }
                    fresh.Commit();
                }
                using var reopened=new ImageSource(path);
                var physical=new byte[Size];
                reopened.Read(0,physical);
                Require(reopened.Length==Size && reopened.SameFile && Hash(physical)==digest,"published image reopened read-only");
                CheckVersions(physical,Math.Max(1,xid-2),xid);
                Dictionary<ulong,string> paths=new(){{2,""}};
                var files=new List<object>();
                foreach(var row in Version(xid))
                {
                    string original=paths[row.Parent]+"/"+row.Name;
                    paths.Add((ulong)paths.Count+15,original);
                    if(row.Data is {} data)files.Add(new{OriginalPath=original,Size=data.Length,SHA256=Hash(data)});
                }
                using var receipt=new FileStream(path+".json",FileMode.CreateNew,FileAccess.Write,FileShare.None);
                JsonSerializer.Serialize(receipt,new{Image=name,SHA256=digest,Files=files});
                receipt.Flush(true);
                Console.WriteLine(name+"  "+digest);
            }

            int barriers=0,transactions=0,written=0;
            // Each independent interruption gets its own new container seeded *only* by
            // the in-process generator. No caller-supplied file, stream or page is writable.
            LabCycle Sequence(LabCycle plan,LabCycleStage stop,bool tear=false)
            {
                bool roll=plan.Generation==2;
                string leaf=Guid.NewGuid().ToString("N")+".apfswork";
                string local=Path.Combine(folder,leaf);
                var image=new byte[Size];
                var block=new byte[B];
                var seed=plan.Snapshot(LabCycleStage.Blank);
                Expect(plan.ExpectedSize==Size && seed.Length==Size && Hash(seed)==plan.PreviousSha256,"seed");
                using(var pin=WorkspaceFileGuard.Open(local,true))
                {
                    var file=pin.Stream;
                    Require(file.Length==0 && pin.AvailableBytes()>=Size+(128L<<20),"fresh exclusive NTFS file");
                    file.Write(seed);
                    file.Flush(true);
                    void ReadBack()
                    {
                        Expect(file.Length==Size,"physical size");
                        file.Position=0;
                        file.ReadExactly(image);
                    }
                    ReadBack();
                    Require(image.AsSpan().SequenceEqual(seed),"exact durable seed");
                    Record(new{File=leaf,Action="seed",Xid=plan.Generation-1,SHA256=Hash(image),Stop=stop.ToString(),Tear=tear});
                    while(true)
                    {
                        int g=plan.Generation;
                        ReadBack();
                        byte[] original=(byte[])image.Clone();
                        Require(original.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Blank)) &&
                            Hash(original)==plan.PreviousSha256,"physical predecessor "+g);
                        CheckVersions(original,Math.Max(1,g-3),g-1);
                        var live=Protected(original);
                        var batches=plan.Plan();
                        plan.VerifyPlan(original,batches);
                        Rehearse(plan,batches,original,live);
                        if(g==2)RejectUnsafe(plan,batches,original,live);
                        foreach(var batch in batches)
                        {
                            bool torn=tear && batch.Stage==stop;
                            int prefix=torn?(stop==LabCycleStage.Checkpoint?128:64):B;
                            if(torn)Expect(batch.Pages.Count==1 && stop is LabCycleStage.Checkpoint or LabCycleStage.Clean,
                                "bad cut point");
                            string prior=Hash(image);
                            foreach(var page in batch.Pages)
                            {
                                int at=checked(page.Block*B);
                                file.Position=at;
                                file.ReadExactly(block);
                                Expect(PageHash(block)==page.BeforeSha256 && block.AsSpan().SequenceEqual(image.AsSpan(at,B)),
                                    "physical block precondition");
                                file.Position=at;
                                file.Write(page.After.Span[..prefix]);
                                page.After.Span[..prefix].CopyTo(image.AsSpan(at,prefix));
                                written++;
                            }
                            if(batch.Pages.Count!=0){file.Flush(true);barriers++;}
                            string expected=Hash(image);
                            ReadBack();
                            Require(Hash(image)==expected && live.All(n=>image.AsSpan(n*B,B).SequenceEqual(original.AsSpan(n*B,B))),
                                "full physical reread and two retained views");
                            Record(new{File=leaf,Xid=g,Stage=batch.Stage.ToString(),Before=prior,After=expected,
                                Barrier=batch.Pages.Count!=0,Blocks=batch.Pages.Select(p=>p.Block).ToArray(),PageBytes=prefix});
                            if(!torn)
                            {
                                Require(image.AsSpan().SequenceEqual(plan.Snapshot(batch.Stage)) &&
                                    U64(image,16)==(ulong)(batch.Stage==LabCycleStage.Clean?g:g-1),"publication order");
                                CheckVersions(image,Math.Max(1,g-2),batch.Stage<LabCycleStage.Checkpoint?g-1:g);
                            }
                            if(batch.Stage==stop)break;
                        }
                        if(stop!=LabCycleStage.Clean || tear)break;
                        Require(Hash(image)==plan.FinalSha256,"published generation "+g);
                        if(!roll)break;
                        transactions++;
                        if(g is 2 or 5 or 14 or 17 or 18)Export(image,g);
                        if(g==18)break;
                        plan=plan.Advance(Version(g+1));
                    }
                }
                // No writable reopen. Even a simulated torn page is audited from a new, read-only view.
                using var readOnly=new ImageSource(local);
                byte[] read=new byte[Size];
                readOnly.Read(0,read);
                Require(readOnly.Length==Size && read.AsSpan().SequenceEqual(image),"cut-point byte evidence");
                if(tear && stop==LabCycleStage.Clean)
                    Reject<InvalidDataException>(()=>new Container(readOnly),"torn primary must be refused");
                else
                {
                    int g=plan.Generation;
                    int latest=tear || stop<LabCycleStage.Checkpoint?g-1:g;
                    var box=new Container(readOnly);
                    Require(box.Latest.Xid==(ulong)latest && (!tear || box.Log.Count("checkpoint.invalid")==1),
                        "ring publication boundary or torn descriptor warning");
                    var view=box.OpenBest();
                    var catalog=view.Read(view.Volumes.Single());
                    Require(view.CheckSpace(catalog).Consistent &&
                        Contents(catalog,@"\Archive\edited.bin").SequenceEqual(Version(latest)[1].Data!),
                        "selected data after read-only reopen");
                    if(!tear)CheckVersions(read,Math.Max(1,g-2),latest);
                }
                Require(readOnly.SameFile,"read-only file unchanged");
                Record(new{File=leaf,Action="reopened",Stage=stop.ToString(),Tear=tear,SHA256=Hash(read)});
                return plan;
            }

            try
            {
                var final=Sequence(new LabCycle(4,Version(2)),LabCycleStage.Clean);
                Require(transactions==17,"all commits on the original handle");
                foreach(var stop in Enum.GetValues<LabCycleStage>().Where(s=>s>LabCycleStage.Blank && s<LabCycleStage.Clean))
                    Sequence(final,stop);
                Sequence(final,LabCycleStage.Checkpoint,true);
                Sequence(final,LabCycleStage.Clean,true);
                Record(new{Action="complete",Transactions=transactions,Barriers=barriers,Blocks=written});
                Console.WriteLine($"COWFILE  {transactions} transactions, {barriers} batch barriers, {written} block writes");
            }
            catch(Exception error)
            {
                Record(new{Action="failed",Error=error.ToString()});
                throw;
            }
            finally{trace.Flush(true);}
        }

        static void RejectUnsafe(LabCycle plan,IReadOnlyList<LabCycleBatch> batches,byte[] before,HashSet<int> live)
        {
            void RejectFirst(LabCycleBatch replacement)
            {
                var changed=batches.ToArray();
                changed[1]=replacement;
                Reject<InvalidDataException>(()=>Rehearse(plan,changed,before,live),"invalid preflight before writing");
            }
            var batch=batches[1];
            var first=batch.Pages.First();
            RejectFirst(batch with{Generation=19});
            RejectFirst(batch with{Stage=LabCycleStage.Map});
            RejectFirst(batch with{Pages=[first with{Block=Size/B}]});
            RejectFirst(batch with{Pages=[first with{Block=live.First()}]});
            RejectFirst(batch with{Pages=[first with{BeforeSha256=new string('0',64)}]});
            RejectFirst(batch with{Pages=[first with{After=first.After[..^1]}]});
            RejectFirst(batch with{Pages=[first,first]});
        }
    }
}
