using System.Text.Json;
using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class TappingSource(byte[] data):ISource
    {
        readonly BufferSource inner=new(data);
        public Action<int>? Callback;
        int reads;
        public long Length=>inner.Length;
        public void Read(long offset,Span<byte> destination)
        {
            if(offset>=130*4096)Callback?.Invoke(++reads);
            inner.Read(offset,destination);
        }
        public void Dispose()=>inner.Dispose();
    }
    public static void TestCopy(string root)
    {
        string target=Path.GetFullPath(Path.Combine(root,"copy-test",Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(target);
        byte[] expected=File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs"));
        using var image=new BufferSource(expected);
        var cat=Open(image);
        DigestCases(root,target,cat,expected);
        IndependentCases(root,target);
        var plan=new CopyPlan(cat,[cat.Root,cat.Find("旅行手记")!,cat.Find("欢迎使用.txt")!]);
        Require(plan.Files==11 && plan.Folders==4 && plan.Unavailable==0,"dedup nested selections");
        IdentityReceiptTests(root,target);
        TransferProgressChecks(target,plan);
        ReceiptBudgetTests(plan,target);
        var result=VerifiedCopy.Run(plan,target);
        CheckReceiptBudget(plan,result);
        Console.WriteLine($"copy verified {result.Verified} failed {result.Failed} {result.Error}");
        Require(result.Complete && result.VerifiedBytes==plan.Bytes,"verified batch");
        Require(Digest(result.Manifest).ToLowerInvariant()==result.ManifestSha256,"manifest digest");
        var audit=ArchiveAudit.Run(result.Folder,result.ManifestSha256);
        Require(audit is {Complete:true,VerifiedFiles:11,VerifiedFolders:4,Pinned:true} && audit.VerifiedBytes==plan.Bytes,
            "full audit "+audit.Problems+" "+audit.Issues.FirstOrDefault());
        var records=File.ReadLines(result.Manifest).Select(s=>JsonDocument.Parse(s).RootElement).ToArray();
        Require(records.Length==17 && records.First().GetProperty("type").GetString()=="begin" &&
            records.Last().GetProperty("Complete").GetBoolean(),"receipt");
        foreach(var e in cat.Root.Descendants().Where(e=>e.Readable))
        {
            string file=Path.Combine(result.Folder,"文件",e.Path.TrimStart('\\'));
            Require(File.ReadAllBytes(file).AsSpan().SequenceEqual(Contents(cat,e.Path)),"byte equality");
            var row=records.Single(s=>s.GetProperty("type").GetString()=="verified" &&
                s.GetProperty("relative").GetString()==e.Path.TrimStart('\\'));
            string digest=Digest(file).ToLowerInvariant();
            Require(new[]{"first","second","readback"}.All(k=>row.GetProperty(k).GetString()==digest),"three SHA-256 digests");
            Require(File.GetLastWriteTimeUtc(file)==e.ModifiedUtc,"mtime");
        }
        Console.WriteLine("PASS  verified copy, independent reread, journal, modification times");
        SupplementCases(target,plan,result,expected);
        MultiBatchCases(target,plan,result,expected);
        ReuseObservationCases(target,plan);
        var one=cat.Find("欢迎使用.txt")!;
        using(var pinned=new OutputDirectory(target))
        {
            pinned.Begin();
            string path=Path.Combine(pinned.Current,one.Name);
            File.WriteAllText(path,"existing");
            using(var tmp=pinned.Create(one.Name))
            {
                tmp.Stream.Write([1,2,3]);
                Reject<IOException>(()=>tmp.Publish(null),"non-replacing publication");
            }
            Require(File.ReadAllText(path)=="existing" && Directory.EnumerateFiles(pinned.Current).Count()==1,"conflict preserved");
            Reject<IOException>(()=>pinned.Enter(@"..\x"),"directory traversal");
            Reject<IOException>(()=>pinned.Create("name:stream"),"alternate stream");
            Reject<IOException>(()=>pinned.Create(@"..\x"),"path name");
        }
        Reject<IOException>(()=>new OutputDirectory(@"\\server\share"),"network output");
        Reject<IOException>(()=>new OutputDirectory(@"\\.\PhysicalDrive0"),"device path");
        Reject<IOException>(()=>new OutputDirectory(@"C:\dir:stream"),"stream path");
        string junction=Path.GetFullPath(Path.Combine(root,"junction-check","redirect"));
        if(Directory.Exists(junction))
        {
            Require(File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint),"expected test junction");
            Reject<IOException>(()=>new OutputDirectory(junction),"pinned junction");
            Console.WriteLine("PASS  reparse location rejected");
        }
        Console.WriteLine("PASS  no overwrite, no target escape");
        using var cancel=new CancellationTokenSource();
        using var atCancel=new TappingSource(expected){Callback=_=>cancel.Cancel()};
        var cc=Open(atCancel);
        var interrupted=VerifiedCopy.Run(new(cc,[cc.Find(one.Path)!]),target,cancel:cancel.Token);
        Require(interrupted.Cancelled && interrupted.Verified==0 && !interrupted.Complete &&
            !Directory.EnumerateFiles(Path.Combine(interrupted.Folder,"文件")).Any(),"cancellation has no false final files");

        byte[] changing=(byte[])expected.Clone();
        using var unstable=new TappingSource(changing) {Callback=n=>{if(n==2)changing[130*4096]^=0x20;}};
        var u=Open(unstable);
        int invalidations=0;
        u.Invalidated+=_=>invalidations++;
        var failed=VerifiedCopy.Run(new(u,[u.Find(one.Path)!]),target);
        Require(!failed.Complete && failed.Verified==0 && failed.Failed==1 && failed.Error?.Contains("哈希") == true &&
            !Directory.EnumerateFiles(Path.Combine(failed.Folder,"文件")).Any(),"mismatch preserved only as diagnostic");
        Reject<IOException>(()=>u.Verify(),"unstable source rejected");
        Require(u.Faulted && invalidations==1,"mismatch invalidates and notifies mount once");
        Console.WriteLine("PASS  cancellation and unstable source refused");
        using var bad=new ImageSource(Path.Combine(root,"sample","Adversarial.apfs"));
        var partial=Open(bad);
        var selected=new CopyPlan(partial,[partial.Find("边界/云端占位")!,partial.Find("边界/缺失记录")!,partial.Find("欢迎使用.txt")!]);
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(selected,target),"partial tree must be acknowledged");
        var mixed=VerifiedCopy.Run(selected,target,allowUncertain:true);
        CheckReceiptBudget(selected,mixed);
        Require(mixed is {Verified:1,Skipped:2,Failed:0,Stable:true,Complete:false},"partial copy accounting");
        Console.WriteLine("PASS  partial tree skipped unavailable paths");
        using var normal=new ImageSource(Path.Combine(root,"fixtures","case_sensitive.img"));
        var real=Open(normal);
        var fork=real.Find("dir/resourcefork")!;
        Entry[] selectedReal=[fork,real.Find("dir/xattr-large")!,real.Find("dir/xattr-dir")!];
        foreach(bool all in new[]{false,true})
        {
            var parts=new CopyPlan(real,selectedReal,includeAttributes:all);
            Require(parts.ResourceForks==1 && parts.OptionalAttributes>=2 &&
                parts.ExtraCount==(all?parts.OptionalAttributes+1:1),"resource fork plan");
            var batch=VerifiedCopy.Run(parts,target);
            CheckReceiptBudget(parts,batch);
            Require(batch.Complete && batch.VerifiedFiles==parts.Files && batch.VerifiedAttributes==parts.ExtraCount &&
                batch.VerifiedBytes==parts.Bytes,"resource receipt counts "+batch.Error);
            var again=ArchiveAudit.Run(batch.Folder,batch.ManifestSha256);
            Require(again.Complete && again.VerifiedAttributes==parts.ExtraCount,"audit attribute contents");
            var completePlan=new CopyPlan(real,selectedReal,includeAttributes:true);
            var extrasOnly=Supplement.Review(completePlan,batch.Folder,batch.ManifestSha256);
            Require(extrasOnly.Empty==all && extrasOnly.Items.Count==0 && extrasOnly.ResourceForks==0 &&
                extrasOnly.ExtraCount==completePlan.ExtraCount-parts.ExtraCount,"fork and optional attributes matched separately");
            if(!all)
            {
                var only=VerifiedCopy.Run(extrasOnly,target);
                Require(only is {Complete:true,VerifiedFiles:0} && only.VerifiedAttributes==completePlan.OptionalAttributes &&
                    ArchiveAudit.Run(only.Folder).Complete,"supplement containing only attribute data");
                var union=Supplement.ReviewMany(completePlan,[Batch(batch),Batch(only)]);
                Require(union.Empty && union.Comparison is {MatchedAttributes:>1,Warnings:0} &&
                    union.Comparison.MatchedAttributes==completePlan.ExtraCount &&
                    union.Comparison.MatchedBytes==completePlan.Bytes,"default and optional streams combined once");
            }
            string extra=Path.Combine(batch.Folder,"附加数据");
            Require(File.ReadAllBytes(Path.Combine(extra,fork.ObjectId.ToString("X16"),"ResourceFork.bin")).AsSpan()
                .SequenceEqual("Resource fork data\n"u8),"mac resource export");
            Require(new FileInfo(Path.Combine(batch.Folder,"文件","dir","resourcefork")).Length==0,"empty main data retained");
            var rows=File.ReadLines(batch.Manifest).Select(s=>JsonDocument.Parse(s).RootElement)
                .Where(r=>r.GetProperty("type").GetString()=="verified" && r.GetProperty("attribute").GetString()!=null).ToArray();
            Require(rows.Length==parts.ExtraCount,"attribute journal");
            foreach(var r in rows)
            {
                var e=real.Find(r.GetProperty("source").GetString()!)!;
                var attr=e.Attributes.Single(a=>a.Name==r.GetProperty("attribute").GetString());
                string path=Path.Combine(extra,r.GetProperty("relative").GetString()!);
                Require(Digest(path).ToLowerInvariant()==real.ComputeHash(e,attribute:attr),"attribute bytes");
            }
        }
        Console.WriteLine("PASS  separate Mac resource fork, external and folder attributes, opt-in and receipts");
        Require(ArchiveAudit.Run(mixed.Folder) is {Complete:false,Matches:true,Recorded:1,Planned:3},"audit partial original");
        Require(ArchiveAudit.Run(interrupted.Folder) is {Complete:false,HasEnd:true,OriginalComplete:false},"audit cancellation");
        Require(ArchiveAudit.Run(failed.Folder) is {Complete:false,Recorded:0,Problems:0},"audit failed batch");
        Console.WriteLine("PASS  independent partial, cancelled and failed status");
        AuditCases(target,result);
    }
}
