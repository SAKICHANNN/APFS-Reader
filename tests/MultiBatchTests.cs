using System.Text;
using System.Text.Json.Nodes;
using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    static PreviousBatch Batch(CopyResult batch)=>new(batch.Folder,batch.ManifestSha256);
    static void MultiBatchCases(string root,CopyPlan plan,CopyResult good,byte[] original)
    {
        using var tap=new TappingSource((byte[])original.Clone());
        var source=Open(tap);
        var selection=new CopyPlan(source,[source.Root]);
        CopyResult Interrupt(CopyPlan remaining)
        {
            int reads=0;
            using var stop=new CancellationTokenSource();
            tap.Callback=_=>{if(++reads==3)stop.Cancel();};
            try{return VerifiedCopy.Run(remaining,root,cancel:stop.Token);}
            finally{tap.Callback=null;}
        }
        var first=Interrupt(selection);
        var left=Supplement.Review(selection,first.Folder,first.ManifestSha256);
        var second=Interrupt(left);
        Require(first is {Cancelled:true,Verified:>0} && second is {Cancelled:true,Verified:>0},
            "both interrupted jobs retained some verified files");
        PreviousBatch[] earlier=[Batch(first),Batch(second)];
        var tail=Supplement.ReviewMany(selection,earlier);
        Require(tail.Comparison is {Batches.Count:2,PreviousReceipt:null,PreviousCompleted:false,Pinned:true,Warnings:0} &&
            tail.Files>0 && tail.Files+first.Verified+second.Verified==plan.Files &&
            tail.Bytes+first.VerifiedBytes+second.VerifiedBytes==plan.Bytes &&
            tail.Comparison.Batches[1].Files==second.Verified,"two interrupted batches, conserved items and bytes");
        foreach(var b in earlier)
        {
            Reject<IOException>(()=>VerifiedCopy.Run(tail,b.Folder),"all previous folders protected");
            Reject<IOException>(()=>VerifiedCopy.Run(tail,Path.Combine(b.Folder,"文件")),"all descendants protected");
        }
        var last=VerifiedCopy.Run(tail,root);
        Require(last.Complete && last.VerifiedFiles==tail.Files,"third completes only remaining files");
        CheckReceiptBudget(tail,last);
        var audit=ArchiveAudit.Run(last.Folder,last.ManifestSha256);
        Require(audit is {Complete:true,PreviousReceipt:null,PriorWarnings:0} &&
            audit.PreviousReceipts.SequenceEqual(earlier.Select(b=>b.Expected)),"multi receipt preserves order");
        var all=Supplement.ReviewMany(plan,[..earlier,Batch(last)]);
        Require(all.Empty && all.Comparison is {MatchedFiles:11,MatchedFolders:4,Warnings:0} &&
            all.Comparison.MatchedBytes==plan.Bytes && Directory.Exists(first.Folder) &&
            !File.ReadAllText(last.Manifest).Contains(root,StringComparison.OrdinalIgnoreCase),
            "three batches verified; private host folders never serialized");
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(all,root),"all covered, no empty job");
        var overlap=Supplement.ReviewMany(plan,[Batch(good),..earlier,Batch(last)]);
        Require(overlap.Empty && overlap.Comparison is {UnusedDuplicates:15,ConflictingRecords:0,MatchedFiles:11},
            "overlapping copies do not inflate reuse");
        Reject<ArgumentException>(()=>Supplement.ReviewMany(plan,[]),"missing previous batch");
        Reject<ArgumentException>(()=>Supplement.ReviewMany(plan,[Batch(first),Batch(first)]),"duplicate location");
        Reject<ArgumentException>(()=>Supplement.ReviewMany(plan,Enumerable.Repeat(Batch(first),17).ToArray()),
            "reject too many receipts");
        Reject<InvalidOperationException>(()=>Supplement.ReviewMany(tail,earlier),"cannot hide a previous filter");
        int touched=0;
        tap.Callback=_=>touched++;
        Reject<InvalidDataException>(()=>Supplement.ReviewMany(selection,[Batch(good),new(first.Folder,new string('0',64))]),
            "wrong second pin");
        Require(touched==0,"failed preflight before source file reads");
        var only=new CopyPlan(source,[source.Find("欢迎使用.txt")!]);
        _=Supplement.Review(only,good.Folder);
        int referenceReads=touched;
        touched=0;
        _=Supplement.ReviewMany(only,[Batch(good),..earlier,Batch(last)]);
        Require(touched==referenceReads && touched>0,"source read once despite overlap");
        using(var stop=new CancellationTokenSource())
        {
            tap.Callback=_=>stop.Cancel();
            Reject<OperationCanceledException>(()=>Supplement.ReviewMany(selection,earlier,cancel:stop.Token),
                "do not return a cancelled partial selection");
        }
        tap.Callback=null;

        string Variant(string key,CopyResult input,Action<JsonNode>? edit=null,bool torn=false)
        {
            string target=Directory.CreateDirectory(Path.Combine(root,"batch-test-"+key)).FullName;
            var lines=File.ReadAllLines(input.Manifest);
            if(edit!=null)
            {
                var begin=JsonNode.Parse(lines[0])!;
                edit(begin);
                lines[0]=begin.ToJsonString();
            }
            using var fd=new FileStream(Path.Combine(target,"核对记录.jsonl"),FileMode.CreateNew,FileAccess.Write);
            using var text=new StreamWriter(fd,new UTF8Encoding(false)){NewLine="\n"};
            foreach(var line in torn?lines[..^1]:lines)text.WriteLine(line);
            if(torn)text.Write("{\"type\":\"en");
            return target;
        }
        var duplicate=Variant("duplicate",first);
        Require(Digest(Path.Combine(duplicate,"核对记录.jsonl"))==Digest(first.Manifest),"fixture ledger copy");
        Reject<InvalidDataException>(()=>Supplement.ReviewMany(plan,[Batch(first),new(duplicate)]),"duplicate digest");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Variant("short",last,j=>j["previousReceipts"]=
            new JsonArray(first.ManifestSha256))),"missing second identifier");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Variant("same",last,j=>j["previousReceipts"]=
            new JsonArray(first.ManifestSha256,first.ManifestSha256.ToUpperInvariant()))),"repeated identifier");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Variant("paths",last,j=>j["previousReceipts"]=
            new JsonArray(first.ManifestSha256,@"..\fake"))),"never follow text as a link");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Variant("negative",last,j=>j["priorWarnings"]=-1)),
            "negative warnings");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Variant("ambiguous",last,j=>j["previousReceipt"]=first.ManifestSha256)),
            "do not mix singular and grouped records");
        var torn=Variant("torn",first,torn:true);
        var incomplete=Supplement.ReviewMany(plan,[new(torn),Batch(second)]);
        Require(incomplete.Comparison is {PreviousCompleted:false,ArchiveIssues:>0} &&
            incomplete.Comparison.MatchedFiles==second.Verified,"missing bodies and torn trailer cannot suppress export");
        var patched=VerifiedCopy.Run(incomplete,root);
        Require(patched.Complete && ArchiveAudit.Run(patched.Folder) is {Complete:true,PriorWarnings:>0},
            "archive warnings survive new receipt");

        // Move only the dedicated artificial test directory, to an unused
        // sibling in this run's private, randomly named output directory.
        var rootInfo=new DirectoryInfo(root);
        var fake=new DirectoryInfo(torn);
        string moved=Path.GetFullPath(Path.Combine(root,"batch-test-moved"));
        Require(fake.Parent?.FullName==rootInfo.FullName && Path.GetDirectoryName(moved)==rootInfo.FullName &&
            !fake.Attributes.HasFlag(FileAttributes.ReparsePoint) && !Path.Exists(moved) &&
            fake.Name=="batch-test-torn","contained rename fixture");
        Directory.Move(fake.FullName,moved);
        Reject<IOException>(()=>VerifiedCopy.Run(incomplete,moved),"old root protected by handle identity after rename");
        _=Variant("torn",first,torn:true);
        var unchanged=Directory.GetFileSystemEntries(root).ToHashSet();
        Reject<IOException>(()=>VerifiedCopy.Run(incomplete,root),"different folder at original location");
        Require(unchanged.SetEquals(Directory.GetFileSystemEntries(root)),"stale review produced no output");
        string stale=Variant("stale",first,torn:true);
        var stalePlan=Supplement.ReviewMany(plan,[Batch(second),new(stale)]);
        File.AppendAllText(Path.Combine(stale,"核对记录.jsonl"),"d");
        Reject<IOException>(()=>VerifiedCopy.Run(stalePlan,root),"edited previous receipt");
        using var f=File.OpenRead(last.Manifest);
        var allowance=new AuditReceipt.Allowance{Rows=1};
        Reject<InvalidDataException>(()=>AuditReceipt.Read(f,default,true,allowance),"joint parsing budget");
        Console.WriteLine("PASS  two cancellations, third batch, content-bound reuse, conflicts, identity, torn and stale inputs");
    }
}
