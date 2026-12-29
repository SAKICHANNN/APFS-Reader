using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void IndependentCases(string root,string target)
    {
        string dest=Directory.CreateDirectory(Path.Combine(target,"isolated")).FullName;
        var bytes=File.ReadAllBytes(Path.Combine(root,"sample","Gaps.apfs"));
        using var source=new BufferSource(bytes);
        var cat=Open(source);
        var listFile=Path.Combine(target,"candidates.json");
        var wrongFile=Path.Combine(target,"candidatesWrong.json");
        File.WriteAllBytes(listFile,GapManifest());
        File.WriteAllBytes(wrongFile,GapManifest(true));
        var valid=DigestList.Open(listFile,Digest(listFile));
        var wrong=DigestList.Open(wrongFile,Digest(wrongFile));
        DigestReview Plan(Catalog catalog,DigestList list)=>DigestReview.Preview(catalog,catalog.Root,list);
        var baseReview=Plan(cat,valid);
        var preview=CandidateReview.Preview(baseReview);
        var unpinned=CandidateReview.Preview(Plan(cat,DigestList.Open(listFile)));
        Reject<InvalidOperationException>(()=>unpinned.Run(dest),"no candidate reads without independent trusted digest");
        Reject<ArgumentException>(()=>CandidateReview.Preview(baseReview,[0]),"no index zero");
        Reject<ArgumentException>(()=>CandidateReview.Preview(baseReview,[1,1]),"no duplicated reference");
        Reject<ArgumentException>(()=>CandidateReview.Preview(baseReview,[3]),"no excluded references");
        Reject<ArgumentException>(()=>CandidateReview.Preview(baseReview,[]),"no accidental unbounded selection");
        Require(preview.Rows.Count==2 && preview.Bytes==24 && preview.Pending==2 &&
            source.DataReads==0 && !Directory.EnumerateFileSystemEntries(dest).Any(),"preview and denied checks touch no data");
        Require(CandidateBatch.OutputName(new(5,"a/b/c.BAT",new string('0',64),99),200)=="记录-000005-00000000000000C8.bin",
            "unsafe suffix becomes a synthetic data file");
        var check=preview.Run();
        Require(check.AllMatched && check.Batch==null && check.MatchingBytes==24 &&
            check.Rows.All(row=>row.First==row.Expected.Sha256 && row.First==row.Second && row.SavedName==null) &&
            baseReview.Totals is {Missing:15,Matches:0} && source.DataReads==4 &&
            cat.Find("相片/B.txt")==null,"trusted two-pass checks isolated from ordinary catalog");
        Reject<InvalidOperationException>(()=>check.Run(),"no reuse of prior result as current check");
        using var foreign=new BufferSource(bytes);
        var other=Open(foreign);
        Reject<ArgumentException>(()=>other.ReadDetached(preview.Rows[0].Record,0,new byte[12]),"volume-local detached ownership");
        Reject<InvalidDataException>(()=>cat.ReadDetached(preview.Rows[0].Record,11,new byte[2]),"detached length bound");
        using var stop=new CancellationTokenSource();
        var cancelled=preview.Run(progress:new StopReport(stop),cancel:stop.Token);
        Require(cancelled.State==ReviewState.Cancelled && !cat.Faulted && cancelled.Pending==2,"cancel between passes");
        var different=CandidateReview.Preview(Plan(cat,wrong),[2]).Run(dest);
        Require(different is {State:ReviewState.Finished,AllMatched:false,Matches:0,Mismatches:1,Batch:null} &&
            different.Rows[0].First==different.Rows[0].Second && !cat.Faulted && !Directory.EnumerateFileSystemEntries(dest).Any(),
            "stable mismatch creates no file or job");
        var mixed=CandidateReview.Preview(Plan(cat,wrong)).Run(dest);
        Require(mixed.Batch is {Complete:false,Stable:true,Verified:1,Failed:1,VerifiedBytes:12} &&
            mixed.Rows[1].SavedName==null && ArchiveAudit.Run(mixed.Batch.Folder,mixed.Batch.ManifestSha256) is
            {Complete:false,Matches:true,Recorded:1,Planned:2},"keep mismatches in batch totals");
        var mixedFile=Path.Combine(mixed.Batch!.Folder,"文件",mixed.Rows[0].SavedName!);
        Require(File.ReadAllText(mixedFile)=="payload 101\n" && Directory.GetFiles(Path.GetDirectoryName(mixedFile)!).Length==1,
            "only matching candidate saved");
        var result=preview.Run(dest);
        var saved=result.Batch!;
        var audit=ArchiveAudit.Run(saved.Folder,saved.ManifestSha256);
        Require(result.AllMatched && saved.Complete && audit.Complete && audit.VerifiedFiles==2 &&
            audit.IndependentManifest==valid.Sha256 && saved.ManifestSha256.Equals(Digest(saved.Manifest),StringComparison.OrdinalIgnoreCase)
            && result.Rows.All(r=>r.Readback==r.Expected.Sha256 && r.SavedName!=null),"separate durable receipt with expected hash");
        Reject<InvalidDataException>(()=>Supplement.Review(new(cat,[cat.Root]),saved.Folder),
            "independent batch never licenses a skip");
        string[] lines=File.ReadAllLines(saved.Manifest);
        int changes=0;
        void RejectRecord(int index,string property,JsonNode value)
        {
            string folder=Directory.CreateDirectory(Path.Combine(target,"bad-record-"+(++changes))).FullName;
            var altered=lines.ToArray();
            var row=JsonNode.Parse(altered[index])!.AsObject();
            row[property]=value;
            altered[index]=row.ToJsonString();
            File.WriteAllText(Path.Combine(folder,"核对记录.jsonl"),string.Join('\n',altered)+"\n",new UTF8Encoding(false));
            Reject<InvalidDataException>(()=>ArchiveAudit.Run(folder),"candidate receipt rejects "+property);
        }
        RejectRecord(1,"expected",new string('a',64));
        RejectRecord(1,"relative","chosen-by-manifest.exe");
        RejectRecord(1,"expectedPath","../x");
        RejectRecord(2,"number",1);
        RejectRecord(0,"independent",false);
        RejectRecord(0,"format",3);
        RejectRecord(1,"source","/not-detached");

        var earlier=(byte[])bytes.Clone();
        earlier[301*4096]^=1;
        using var old=new BufferSource(earlier);
        var partial=CandidateReview.Preview(Plan(Open(old),valid)).Run(dest);
        Require(partial.Batch is {Complete:false,Stable:true,Failed:1,Verified:1} &&
            partial.Rows[0].SavedName==null && partial.Rows[1].SavedName!=null &&
            ArchiveAudit.Run(partial.Batch.Folder) is {Complete:false,Recorded:1,Planned:2,Matches:true},
            "a mismatch before the first successful digest remains in the receipt");
        using var mid=new CancellationTokenSource();
        using var secondPass=new TappingSource(bytes){Callback=n=>{if(n==2)mid.Cancel();}};
        var abort=CandidateReview.Preview(Plan(Open(secondPass),valid)).Run(dest,cancel:mid.Token);
        Require(abort.State==ReviewState.Cancelled && abort.Batch is {Verified:0,Cancelled:true} &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(abort.Batch.Folder,"文件")).Any() &&
            ArchiveAudit.Run(abort.Batch.Folder) is {Recorded:0,Complete:false,HasEnd:true},
            "cancel after writing temporary file suppresses publication and preserves an incomplete journal");

        var interruptedBytes=(byte[])bytes.Clone();
        using var volatileSource=new TappingSource(interruptedBytes)
        {
            Callback=n=>{if(n==2)interruptedBytes[301*4096]^=1;}
        };
        var volatileCat=Open(volatileSource);
        int invalidations=0;
        volatileCat.Invalidated+=_=>invalidations++;
        var unstable=CandidateReview.Preview(Plan(volatileCat,valid)).Run(dest);
        Require(volatileCat.Faulted && invalidations==1 && unstable is {State:ReviewState.Stopped,Pending:1,Errors:1} &&
            unstable.Rows[0].State==CandidateState.Unstable && unstable.Batch is {Complete:false,Verified:0,Failed:1} &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(unstable.Batch.Folder,"文件")).Any() &&
            ArchiveAudit.Run(unstable.Batch.Folder) is {Recorded:0,Complete:false},"divergence invalidates and withdraws staged output");
        Require(!Directory.GetFiles(dest,"*.partial",SearchOption.AllDirectories).Any() && File.ReadAllText(mixedFile)=="payload 101\n",
            "completed jobs untouched, no staging residue");
        Console.WriteLine("PASS  detached hints, pinned digests, exact selection, repeated reads, audit, divergence and zero-output mismatch");
    }
}
