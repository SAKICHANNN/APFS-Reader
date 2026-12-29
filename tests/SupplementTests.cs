using System.Text.Json.Nodes;
using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void SupplementCases(string target,CopyPlan plan,CopyResult good,byte[] original)
    {
        SupplementHistoryCases(original,target);
        const string file="欢迎使用.txt";
        var source=plan.Catalog;
        var all=Supplement.Review(plan,good.Folder,good.ManifestSha256.ToUpperInvariant());
        Require(all.Empty && all.Bytes==0 && all.Comparison is {Pinned:true,MatchedFiles:11,MatchedFolders:4}
            && all.Comparison.MatchedBytes==plan.Bytes,"all present");
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(all,target),"nothing to copy");
        Reject<InvalidDataException>(()=>Supplement.Review(plan,good.Folder,new string('a',64)),"wrong receipt fingerprint");
        Reject<OperationCanceledException>(()=>Supplement.Review(plan,good.Folder,cancel:new CancellationToken(true)),
            "cancel before reading");
        var subset=new CopyPlan(source,[source.Find(file)!]);
        Require(Supplement.Review(subset,good.Folder).Comparison is {MatchedFiles:1,MatchedFolders:0,Pinned:false},
            "subset stays limited to user selection");

        // New independent test files only. Never alter a previously published batch.
        string Clone(string name,Func<int,byte[],byte[]?> content,Action<JsonObject>? change=null)
        {
            string folder=Directory.CreateDirectory(Path.Combine(target,"resume-"+name)).FullName;
            var lines=File.ReadAllLines(good.Manifest);
            var first=JsonNode.Parse(lines[0])!.AsObject();
            change?.Invoke(first);
            lines[0]=first.ToJsonString();
            using(var record=new FileStream(Path.Combine(folder,"核对记录.jsonl"),FileMode.CreateNew,FileAccess.Write))
            using(var stream=new StreamWriter(record))
                foreach(var line in lines)stream.WriteLine(line);
            int n=0;
            foreach(var path in Directory.EnumerateFiles(Path.Combine(good.Folder,"文件"),"*",SearchOption.AllDirectories))
            {
                string dest=Path.Combine(folder,Path.GetRelativePath(good.Folder,path));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var bytes=content(n++,File.ReadAllBytes(path));
                if(bytes==null)continue;
                using var fileHandle=new FileStream(dest,FileMode.CreateNew,FileAccess.Write);
                fileHandle.Write(bytes);
            }
            return folder;
        }
        string altered=Clone("damaged",(i,data)=>
        {
            if(i==0)return null;
            if(i==1)return data[..^1];
            if(i==2)data[0]^=0x10;
            return data;
        });
        var before=Directory.EnumerateFiles(altered,"*",SearchOption.AllDirectories).ToDictionary(x=>x,Digest);
        var issues=new List<ComparisonIssue>();
        var patch=Supplement.Review(plan,altered,onIssue:issues.Add);
        Require(patch.Comparison is {MatchedFiles:8,ArchiveIssues:3,SourceDifferences:0,MatchedFolders:4} &&
            patch.Files==3 && patch.Folders==0 && issues.Count==3,"missing, truncated and same-length replacement");
        Reject<IOException>(()=>VerifiedCopy.Run(patch,altered),"no writes into prior batch");
        Reject<IOException>(()=>VerifiedCopy.Run(patch,Path.Combine(altered,"文件")),"no writes below prior batch");
        var done=VerifiedCopy.Run(patch,target);
        var audit=ArchiveAudit.Run(done.Folder,done.ManifestSha256);
        Require(done is {Complete:true,VerifiedFiles:3,PreviousDifferences:0} &&
            audit is {Complete:true,ReceiptFormat:7,PriorWarnings:3,PriorWarningsUnknown:false,PreviousDifferences:0,VerifiedFiles:3} &&
            audit.PreviousReceipt==patch.Comparison!.PreviousReceipt,"separate restorable patch");
        Require(before.Count==Directory.EnumerateFiles(altered,"*",SearchOption.AllDirectories).Count() &&
            before.All(kv=>Digest(kv.Key)==kv.Value),"prior files unchanged");
        var repaired=Supplement.ReviewMany(plan,[new(altered),Batch(done)]);
        Require(repaired.Empty && repaired.Comparison is {MatchedFiles:11,ArchiveIssues:3,Pinned:false} &&
            repaired.Comparison.Batches[1] is {Files:3,ReceiptFormat:7,PriorWarnings:3} && repaired.Comparison.Warnings==3,"later batch can repair a miss without hiding the first problem");
        foreach(var item in patch.Items)
            Require(Digest(Path.Combine(done.Folder,"文件",item.Path.TrimStart('\\'))).Equals(
                source.ComputeHash(item),StringComparison.OrdinalIgnoreCase),"new data");
        foreach(string field in new[]{"volume","xid","snapshot","historical"})
        {
            string other=Clone("wrong-"+field,(_,_)=>null,row=>
            {
                if(field=="volume")row[field]=Guid.NewGuid();
                else if(field=="xid")row[field]=11;
                else if(field=="snapshot")row[field]="wrong time";
                else row[field]=true;
            });
            Reject<InvalidDataException>(()=>Supplement.Review(plan,other),"do not combine "+field);
        }
        // Same XID alone does not prove unchanged file bytes.
        var bytes=(byte[])original.Clone();
        bytes[130*4096+2]^=0x80;
        using var changed=new BufferSource(bytes);
        var otherCat=Open(changed);
        var revised=Supplement.Review(new(otherCat,[otherCat.Root]),good.Folder,good.ManifestSha256);
        Require(revised.Comparison is {SourceDifferences:1,MatchedFiles:10} &&
            revised.Items.Single().Name==file && !otherCat.Faulted,"stable difference from prior archive");
        var changedCopy=VerifiedCopy.Run(revised,target);
        Require(changedCopy is {Complete:true,PreviousDifferences:1} &&
            ArchiveAudit.Run(changedCopy.Folder) is {Complete:true,PriorWarnings:1,PreviousDifferences:1},"prior mismatch remains visible");
        var lateMatch=Supplement.ReviewMany(subset,[Batch(changedCopy),Batch(good)]);
        Require(lateMatch.Empty && lateMatch.Comparison is {SourceDifferences:1,MatchedFiles:1,Warnings:1} &&
            lateMatch.Comparison.Batches[1].Files==1,"correct fallback after distinct content");
        var earlierMatch=Supplement.ReviewMany(subset,[Batch(good),Batch(changedCopy)]);
        Require(earlierMatch.Empty && earlierMatch.Comparison is
            {SourceDifferences:0,MatchedFiles:1,UnusedDuplicates:1,ConflictingRecords:1,Warnings:1},
            "later duplicate was not read and its conflicting record remains visible");
        bytes[130*4096+6]^=1;
        var fault=VerifiedCopy.Run(revised,target);
        Require(fault is {Complete:false,Failed:1,Verified:0} && otherCat.Faulted,"source changed since comparison");
        using var interrupt=new CancellationTokenSource();
        using var tap=new TappingSource((byte[])original.Clone()){Callback=i=>{if(i>=3)interrupt.Cancel();}};
        var task=Open(tap);
        var cancelled=VerifiedCopy.Run(new(task,[task.Root]),target,cancel:interrupt.Token);
        Require(cancelled is {Cancelled:true,Verified:>0 and <11},"partially finished test");
        var left=Supplement.Review(plan,cancelled.Folder,cancelled.ManifestSha256);
        Require(left.Comparison!.MatchedFiles==cancelled.Verified && left.Files+cancelled.Verified==11,
            "cancelled batch excludes exactly the verified previous rows");
        var finished=VerifiedCopy.Run(left,target);
        Require(finished.Complete && finished.Verified+cancelled.Verified==11 &&
            finished.VerifiedBytes+cancelled.VerifiedBytes==plan.Bytes,"cancel and supplement conservation");
        Console.WriteLine("PASS  selected-only supplement, version gates, independent comparisons, cancellation and non-mutating recovery");
    }
}
