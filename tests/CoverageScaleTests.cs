using Apfs.Core;
using Apfs.Export;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class CoverageScaleProgress(Action<ScanProgress> report):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>report(value);
    }

    // Opt-in, isolated process only. Write seven journals and no payload files.
    // Timings are observations, not portable performance thresholds.
    internal static void CoverageScaleTests(string root)
    {
        const int count=6,length=50_000,stride=length/2,bytes=4096;
        const int observations=count*length,unique=length+(count-1)*stride;
        const string name="核对记录.jsonl";
        Require(BatchCoverage.MaxObservations==observations,"exercise the exact coverage limit");
        var output=Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root),"coverage-scale",
            Guid.NewGuid().ToString("N"))).FullName;
        string digest=Convert.ToHexStringLower(SHA256.HashData(new byte[bytes]));
        long written=0;
        PreviousBatch Create(int batch,int entries)
        {
            var job=$"batch-{batch+1}";
            var folder=Directory.CreateDirectory(Path.Combine(output,job)).FullName;
            var journal=Path.Combine(folder,name);
            long total=(long)entries*bytes;
            using(var stream=new FileStream(journal,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var lines=new StreamWriter(stream,new UTF8Encoding(false),65536){NewLine="\n"})
            {
                lines.WriteLine(JsonSerializer.Serialize(new {type="begin",format=3,algorithm="SHA-256",
                    volume="56c6a944-76c4-4a6a-8fac-08c8b95848f7",xid=123UL,snapshot=(string?)null,
                    historical=false,partial=false,job,files=entries,unavailable=0,attributes=0,folders=0,bytes=total}));
                for(int i=0;i<entries;i++)
                {
                    int n=batch*stride+i;
                    string file=$"image-{n:D6}.jpg";
                    lines.WriteLine(JsonSerializer.Serialize(new {type="verified",relative=@"DCIM\"+file,
                        source="/DCIM/"+file,id=1000+n,size=bytes,first=digest,second=digest,readback=digest}));
                }
                lines.WriteLine(JsonSerializer.Serialize(new {type="end",Planned=entries,Verified=entries,
                    Failed=0,Skipped=0,VerifiedBytes=total,Cancelled=false,Stable=true,Error=(string?)null,
                    Complete=true,VerifiedAttributes=0,IdentityWarnings=0}));
            }
            using var fileIn=File.OpenRead(journal);
            written+=fileIn.Length;
            return new(folder,Convert.ToHexStringLower(SHA256.HashData(fileIn)));
        }

        // Keep collections outside timed regions. The working-set peak is
        // process-wide since startup. Managed bytes are sampled without a GC.
        static long Begin()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return Stopwatch.GetTimestamp();
        }
        static void Print(string phase,long start,long finish,long? requested=null)
        {
            using var self=Process.GetCurrentProcess();
            Console.WriteLine(JsonSerializer.Serialize(new {phase,elapsedMs=Stopwatch.GetElapsedTime(start,finish).TotalMilliseconds,
                cancelLatencyMs=requested.HasValue?Stopwatch.GetElapsedTime(requested.Value,finish).TotalMilliseconds:(double?)null,
                managedBytes=GC.GetTotalMemory(false),workingSetBytes=self.WorkingSet64,
                peakWorkingSetBytes=self.PeakWorkingSet64,privateBytes=self.PrivateMemorySize64}));
        }
        var start=Begin();
        PreviousBatch[] jobs=Enumerable.Range(0,count).Select(i=>Create(i,length)).ToArray();
        var extra=Create(count,1);
        Print("generate",start,Stopwatch.GetTimestamp());
        Console.WriteLine(JsonSerializer.Serialize(new {output,journalBytes=written,batches=count,observations,
            unique,duplicates=observations-unique,actualPayloadFiles=0,logicalCandidateBytes=(long)observations*bytes,
            BatchCoverage.MaxObservations,BatchCoverage.MaxCharacters}));
        Require(written<150L<<20,"fixture budget");

        void UnionAndCancel()
        {
            long begin=Begin();
            var plan=BatchCoverage.Preview(jobs);
            long finish=Stopwatch.GetTimestamp();
            Print("union",begin,finish);
            Require(plan.State==ReviewState.Preview && !plan.HasWarnings && !plan.AllListedCovered &&
                plan.Totals is {Count:unique,Pending:unique,Conflicts:0,Covered:0,FirstReads:0,Rechecked:0} &&
                plan.Totals.CandidateBytes==(long)observations*bytes &&
                plan.Totals.RecheckBytesUpperBound==plan.Totals.CandidateBytes &&
                plan.Batches.All(b=>b.Pinned && b.Recorded==length && b.OriginalComplete),"union totals");
            for(int i=0;i<unique;i++)
            {
                var row=plan.Rows[i];
                int first=Math.Max(1,i/stride);
                int last=Math.Min(count,i/stride+1);
                Require(row.Number==i+1 && row.ObjectId==(ulong)(1000+i) && row.ChosenBatch==null &&
                    row.Candidates.Count==last-first+1 && row.Candidates[0].Batch==first &&
                    row.Candidates[^1].Batch==last,"overlapping batch order and per-path candidate count");
            }

            // Cancel after reopening and hashing every ledger, before opening
            // even the first candidate. A watchdog catches a missing callback.
            using var halt=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            long requested=0;
            var progress=new CoverageScaleProgress(p=>
            {
                if(p.PercentOnly && requested==0)
                {
                    requested=Stopwatch.GetTimestamp();
                    halt.Cancel();
                }
            });
            begin=Begin();
            var stopped=plan.Verify(true,halt.Token,progress,true);
            finish=Stopwatch.GetTimestamp();
            Require(requested>0 && stopped is {State:ReviewState.Cancelled,AllListedCovered:false,
                Totals:{Pending:unique,Covered:0,FailedChecks:0,FirstReads:0,SecondReads:0,Rechecked:0}} &&
                plan.State==ReviewState.Preview,"cancel before payload access keeps every path pending");
            Print("cancel-verify",begin,finish,requested);
        }
        UnionAndCancel();

        void Baseline()
        {
            long begin=Begin();
            var scoped=BatchCoverage.Preview(jobs,3);
            Print("baseline-3",begin,Stopwatch.GetTimestamp());
            Require(scoped.Totals is {Count:length,Pending:length,Conflicts:0,FirstReads:0} &&
                scoped.Totals.CandidateBytes==2L*length*bytes && !scoped.HasWarnings &&
                scoped.Rows.All(r=>r.Candidates.Count==2 && r.Candidates.Any(c=>c.Batch==3)) &&
                scoped.Rows[0].ObjectId==1000UL+2*stride && scoped.Rows[^1].ObjectId==999UL+2*stride+length,
                "baseline excludes unrelated paths but keeps matching candidates");
        }
        Baseline();

        // Cancel asynchronously during the last ledger, not at a pre-cancelled
        // entry point. Time from the request itself, excluding the timer delay.
        using var stop=new CancellationTokenSource();
        Task? interrupt=null;
        long at=0;
        var monitor=new CoverageScaleProgress(p=>
        {
            if(p.Count!=count-1 || p.Total!=count || interrupt!=null)return;
            interrupt=Task.Run(async ()=>
            {
                await Task.Delay(20);
                at=Stopwatch.GetTimestamp();
                stop.Cancel();
            });
        });
        start=Begin();
        long ended;
        try
        {
            Reject<OperationCanceledException>(()=>BatchCoverage.Preview(jobs,cancel:stop.Token,progress:monitor),
                "cooperative cancellation while loading the sixth ledger");
            ended=Stopwatch.GetTimestamp();
        }
        finally{interrupt?.GetAwaiter().GetResult();}
        Require(at>=start && ended>=at,"preview cancellation timing");
        Print("cancel-preview",start,ended,at);

        start=Begin();
        Reject<NotSupportedException>(()=>BatchCoverage.Preview([..jobs,extra]),"one observation over budget");
        Print("reject-300001",start,Stopwatch.GetTimestamp());
        foreach(var job in jobs.Append(extra))
        {
            using var file=File.OpenRead(Path.Combine(job.Folder,name));
            Require(Convert.ToHexStringLower(SHA256.HashData(file))==job.Expected,"scale journal unchanged");
        }
        Console.WriteLine("PASS  coverage scale, duplicate candidates, baseline, cancellation, upper bound and unchanged journals");
    }
}
