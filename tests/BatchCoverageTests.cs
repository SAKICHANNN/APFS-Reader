using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed record CoverageFixtureRow(string Path,ulong Id,byte[] Data,string Record="verified",
        string? Source=null,string? Attribute=null,string? Notice=null);

    // A synchronous boundary after all initial payload handles were closed.
    sealed class BeforeCoverageRecheck(Action change):IProgress<ScanProgress>
    {
        bool done;
        public void Report(ScanProgress p)
        {
            if(done || !p.Step.StartsWith("收尾复查",StringComparison.Ordinal))return;
            done=true;
            change();
        }
    }

    // Read-only review and audit only. No writable OutputDirectory, device
    // discovery, source session or shell. Publish private synthetic inputs.
    internal static void BatchCoverageTests(string root)
    {
        string temp=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"coverage-test",
            Guid.NewGuid().ToString("N")))).FullName;
        const string journal="核对记录.jsonl";
        static string Hash(byte[] data)=>Convert.ToHexStringLower(SHA256.HashData(data));
        static void Put(string file,byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var output=new FileStream(file,FileMode.CreateNew);
            output.Write(data);
        }
        static string Payload(PreviousBatch batch,string name)=>Path.Combine(batch.Folder,"文件",name);
        static PreviousBatch Pin(string folder)=>new(folder,Digest(Path.Combine(folder,journal)));
        PreviousBatch Make(string name,CoverageFixtureRow[] rows,int format=3,int unnamed=0,bool torn=false,
            ulong xid=20,string? snapshot=null)
        {
            string folder=Path.Combine(temp,name);
            int folders=rows.Count(r=>r.Record=="folder"),failed=rows.Count(r=>r.Record=="failed"),
                skipped=rows.Count(r=>r.Record=="skipped"),attrs=rows.Count(r=>r.Attribute!=null);
            var accepted=rows.Where(r=>r.Record=="verified").ToArray();
            int planned=rows.Length-folders+unnamed;
            var text=new StringBuilder();
            void Add(object row)=>text.Append(JsonSerializer.Serialize(row)).Append('\n');
            Add(new {type="begin",format,algorithm="SHA-256",volume="15f1069c-a7a1-4a8d-87a2-e35d22626d64",
                xid,snapshot,historical=false,partial=false,job=name,files=planned-skipped-attrs,
                unavailable=skipped,attributes=attrs,folders,bytes=rows.Sum(r=>(long)r.Data.Length)});
            foreach(var r in rows)
            {
                string sha=Hash(r.Data);
                Add(new {type=r.Record,relative=r.Path,source=r.Source??"/"+r.Path.Replace('\\','/'),id=r.Id,
                    size=r.Data.Length,attribute=r.Attribute,first=sha,second=sha,readback=sha,identityNotice=r.Notice});
            }
            if(torn)text.Append("{\"typ");
            else Add(new {type="end",Planned=planned,Verified=accepted.Length,Failed=failed,Skipped=skipped,
                VerifiedBytes=accepted.Sum(r=>r.Data.Length),Cancelled=false,Stable=true,Error=(string?)null,
                Complete=planned==accepted.Length,VerifiedAttributes=attrs,IdentityWarnings=rows.Count(r=>r.Notice!=null)});
            Put(Path.Combine(folder,journal),Encoding.UTF8.GetBytes(text.ToString()));
            return Pin(folder);
        }

        var photo=new CoverageFixtureRow("photo.jpg",40,[1,2,3,4]);
        var video=new CoverageFixtureRow("clip.mp4",41,[7,8,9]);
        var first=Make("first",[photo,video]);
        var second=Make("second",[photo]);
        Put(Payload(second,photo.Path),photo.Data);
        Put(Payload(first,video.Path),video.Data);
        using(var held=new FileStream(Payload(second,photo.Path),FileMode.Open,FileAccess.Read,FileShare.None))
        {
            var locked=BatchCoverage.Preview([first,second]);
            Require(locked.State==ReviewState.Preview && locked.Totals is {Count:2,Pending:2,Missing:0,CandidateBytes:11,Rechecked:0,RecheckBytes:0,RecheckBytesUpperBound:11}
                && locked.Rows.All(r=>r.Candidates.All(c=>c.First==null && c.Check==CoverageCheck.Pending)),
                "preview reads only receipts even with a locked payload and a missing file");
            var limited=locked.Verify();
            Require(limited.Totals is {Unavailable:1,Missing:0,FailedChecks:2,Covered:1,MissingChecks:1,UnavailableChecks:1} && !limited.AllListedCovered,
                "permission failure does not become a miss");
        }
        var plan=BatchCoverage.Preview([first,second]);
        Require(!plan.HasWarnings && plan.Totals is {Pending:2,PendingChecks:3,AwaitingRecheck:0,Attention:0} &&
            plan.Rows.All(r=>r.HasUnfinishedChecks && !r.Issue),"preview candidates have not started and are not failures");
        var full=plan.Verify(true);
        Require(full is {State:ReviewState.Finished,Repeated:true,AllListedCovered:true,HasWarnings:true} &&
            full.Totals is {Covered:2,CoveredBytes:7,Rechecked:2,FailedChecks:1,Attention:1,Fallbacks:1,FirstReads:2,SecondReads:2} &&
            full.Rows[0] is {ChosenBatch:2,Issue:true} && full.Rows[0].Candidates[0].Check==CoverageCheck.Missing &&
            full.Rows[1].ChosenBatch==1 && full.Rows.SelectMany(r=>r.Candidates).Where(c=>c.Check==CoverageCheck.Match)
                .All(c=>c.Rechecked && c.First==c.Digest && c.Second==c.First),"select a fallback without hiding an earlier failure");
        Require(plan.State==ReviewState.Preview && plan.Rows.All(r=>r.Status==CoverageStatus.Pending),
            "immutable preview");
        Reject<InvalidOperationException>(()=>full.Verify(),"explicit preview required for another review");
        var baseOnly=BatchCoverage.Preview([first,second],2).Verify();
        Require(baseOnly is {Baseline:2,AllListedCovered:true,Totals:{Count:1,CoveredBytes:4}} &&
            baseOnly.Rows.Single().Candidates[1].Second==null,"baseline limits paths, not available batches");
        var reverse=BatchCoverage.Preview([second,first],1).Verify();
        Require(reverse is {AllListedCovered:true,HasWarnings:true,Totals.Unused:1} &&
            reverse.Totals is {PendingChecks:0,AwaitingRecheck:0} && !reverse.Rows[0].HasUnfinishedChecks &&
            reverse.Rows[0].Candidates[1] is {Check:CoverageCheck.NotRead,First:null},
            "no claim about the later duplicate's health");
        var every=BatchCoverage.Preview([second,first],1).Verify(true,allCopies:true);
        Require(every is {AllListedCovered:true,AllCopies:true,HasWarnings:true,Totals:{Unused:0,FailedChecks:1,Fallbacks:0,MissingChecks:1}} &&
            every.Rows.Single() is {ChosenBatch:1,Issue:true} &&
            every.Rows[0].Candidates[1].Check==CoverageCheck.Missing && !reverse.Rows[0].Issue,
            "optional full candidate review distinguishes unused from observed failures");
        var report=JsonSerializer.Serialize(BatchCoverage.Item(full.Rows[0]),JsonSerializerOptions.Web);
        Require(!report.Contains(temp,StringComparison.OrdinalIgnoreCase) && report.Contains("\"chosenBatch\":2") &&
            report.Contains("\"check\":\"Missing\"") && report.Contains("\"second\":\""+Hash(photo.Data)+"\""),
            "machine-readable row includes both attempts without absolute input paths");
        Reject<IOException>(()=>full.Save(Path.Combine(first.Folder,"文件")),"reject nested output before creation");

        // Exercise the conservative full-read branch even on NTFS.
        using(var directory=OutputDirectory.ForAudit(second.Folder,default))
        {
            directory.Visit("文件");
            LocalStamp stamp;
            using(var file=directory.ReadFile(photo.Path))stamp=OutputDirectory.CheckStream(file);
            var stored=new StoredObservation(Path.Combine("文件",photo.Path),false,stamp,Hash(photo.Data));
            long bytes=0;
            Require(stored.CheckPinnedHash(directory,new byte[2],n=>bytes=n,default) && bytes==photo.Data.Length,
                "coarse-clock final check can read every byte through pinned identity");
            bytes=0;
            var staleIdentity=stored with {Stamp=stamp with {Write=0}};
            Require(staleIdentity.NeedsHash(directory) &&
                !staleIdentity.CheckPinnedHash(directory,new byte[2],n=>bytes=n,default) && bytes==0,
                "a mismatched stamp prevents a fallback rehash of an unrelated file");
            using var interrupt=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>stored.CheckPinnedHash(directory,new byte[2],n=>
                {bytes=n;interrupt.Cancel();},interrupt.Token),"full final rehash accepts cancellation between chunks");
            Require(bytes==2,"partial final rehash reports only consumed chunks");
        }
        var resized=Make("resized",[photo,video]);
        Put(Payload(resized,photo.Path),photo.Data);
        Put(Payload(resized,video.Path),video.Data);
        var changed=BatchCoverage.Preview([resized]).Verify(true,progress:new BeforeCoverageRecheck(()=>
            File.AppendAllText(Payload(resized,photo.Path),"x")));
        Require(changed is {State:ReviewState.Finished,AllListedCovered:false,HasWarnings:true,
            Totals:{Rechecked:1,FirstReads:2,SecondReads:2,ChangedChecks:1,Unavailable:1,Covered:1,CoveredBytes:3}} &&
            changed.Rows[0] is {ChosenBatch:null,Issue:true} && changed.Rows[0].Candidates[0] is
                {Check:CoverageCheck.Changed,Rechecked:false,RecheckBytes:0,Reason:not null} changedFile &&
            changedFile.First==Hash(photo.Data) && changedFile.Second==changedFile.First && changed.Rows[1].ChosenBatch==1,
            "a later size change revokes only the affected choice and keeps both hashes");
        var touched=Make("touched",[photo]);
        Put(Payload(touched,photo.Path),photo.Data);
        var fallback=BatchCoverage.Preview([touched,second]).Verify(allCopies:true,progress:new BeforeCoverageRecheck(()=>
            File.SetLastWriteTimeUtc(Payload(touched,photo.Path),new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc))));
        Require(fallback is {AllListedCovered:true,HasWarnings:true,Totals:{ChangedChecks:1,Fallbacks:1,Rechecked:1}} &&
            fallback.Rows[0] is {Issue:true,ChosenBatch:2} && fallback.Rows[0].Candidates[0].First==Hash(photo.Data),
            "a write-time change invalidates an earlier match, select only the remaining confirmed copy");
        var moved=Make("moved",[photo]);
        string replacedPath=Payload(moved,photo.Path);
        Put(replacedPath,photo.Data);
        var replaced=BatchCoverage.Preview([second,moved]).Verify(allCopies:true,progress:new BeforeCoverageRecheck(()=>
        {
            var write=File.GetLastWriteTimeUtc(replacedPath);
            File.Move(replacedPath,replacedPath+".original");
            Put(replacedPath,photo.Data);
            File.SetLastWriteTimeUtc(replacedPath,write);
        }));
        Require(replaced is {AllListedCovered:true,HasWarnings:true,Totals:{ChangedChecks:1,Fallbacks:0,Rechecked:1}} &&
            replaced.Rows[0] is {Issue:true,ChosenBatch:1} && replaced.Rows[0].Candidates[1].Check==CoverageCheck.Changed,
            "even an unchosen identical replacement with restored write time must not be silently accepted");
        var gone=Make("gone",[photo]);
        Put(Payload(gone,photo.Path),photo.Data);
        var vanished=BatchCoverage.Preview([gone,second]).Verify(progress:new BeforeCoverageRecheck(()=>
            File.Move(Payload(gone,photo.Path),Payload(gone,photo.Path)+".held")));
        Require(vanished is {AllListedCovered:false,HasWarnings:true,Totals:{ChangedChecks:1,Unused:1,Rechecked:0}} &&
            vanished.Rows[0].ChosenBatch==null && vanished.Rows[0].Candidates[1] is {Check:CoverageCheck.NotRead,First:null},
            "do not silently read or adopt skipped duplicates if a selected file moves");
        using(var stop=new CancellationTokenSource())
        {
            var stopped=plan.Verify(true,stop.Token,new BeforeCoverageRecheck(stop.Cancel));
            Require(stopped is {State:ReviewState.Cancelled,AllListedCovered:false,HasWarnings:true,
                Totals:{FirstReads:2,SecondReads:2,ChangedChecks:0,Rechecked:0,Covered:0,Pending:2}} &&
                stopped.Totals is {PendingChecks:0,AwaitingRecheck:2} &&
                stopped.Rows.All(r=>r.ChosenBatch==null && r.HasUnfinishedChecks),
                "cancelled final checks retain hashes without confirming paths");
        }

        // Exercise the same result reduction as Verify with a deterministic
        // cut between two real observations, independent of I/O timings.
        var alternate=Make("alternate",[photo]);
        Put(Payload(alternate,photo.Path),photo.Data);
        var pair=BatchCoverage.Preview([second,alternate]);
        var complete=pair.Verify(allCopies:true);
        using(var stop=new CancellationTokenSource())
        {
            var before=pair.Verify(cancel:stop.Token,progress:new BeforeCoverageRecheck(stop.Cancel),allCopies:true);
            Require(before is {State:ReviewState.Cancelled,Totals:{AwaitingRecheck:2,PendingChecks:0}} &&
                complete is {AllListedCovered:true,Totals.Rechecked:2},"two candidates before and after final checks");
            var cut=before.Rows.Single() with
            {
                Candidates=[complete.Rows[0].Candidates[0],before.Rows[0].Candidates[1]]
            };
            var interrupted=pair.CompleteReview([cut],ReviewState.Cancelled,false,true,before.StopReason);
            Require(interrupted is {State:ReviewState.Cancelled,AllListedCovered:false,HasWarnings:true,
                Totals:{Pending:0,Covered:1,PendingChecks:0,AwaitingRecheck:1,Rechecked:1,FirstReads:2}} &&
                interrupted.Rows.Single() is {Status:CoverageStatus.Covered,ChosenBatch:1,HasUnfinishedChecks:true} row &&
                row.Candidates[1] is {Check:CoverageCheck.Match,Rechecked:false,First:not null},
                "a confirmed path never promotes the unfinished second candidate");
            var json=JsonSerializer.SerializeToElement(BatchCoverage.Item(interrupted.Rows[0]),JsonSerializerOptions.Web);
            var summary=JsonSerializer.SerializeToElement(interrupted.Summary(),JsonSerializerOptions.Web);
            Require(json.GetProperty("hasUnfinishedChecks").GetBoolean() &&
                !json.GetProperty("candidates")[1].GetProperty("rechecked").GetBoolean() &&
                summary.GetProperty("totals").GetProperty("awaitingRecheck").GetInt32()==1 &&
                summary.GetProperty("totals").GetProperty("pendingChecks").GetInt32()==0,
                "reports retain both completed and unfinished candidate evidence");
        }
        using(var opened=new BatchInputs())
        {
            var (identity,_)=opened.ReadCoverage(second,1,new(),_=>{},default);
            opened.ConfirmCoverage([identity]);
            Reject<IOException>(()=>opened.ConfirmCoverage([identity with {Journal=default}]),
                "a mismatched final receipt stamp stops confirmation");
            var stopped=pair.CompleteReview(complete.Rows.ToArray(),ReviewState.Stopped,false,true,"receipt mismatch");
            Require(stopped is {AllListedCovered:false,HasWarnings:true,Totals:{Covered:1,Pending:0,Rechecked:2,
                PendingChecks:0,AwaitingRecheck:0}} && !stopped.Rows[0].HasUnfinishedChecks &&
                pair.Rows[0].HasUnfinishedChecks,"a stopped review cannot succeed even when all candidates were rechecked");
        }

        var bad=Make("bad-copy",[photo,video]);
        Put(Payload(bad,photo.Path),[1,2,3,5]);
        Put(Payload(bad,video.Path),[1]);
        var wrong=BatchCoverage.Preview([bad]).Verify(true);
        Require(wrong.Totals is {Different:2,Covered:0,FailedChecks:2,DifferentChecks:2,FirstReads:1,SecondReads:1} &&
            wrong.Rows[0].Candidates[0].Second==Hash([1,2,3,5]) && wrong.Rows[1].Candidates[0].First==null,
            "full duplicate read for same-size differences, no hash for size mismatch");
        var recovered=BatchCoverage.Preview([bad,second]).Verify();
        Require(recovered.Rows[0] is {ChosenBatch:2,Issue:true} && recovered.Totals is {Covered:1,Different:1,FailedChecks:2},
            "a later match never erases a different copy");
        var noCopy=Make("no-copy",[photo]);
        Require(BatchCoverage.Preview([noCopy]).Verify().Totals.Missing==1,"verified receipt but body missing");
        foreach(var rival in new[]{photo with {Id=99},photo with {Source="/other"},photo with {Path="PHOTO.JPG"},
            photo with {Data=[1,2,3]},photo with {Data=[1,2,3,5]},photo with {Path="alias.jpg",Source="/photo.jpg"}})
        {
            var conflict=Make(Guid.NewGuid().ToString("N"),[rival]);
            var blocked=BatchCoverage.Preview([second,conflict],1).Verify();
            Require(blocked.Totals is {Count:1,Conflicts:1,FailedChecks:0,CandidateBytes:0} &&
                blocked.Rows.Single() is {ChosenBatch:null,ConflictReason:not null} &&
                blocked.Rows.Single().Candidates.All(c=>c.Check==CoverageCheck.Conflict && c.First==null),
                "conflicting identity, alias, size or digest cannot win by order");
        }
        var failed=Make("failed",[photo with {Record="failed"},video with {Record="skipped"}]);
        var partial=BatchCoverage.Preview([failed,second]).Verify();
        Require(partial.Totals is {UnverifiedRecords:2,Covered:1,NoRecord:1,Attention:2} &&
            partial.Rows[0].ChosenBatch==2 && partial.Rows[0].Candidates[0].Check==CoverageCheck.NotEligible &&
            partial.Batches[0] is {Skipped:1,Failed:1,OriginalComplete:false},"failure rows keep their prior status");
        var torn=Make("torn",[photo,video with {Record="interrupted"}],unnamed:3,torn:true);
        var unfinished=BatchCoverage.Preview([torn,second]).Verify();
        Require(unfinished.Batches[0] is {HasEnd:false,Planned:5,Recorded:1,Interrupted:1,Unlisted:3} &&
            unfinished.Totals is {Count:2,Covered:1,NoRecord:1},"unnamed remainder is per job, not invented file paths");
        var empty=Make("empty",[],unnamed:2,torn:true);
        Require(BatchCoverage.Preview([empty]).Verify() is {AllListedCovered:false,HasWarnings:true,Totals.Count:0},
            "empty interrupted scope never succeeds");

        const string attribute=@"0000000000000028\ResourceFork.bin";
        var fork=new CoverageFixtureRow(attribute,40,[11,12],Source:"/photo.jpg",Attribute:MacAttribute.ResourceName);
        var mixed=Make("mixed",[photo with {Notice="name conflict"},fork,new("album",51,[],"folder"),
            new("empty.bin",52,[]),photo with {Path="other-name.jpg"}]);
        Put(Payload(mixed,photo.Path),photo.Data);
        Put(Payload(mixed,"other-name.jpg"),photo.Data);
        Put(Payload(mixed,"empty.bin"),[]);
        Put(Path.Combine(mixed.Folder,"附加数据",attribute),fork.Data);
        Directory.CreateDirectory(Payload(mixed,"album"));
        var separate=BatchCoverage.Preview([mixed]).Verify(true);
        Require(separate.AllListedCovered && separate.Totals is {Count:5,Folders:1,Files:3,Attributes:1,NameReview:1,
            Rechecked:5,CoveredBytes:10} && separate.Rows[2].Candidates[0].First==null &&
            separate.Rows[3].Candidates[0].Second==Hash([]),"folders, resource forks, aliases and empty files retain separate rows");
        var onlyFork=Make("main-missing",[photo,fork]);
        Put(Path.Combine(onlyFork.Folder,"附加数据",attribute),fork.Data);
        var separateMissing=BatchCoverage.Preview([onlyFork]).Verify();
        Require(!separateMissing.AllListedCovered && separateMissing.Rows is
            [{Status:CoverageStatus.Missing,Extra:false},{Status:CoverageStatus.Covered,Extra:true,Label:"附加数据与记录一致"}],
            "a verified resource fork cannot imply its missing main stream was verified");
        var link=photo with {Path="another.jpg"};
        var aliases=Make("aliases",[photo,link]);
        Put(Payload(aliases,photo.Path),photo.Data);
        Put(Payload(aliases,link.Path),link.Data);
        var changedLink=Make("changed-link",[link with {Data=[1,2,3,6]}]);
        var third=Make("third-link",[link with {Path="third.jpg",Data=[1]}]);
        var wrongFork=fork with {Id=41,Path=@"0000000000000029\ResourceFork.bin"};
        var wrongOwner=Make("wrong-owner",[wrongFork]);
        Put(Path.Combine(wrongOwner.Folder,"附加数据",wrongFork.Path),wrongFork.Data);
        var wrongObject=BatchCoverage.Preview([second,wrongOwner]).Verify(true,allCopies:true);
        Require(wrongObject.Totals is {Conflicts:2,CandidateBytes:0,FirstReads:0,Covered:0} &&
            wrongObject.Rows.All(r=>r.ConflictReason!=null && r.ChosenBatch==null),"resource owner differs from file ID");
        var allLinks=BatchCoverage.Preview([aliases,third]).Verify();
        Require(allLinks.Totals is {Conflicts:3,CandidateBytes:0,FirstReads:0} &&
            allLinks.Rows.All(r=>r.Candidates.Single().Check==CoverageCheck.Conflict),
            "different size invalidates the entire stream even if two paths agree");
        var selectedLinks=BatchCoverage.Preview([aliases,changedLink],1).Verify();
        Require(selectedLinks.Totals is {Count:2,Conflicts:2,FirstReads:0},
            "all candidates for baseline slots contribute to same-length stream conflicts");
        var excluded=BatchCoverage.Preview([second,changedLink,wrongOwner],1).Verify(true);
        Require(excluded is {AllListedCovered:true,HasWarnings:false,Totals:{Count:1,Conflicts:0,FirstReads:1}},
            "unselected aliases and attributes cannot change baseline stream evidence");
        var failedAlias=Make("failed-link",[link with {Data=[9],Record="failed"}]);
        var onlyVerified=BatchCoverage.Preview([second,failedAlias]).Verify();
        Require(onlyVerified.Totals is {Covered:1,NoRecord:1,Conflicts:0},"failed bytes are not verified stream claims");
        var itemAttr=new CoverageFixtureRow(@"0000000000000028\0001.bin",40,[7],Source:"/photo.jpg",Attribute:"test.attr");
        var attrLink=itemAttr with {Path=@"0000000000000028\0002.bin",Source="/another.jpg",Data=[8]};
        var aliasStreams=Make("extra-streams",[photo,itemAttr,attrLink]);
        var streamConflict=BatchCoverage.Preview([aliasStreams]);
        Require(streamConflict.Totals is {Pending:1,Conflicts:2,Attributes:2,CandidateBytes:4},
            "same named attribute across different file names is a separate stream from the body");
        var folderAttr=itemAttr with {Id=51,Path=@"0000000000000033\0001.bin",Source="/album"};
        var metadata=Make("folder-attribute",[new("album",51,[],"folder"),folderAttr]);
        Require(BatchCoverage.Preview([metadata]).Totals is {Folders:1,Attributes:1,Pending:2,Conflicts:0},
            "a directory and its metadata do not assert two digests of one stream");
        for(int format=1;format<=2;format++)
        {
            var old=Make("old-"+format,[photo],format);
            Put(Payload(old,photo.Path),photo.Data);
            var result=BatchCoverage.Preview([old]).Verify();
            Require(result is {AllListedCovered:true,HasWarnings:true} && result.Batches[0].UnlistedFolders==null,
                "legacy folder count is unknown");
        }
        SupplementHistoryCases(File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs")),temp);
        PreviousBatch History(string name)=>Pin(Path.Combine(temp,"history",name));
        var historical=BatchCoverage.Preview([History("legacy"),History("multi"),History("single")]).Verify();
        Require(historical.AllListedCovered && historical.Batches[0] is {PriorWarnings:null,PriorWarningsUnknown:true} &&
            historical.Batches[1].PriorWarnings==2 && historical.Batches[2] is {PriorWarnings:1,UnselectedReceipts:1} &&
            historical.Totals.FailedChecks==0,"old alerts are separate from this check, without opening linked jobs");
        var inherited=BatchCoverage.Preview([History("inherited"),History("earlier-names")]).Verify();
        Require(inherited.AllListedCovered && inherited.Batches[0] is {ReceiptFormat:8,InheritedHistoryNeedsReview:true,
            HasWarnings:true,PriorWarnings:0,PriorIdentityWarnings:0,UnselectedReceipts:0} &&
            inherited.Totals is {Attention:0,FailedChecks:0},"inherited flag survives even with the direct input selected");
        var multi=BatchCoverage.Preview([History("later-history")]).Verify();
        Require(multi.AllListedCovered && multi.HasWarnings && multi.Batches[0] is {ReceiptFormat:9,
            InheritedHistoryNeedsReview:true,PriorWarnings:0,UnselectedReceipts:2},"no implicit ancestor lookup");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([History("independent")]),"independent content cannot cover a path");

        Reject<ArgumentException>(()=>BatchCoverage.Preview([]),"no implicit selection");
        Reject<ArgumentException>(()=>BatchCoverage.Preview([first],0),"one-based scope");
        Reject<ArgumentException>(()=>BatchCoverage.Preview([first],2),"scope outside selection");
        Reject<ArgumentException>(()=>BatchCoverage.Preview([first,first]),"duplicate directory");
        Reject<ArgumentException>(()=>BatchCoverage.Preview(Enumerable.Repeat(first,17).ToArray()),"batch limit");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([first with {Expected=new string('0',64)}]),"pin mismatch");
        var duplicate=Path.Combine(temp,"duplicate");
        Put(Path.Combine(duplicate,journal),File.ReadAllBytes(Path.Combine(first.Folder,journal)));
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([first,Pin(duplicate)]),"duplicate record");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([first,Make("version",[photo],xid:21)]),"wrong version");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([first,Make("snapshot",[photo],snapshot:"other")]),"wrong snapshot");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([Make("escape",[photo with {Path=@"..\outside"}])]),
            "invalid output path is never opened");
        Reject<InvalidDataException>(()=>BatchCoverage.Preview([Make("raw-path",[photo with {Source="/../escape"}])]),
            "unsafe raw path must not become an identity");
        Reject<OperationCanceledException>(()=>BatchCoverage.Preview([first],cancel:new(true)),"cancel before preview");
        Require(plan.Verify(true,new(true)) is {State:ReviewState.Cancelled,AllListedCovered:false,
            Totals:{Pending:2,PendingChecks:3,AwaitingRecheck:0}},
            "explicit cancellation preserves pending rows");
        var stale=Make("stale",[photo]);
        var preview=BatchCoverage.Preview([second,stale]);
        File.AppendAllText(Path.Combine(stale.Folder,journal),"x");
        Require(preview.Verify() is {State:ReviewState.Stopped,Totals:{Pending:1,Covered:0}},
            "revalidate even a later duplicate before using the first candidate");
        Require(Digest(Path.Combine(first.Folder,journal))==first.Expected && Digest(Payload(second,photo.Path))
            .Equals(Hash(photo.Data),StringComparison.OrdinalIgnoreCase),"inputs unchanged");
        Console.WriteLine("PASS  offline batch union, baseline, fallback, immutable evidence, repeat, conflicts, history, final rechecks and gates");
    }
}
