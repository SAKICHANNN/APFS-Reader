using System.Text;
using System.Text.Json;
using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void IdentityReceiptTests(string root,string target)
    {
        using var image=new BufferSource(File.ReadAllBytes(Path.Combine(root,"sample","IdentityWarnings.apfs")));
        var cat=Open(image);
        var first=cat.Find("待核对.txt")!;
        var second=cat.Find("受影响/导入/单向警告.txt")!;
        var good=cat.Find("正常/可读.txt")!;
        var all=new CopyPlan(cat,[cat.Root]);
        Require(all is {Files:4,Unavailable:2,ExtraCount:1,IdentityWarnings:3,Bytes:71},
            "file and attribute warning counts do not include blocked paths");
        var sample=new CopyPlan(cat,[first,good]);
        Require(sample is {Files:2,ResourceForks:1,IdentityWarnings:2,Bytes:44},"file and separate fork have same source path");
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(sample,target),"limited catalog requires acknowledgment");
        var old=VerifiedCopy.Run(sample,target,allowUncertain:true);
        Require(old is {Complete:true,IdentityWarnings:2,VerifiedFiles:2,VerifiedAttributes:1,VerifiedBytes:44},
            "byte verification independent of directory identity");
        CheckReceiptBudget(sample,old);
        Require(ArchiveAudit.Run(old.Folder,old.ManifestSha256) is {Complete:true,Pinned:true,IdentityWarnings:2,PriorIdentityWarnings:0,Problems:0},
            "audit carries forward the number of entries with name notices");
        int alerted=0,other=0;
        foreach(string line in File.ReadLines(old.Manifest))
        {
            using var doc=JsonDocument.Parse(line);
            var json=doc.RootElement;
            if(json.GetProperty("type").GetString()!="verified")continue;
            if(json.GetProperty("id").GetUInt64()==first.ObjectId)
            {
                Require(json.GetProperty("identityNotice").GetString()==first.IdentityNotice,"notice describes this directory slot");
                alerted++;
            }
            else
            {
                Require(json.GetProperty("identityNotice").ValueKind==JsonValueKind.Null,"independent path remains unmarked");
                other++;
            }
        }
        Require(alerted==2 && other==1,"advised rows include both forks");
        var already=Supplement.Review(sample,old.Folder,old.ManifestSha256);
        Require(already is {Empty:true,IdentityWarnings:0,Comparison:{IdentityWarnings:2,PriorIdentityWarnings:2,CheckNames:true,
            AlreadyMatched:3,Warnings:0}},"supplement retains current and previous name risk, not a digest failure");
        var next=Supplement.Review(new CopyPlan(cat,[first,good,second]),old.Folder,old.ManifestSha256);
        Require(next is {Files:1,ExtraCount:0,IdentityWarnings:1,Comparison:{IdentityWarnings:3,PriorIdentityWarnings:2}},
            "old evidence does not erase or inflate remaining warnings");
        var patch=VerifiedCopy.Run(next,target,allowUncertain:true);
        Require(patch is {Complete:true,IdentityWarnings:1,VerifiedFiles:1} &&
            ArchiveAudit.Run(patch.Folder,patch.ManifestSha256) is {Complete:true,IdentityWarnings:1,PriorIdentityWarnings:2},
            "offline audit distinguishes this receipt from the entire previous receipt");
        var matched=Supplement.ReviewMany(new CopyPlan(cat,[first,good,second]),
            [new(old.Folder,old.ManifestSha256),new(patch.Folder,patch.ManifestSha256)]);
        Require(matched is {Empty:true,Comparison:{IdentityWarnings:3,PriorIdentityWarnings:3,AlreadyMatched:4,CheckNames:true}},
            "previous references are not double counted");
        var mix=VerifiedCopy.Run(all,target,allowUncertain:true);
        Require(mix is {Complete:false,Verified:5,Skipped:2,IdentityWarnings:3,VerifiedBytes:71} &&
            ArchiveAudit.Run(mix.Folder,mix.ManifestSha256) is {Complete:false,Matches:true,IdentityWarnings:3} &&
            !File.Exists(Path.Combine(mix.Folder,"文件","冲突甲.txt")) &&
            !File.Exists(Path.Combine(mix.Folder,"文件","受影响","冲突乙.txt")),
            "crossed paths are skipped even together with eligible files");
        string original=File.ReadAllText(old.Manifest);
        AuditReceipt Replay(string text)
        {
            string file=Path.Combine(target,Guid.NewGuid().ToString("N")+".jsonl");
            using var io=new FileStream(file,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
            io.Write(Encoding.UTF8.GetBytes(text));io.Flush();io.Position=0;
            return AuditReceipt.Read(io,default);
        }
        const string end=",\"IdentityWarnings\":2";
        Require(original.Contains(end) && original.Contains(first.IdentityNotice!),"identity fields in original");
        Reject<InvalidDataException>(()=>Replay(original.Replace(end,"")),"warned journal cannot drop summary");
        Reject<InvalidDataException>(()=>Replay(original.Replace(end,",\"IdentityWarnings\":3")),"inconsistent warning total");
        Reject<InvalidDataException>(()=>Replay(original.Replace(first.IdentityNotice!,new string('x',513))),"name notice too long");
        Require(Replay(original[..original.LastIndexOf("{\"type\":\"end\"",StringComparison.Ordinal)]+
            "{\"typ") is {Complete:false,Finished:false,IdentityWarnings:2,Files:2},"torn footer keeps prior warnings only");
        Require(Replay(original.Replace(end,"").Replace(",\"priorIdentityWarnings\":null","")
            .Replace(",\"identityNotice\":null","").Replace(",\"identityNotice\":\""+first.IdentityNotice+"\"",""))
            is {Complete:true,IdentityWarnings:0,Files:2},"legacy receipt may have no per-name evidence");
        Require(File.ReadAllText(old.Manifest)==original,"old committed journal never changed");
        Console.WriteLine("PASS  copy, audit, old receipts, two supplements, identity totals and incomplete footer");
    }
}
