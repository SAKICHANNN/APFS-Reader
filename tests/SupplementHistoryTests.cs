using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    // No destination discovery. Publish only synthetic test inputs to private
    // folders, then use the normal read-only review and audit implementations.
    static void SupplementHistoryCases(byte[] original,string target)
    {
        using var source=new BufferSource(original);
        var cat=Open(source);
        var file=cat.Find("欢迎使用.txt")!;
        var selected=new CopyPlan(cat,[file]);
        byte[] contents=Contents(cat,file.Path);
        string sha=Convert.ToHexStringLower(SHA256.HashData(contents));
        var folder=Directory.CreateDirectory(Path.Combine(target,"history")).FullName;

        static JsonObject Node(object value)=>JsonSerializer.SerializeToNode(value)!.AsObject();
        static JsonObject Clone(JsonObject row)=>row.DeepClone().AsObject();
        JsonObject Begin(CopyPlan plan)=>Node(ReceiptWriter.BeginRecord(plan,"NTFS"));
        JsonObject End(CopyPlan plan,int differences=0)=>Node(ReceiptWriter.EndRecord(
            new CopyResult("","",1,1,0,0,contents.Length,false,true,null)
            {Comparison=plan.Comparison,PreviousDifferences=differences}));
        JsonObject Item(string? previous=null,string? digest=null)=>Node(new {type="verified",source=file.OriginalPath,relative=file.Name,
            id=file.ObjectId,size=contents.Length,first=digest??sha,second=digest??sha,readback=digest??sha,previous});
        string Make(string key,JsonObject begin,JsonObject item,JsonObject? end,bool include=true,byte[]? body=null)
        {
            var path=Directory.CreateDirectory(Path.Combine(folder,key)).FullName;
            using var f=new FileStream(Path.Combine(path,"核对记录.jsonl"),FileMode.CreateNew);
            using var writer=new StreamWriter(f,new UTF8Encoding(false)){NewLine="\n"};
            writer.WriteLine(begin.ToJsonString());
            writer.WriteLine(item.ToJsonString());
            if(end==null)writer.Write("{\"type\":\"en");
            else writer.WriteLine(end.ToJsonString());
            if(include)
            {
                var files=Directory.CreateDirectory(Path.Combine(path,"文件")).FullName;
                using var payload=new FileStream(Path.Combine(files,item["relative"]!.GetValue<string>()),FileMode.CreateNew);
                payload.Write(body??contents);
            }
            return path;
        }

        var old=Make("missing",Begin(selected),Item(),End(selected),false);
        var oldAudit=ArchiveAudit.Run(old);
        Require(oldAudit is {ReceiptFormat:3,OriginalComplete:true,Problems:1,Complete:false},
            "original job completion does not guarantee that the old file still exists");
        var patch=Supplement.Review(selected,old,oldAudit.ManifestSha256);
        Require(patch.Comparison is {PreviousCompleted:true,ArchiveIssues:1,SourceDifferences:0,Warnings:1} &&
            patch.Prior!.Single().Value==new Supplement.Evidence(sha,null),"unavailable old copy, no observed source difference");
        var begin=Begin(patch);
        var end=End(patch);
        var row=Item(sha);
        Require(begin["format"]!.GetValue<int>()==7 && begin["priorWarnings"]!.GetValue<int>()==1 &&
            end["PriorWarnings"]!.GetValue<int>()==1 && !End(selected).ContainsKey("PriorWarnings"),
            "single comparison count bound at both ends, ordinary receipts unchanged");
        var fresh=Make("single",begin,row,end);
        string pin=Digest(Path.Combine(fresh,"核对记录.jsonl"));
        var good=ArchiveAudit.Run(fresh,pin);
        Require(good is {Complete:true,Pinned:true,ReceiptFormat:7,PreviousDifferences:0,Problems:0,PriorWarnings:1,
            PriorWarningsUnknown:false} && good.PreviousReceipt==oldAudit.ManifestSha256,
            "correct replacement bytes do not erase the old issue");
        var later=Supplement.Review(selected,fresh,pin);
        Require(later is {Empty:true,Comparison:{Warnings:0,ArchiveIssues:0,MatchedFiles:1}} &&
            later.Comparison.Batches.Single() is {ReceiptFormat:7,PriorWarnings:1,PriorWarningsUnknown:false},
            "do not add an old comparison to the current comparison");
        var torn=Make("torn",begin,row,null);
        Require(ArchiveAudit.Run(torn) is {Complete:false,HasEnd:false,Matches:true,PriorWarnings:1},
            "a header alone is not a completed job");
        var named=Clone(row);
        named["identityNotice"]="synthetic spelling difference";
        var nameEnd=Clone(end);
        nameEnd["IdentityWarnings"]=1;
        var names=Make("name",begin,named,nameEnd);
        Require(ArchiveAudit.Run(names) is {Complete:true,PriorWarnings:1,IdentityWarnings:1,PreviousDifferences:0},
            "current identity advisory does not add another old issue");
        var folderBegin=Clone(begin);
        folderBegin["files"]=0;
        folderBegin["folders"]=1;
        folderBegin["bytes"]=0;
        var folderEnd=Clone(end);
        folderEnd["Planned"]=0;
        folderEnd["Verified"]=0;
        folderEnd["VerifiedBytes"]=0;
        var folderRow=Node(new {type="folder",id=30,source="/旅行手记",relative="旅行手记"});
        var folderBatch=Make("folder",folderBegin,folderRow,folderEnd,false);
        Directory.CreateDirectory(Path.Combine(folderBatch,"文件","旅行手记"));
        Require(ArchiveAudit.Run(folderBatch) is {Complete:true,PriorWarnings:1,VerifiedFolders:1,Recorded:0},
            "a folder issue need not have an earlier file digest");
        var interrupted=Item();
        interrupted["type"]="interrupted";
        var incomplete=Make("incomplete",Begin(selected),interrupted,null,false);
        var remaining=Supplement.Review(selected,incomplete);
        Require(remaining.Comparison is {Warnings:0,PreviousCompleted:false,WithoutRecord:1},
            "an absent prior verification is not an observed problem");
        var zero=Make("zero",Begin(remaining),Item(),End(remaining));
        Require(ArchiveAudit.Run(zero) is {ReceiptFormat:7,Complete:true,PriorWarnings:0,PriorWarningsUnknown:false},
            "known zero survives independently of the older job's completion");
        var other=(byte[])contents.Clone();
        other[0]^=1;
        var otherSha=Convert.ToHexStringLower(SHA256.HashData(other));
        var earlier=Make("other",Begin(selected),Item(digest:otherSha),End(selected),body:other);
        var mismatch=Supplement.Review(selected,earlier);
        Require(mismatch.Comparison is {ArchiveIssues:0,SourceDifferences:1,Warnings:1},"different old bytes");
        var changed=Make("different",Begin(mismatch),Item(otherSha),End(mismatch,1));
        Require(ArchiveAudit.Run(changed) is {Complete:true,PreviousDifferences:1,PriorWarnings:1,Problems:0},
            "prior digest difference is not a new local failure");

        // Each receipt agrees with its own payload. Only the selected object's
        // length contradicts the older record, before or after a usable copy.
        var shorter=contents[..^1];
        string shortSha=Convert.ToHexStringLower(SHA256.HashData(shorter));
        var shortBegin=Begin(selected);
        shortBegin["bytes"]=shorter.Length;
        var shortItem=Item(digest:shortSha);
        shortItem["size"]=shorter.Length;
        var shortEnd=End(selected);
        shortEnd["VerifiedBytes"]=shorter.Length;
        var shortPath=Make("short",shortBegin,shortItem,shortEnd,body:shorter);
        var shortAudit=ArchiveAudit.Run(shortPath);
        Require(shortAudit.Complete,"shorter prior file matches its receipt");
        var conflict=new PreviousBatch(shortPath,shortAudit.ManifestSha256);
        var match=new PreviousBatch(fresh,pin);
        foreach(bool first in new[]{true,false})
        {
            var issues=new List<ComparisonIssue>();
            int index=first?0:1;
            var combined=Supplement.ReviewMany(selected,first?[conflict,match]:[match,conflict],onIssue:issues.Add);
            Require(combined.Empty && combined.Comparison is {MatchedFiles:1,Warnings:1,ConflictingRecords:1,LengthConflicts:1,
                UnusedDuplicates:0,WithoutRecord:0,SourceDifferences:0,ArchiveIssues:0} review &&
                review.Batches[index] is {ConflictingRecords:1,Files:0} && review.Batches[1-index].Files==1 &&
                issues.Count==1 && issues[0].Batch==index+1 && issues[0].Path=="文件\\"+file.Name,
                "length conflict remains visible "+(first?"before":"after")+" a match");
        }
        var single=Supplement.Review(selected,shortPath,conflict.Expected);
        Require(single.Files==1 && single.Comparison is {MatchedFiles:0,Warnings:1,WithoutRecord:0,
            ConflictingRecords:1,LengthConflicts:1} && single.Prior!.Single().Value==new Supplement.Evidence(shortSha,null),
            "length conflict alone preserves the old digest without claiming a source read");
        var repair=Make("length-repair",Begin(single),Item(shortSha),End(single,1));
        Require(ArchiveAudit.Run(repair) is {Complete:true,ReceiptFormat:7,PriorWarnings:1,PreviousDifferences:1},
            "length conflict survives a single-batch replacement");
        foreach(string field in new[]{"source","id","relative"})
        {
            var unrelated=Clone(shortItem);
            if(field=="id")unrelated[field]=file.ObjectId+1;
            else unrelated[field]=field=="source"?"/different.txt":"different.txt";
            var path=Make("other-"+field,shortBegin,unrelated,shortEnd,body:shorter);
            Require(Supplement.Review(selected,path).Comparison is {Warnings:0,WithoutRecord:1},
                "different "+field+" does not imply a length conflict");
        }
        var directory=Node(new {type="folder",id=file.ObjectId,source=file.OriginalPath,relative=file.Name});
        string directoryPath=Make("different-kind",folderBegin,directory,folderEnd,false);
        Require(Supplement.Review(selected,directoryPath).Comparison is {Warnings:0,WithoutRecord:1},
            "a folder is not a conflicting file");
        var mixed=Supplement.ReviewMany(selected,[match,new(earlier),conflict]);
        Require(mixed.Empty && mixed.Comparison is {Warnings:2,UnusedDuplicates:1,ConflictingRecords:2,
            LengthConflicts:1},"length and unused digest conflicts are counted independently");
        using(var attrSource=new BufferSource(original))
        {
            var tree=Open(attrSource);
            var owner=tree.Find(file.Path)!;
            owner.Attributes=[new("test.attr",contents.Length,new Inline(contents,"attr"),null)];
            var attributes=new CopyPlan(tree,[owner],includeAttributes:true);
            var head=Clone(shortBegin);
            head["files"]=0;
            head["attributes"]=1;
            var attr=Clone(shortItem);
            attr["relative"]=$"{owner.ObjectId:X16}\\0001.bin";
            var tail=Clone(shortEnd);
            tail["VerifiedAttributes"]=1;
            foreach(string key in new[]{"test.attr","other.attr"})
            {
                attr["attribute"]=key;
                var path=Make(key,head,attr,tail,false);
                var review=Supplement.Review(attributes,path);
                int expected=key=="test.attr"?1:0;
                Require(review.ExtraCount==1 && review.Files==1 && review.Comparison is {ArchiveIssues:0} result &&
                    result.LengthConflicts==expected && result.Warnings==expected && result.WithoutRecord==2-expected,
                    "attribute slot alone is not an identity: "+key);
            }
        }

        // Neither a missing field nor the explicit null from the old writer
        // proves absence of issues. The digest need not identify any local job.
        var legacy=Clone(begin);
        legacy["format"]=4;
        legacy["previousReceipt"]=new string('e',64);
        legacy.Remove("priorWarnings");
        legacy.Remove("priorIdentityWarnings");
        legacy.Remove("previousReceipts");
        var footer=Clone(end);
        footer.Remove("PriorWarnings");
        footer.Remove("IdentityWarnings");
        var v4=Make("legacy",legacy,row,footer);
        var before=ArchiveAudit.Run(v4);
        Require(before is {ReceiptFormat:4,Complete:true,PriorWarnings:null,PriorWarningsUnknown:true,PreviousDifferences:0},
            "old single receipt needs no prior folder and has unknown comparison history");
        legacy["priorWarnings"]=null;
        var recent=Make("legacy-null",legacy,row,footer);
        Require(ArchiveAudit.Run(recent) is {Complete:true,PriorWarnings:null,PriorWarningsUnknown:true},
            "legacy null is unknown");
        var reuse=Supplement.Review(selected,v4,before.ManifestSha256);
        Require(reuse is {Empty:true,Comparison:{Warnings:0}} && reuse.Comparison.Batches.Single() is
            {ReceiptFormat:4,PriorWarnings:null,PriorWarningsUnknown:true},"reuse carries unknown history separately");

        var lost=Make("legacy-missing",legacy,row,footer,false);
        var group=Supplement.ReviewMany(selected,[new(old),new(lost)]);
        Require(group.Comparison is {Warnings:2,ArchiveIssues:2} && group.Comparison.Batches[1].PriorWarningsUnknown,
            "two failed old copies are two observations for one item");
        var grouped=Make("grouped-history",Begin(group),row,End(group));
        Require(ArchiveAudit.Run(grouped) is {Complete:true,ReceiptFormat:9,InheritedHistoryNeedsReview:true,
            PriorWarnings:2,PriorWarningsUnknown:false,PreviousReceipts.Count:2},
            "legacy history is not counted again as a third issue");
        var ordinaryGroup=Supplement.ReviewMany(selected,[new(old),new(incomplete)]);
        Require(!End(ordinaryGroup).ContainsKey("PriorWarnings") &&
            ArchiveAudit.Run(Make("ordinary-group",Begin(ordinaryGroup),row,End(ordinaryGroup))) is
            {ReceiptFormat:6,Complete:true,PriorWarnings:1,InheritedHistoryNeedsReview:false,PreviousReceipts.Count:2},
            "no inherited history keeps the old grouped layout");
        const string marker="inheritedHistoryNeedsReview",summary="InheritedHistoryNeedsReview";
        var oldHead=Begin(group);
        var oldTail=End(group);
        oldHead["format"]=6;
        oldHead.Remove(marker);
        oldTail.Remove(summary);
        oldTail.Remove("PriorWarnings");
        oldHead.Remove("priorIdentityWarnings");
        oldTail.Remove("IdentityWarnings");
        Require(ArchiveAudit.Run(Make("multi",oldHead,row,oldTail)) is
            {ReceiptFormat:6,Complete:true,PriorWarnings:2,PriorWarningsUnknown:false,PreviousReceipts.Count:2},
            "an early grouped receipt without identity fields can have two issues per row");
        oldHead["priorWarnings"]=0;
        var invalidSix=Make("missing-v6-issue",oldHead,row,oldTail);
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(invalidSix),"one old digest implies at least one v6 issue");

        // Only a previous job's earlier name notice remains. It must survive
        // further supplements without being added to either local count.
        var advisoryHead=Begin(remaining);
        advisoryHead["priorIdentityWarnings"]=2;
        var separate=Item();
        separate["source"]="/other.txt";
        separate["relative"]="other.txt";
        separate["id"]=file.ObjectId+1;
        var advisory=Make("earlier-names",advisoryHead,separate,End(remaining));
        var inherited=Supplement.Review(selected,advisory);
        Require(inherited.Comparison is {HistoryNeedsReview:true,Warnings:0,CheckNames:false,PriorIdentityWarnings:0},
            "a historical notice does not imply a new name warning");
        var next=Make("inherited",Begin(inherited),Item(),End(inherited));
        Require(ArchiveAudit.Run(next) is {Complete:true,ReceiptFormat:8,InheritedHistoryNeedsReview:true,
            PriorWarnings:0,PriorIdentityWarnings:0,PreviousDifferences:0,Problems:0},"single inherited warning");
        Require(Supplement.Review(selected,next) is {Empty:true,Comparison:{HistoryNeedsReview:true,Warnings:0,
            Batches:[{InheritedHistoryNeedsReview:true,HistoryNeedsReview:true}]}},"matching bytes retain inherited history");
        var interruptedNext=Make("inherited-torn",Begin(inherited),interrupted,null,false);
        Require(ArchiveAudit.Run(interruptedNext) is {HasEnd:false,Complete:false,InheritedHistoryNeedsReview:true},
            "an interrupted supplement retains inherited history from its header");
        foreach(bool reverse in new[]{false,true})
        {
            var follow=Supplement.ReviewMany(selected,reverse?[new(incomplete),new(interruptedNext)]:
                [new(interruptedNext),new(incomplete)]);
            var twice=Make(reverse?"reversed-history":"later-history",Begin(follow),Item(),End(follow));
            Require(ArchiveAudit.Run(twice) is {Complete:true,ReceiptFormat:9,InheritedHistoryNeedsReview:true,
                PriorWarnings:0,PriorIdentityWarnings:0,PreviousDifferences:0} &&
                Supplement.Review(selected,twice) is {Empty:true,Comparison:{HistoryNeedsReview:true,Warnings:0}},
                "a later generation carries the flag independently of input order");
        }

        var detached=Node(new {type="begin",format=5,algorithm="SHA-256",volume=cat.Volume.Uuid,xid=cat.Volume.Xid,
            historical=false,partial=true,snapshot=(string?)null,files=1,unavailable=0,attributes=0,folders=0,
            bytes=contents.Length,independent=true,manifestSha256=new string('a',64),referenceCount=1,root="/"});
        var isolated=Node(new {type="verified",id=33,source="/@detached/0000000000000021",
            relative="记录-000001-0000000000000021.txt",size=contents.Length,expected=sha,expectedPath=file.Name,
            number=1,first=sha,second=sha,readback=sha,outcome="Match"});
        var independent=Make("independent",detached,isolated,End(selected));
        Require(ArchiveAudit.Run(independent) is {ReceiptFormat:5,Complete:true,IndependentManifest:not null,
            PriorWarningsUnknown:false},"independent receipt remains auditable");
        Reject<InvalidDataException>(()=>Supplement.Review(selected,independent),"no detached reuse");

        void Invalid(string name,Action<JsonObject,JsonObject,JsonObject> change)
        {
            var head=Clone(begin);
            var entry=Clone(row);
            var tail=Clone(end);
            change(head,entry,tail);
            var path=Make("invalid-"+name,head,entry,tail,false);
            Reject<InvalidDataException>(()=>ArchiveAudit.Run(path),name);
        }
        Invalid("missing-old-names",(h,_,_)=>h.Remove("priorIdentityWarnings"));
        Invalid("missing-current-names",(_,_,e)=>e.Remove("IdentityWarnings"));
        Invalid("missing-count",(h,_,_)=>h.Remove("priorWarnings"));
        Invalid("null-count",(h,_,_)=>h["priorWarnings"]=null);
        Invalid("negative",(h,_,_)=>h["priorWarnings"]=-1);
        Invalid("out-of-range",(h,_,_)=>h["priorWarnings"]=AuditReceipt.MaxLines+1);
        Invalid("string",(h,_,_)=>h["priorWarnings"]="1");
        Invalid("missing-footer-count",(_,_,e)=>e.Remove("PriorWarnings"));
        Invalid("different-count",(_,_,e)=>e["PriorWarnings"]=0);
        Invalid("dropped-evidence",(_,r,_)=>r["previous"]=null);
        Invalid("wrong-differences",(_,_,e)=>e["PreviousDifferences"]=1);
        Invalid("erased-count",(h,_,e)=>{h["priorWarnings"]=0;e["PriorWarnings"]=0;});
        Invalid("inflated-count",(h,_,e)=>{h["priorWarnings"]=2;e["PriorWarnings"]=2;});
        Invalid("multi-link",(h,_,_)=>h["previousReceipts"]=new JsonArray(sha,sha));
        Invalid("invalid-link",(h,_,_)=>h["previousReceipt"]="../missing");
        Invalid("legacy-count",(h,_,e)=>{h["format"]=4;e.Remove("PriorWarnings");});
        Invalid("legacy-footer",(h,_,_)=>{h["format"]=4;h.Remove("priorWarnings");});
        Invalid("old-header-flag",(h,_,_)=>h[marker]=true);
        Invalid("old-footer-flag",(_,_,e)=>e[summary]=null);
        Invalid("old-row-flag",(_,r,_)=>r[marker.ToUpperInvariant()]=false);
        foreach(var plan in new[]{inherited,group})
        {
            void Bad(string key,Action<JsonObject,JsonObject,JsonObject> edit)
            {
                var h=Begin(plan);
                var r=plan==group?Clone(row):Item();
                var e=End(plan);
                edit(h,r,e);
                var bad=Make($"bad-{(plan==group?9:8)}-{key}",h,r,e,false);
                Reject<InvalidDataException>(()=>ArchiveAudit.Run(bad),key);
            }
            Bad("no-header",(h,_,_)=>h.Remove(marker));
            Bad("no-footer",(_,_,e)=>e.Remove(summary));
            Bad("false-header",(h,_,_)=>h[marker]=false);
            Bad("false-footer",(_,_,e)=>e[summary]=false);
            Bad("both-false",(h,_,e)=>{h[marker]=false;e[summary]=false;});
            Bad("null-header",(h,_,_)=>h[marker]=null);
            Bad("string-footer",(_,_,e)=>e[summary]="true");
            Bad("wrong-case",(h,_,_)=>{h.Remove(marker);h[summary]=true;});
            Bad("duplicate",(_,_,e)=>e[marker]=true);
            Bad("item-marker",(_,r,_)=>r[marker]=true);
            Bad("count",(_,_,e)=>e["PriorWarnings"]=1);
            Bad("names",(h,_,_)=>h.Remove("priorIdentityWarnings"));
            Bad("wrong-links",(h,_,_)=>h["format"]=plan==group?8:9);
        }
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(changed,pin),"pin must still bind the complete record");
        Console.WriteLine("PASS  supplement length conflicts, warning history, formats 4-9, repeated inheritance and malformed records");
    }
}
