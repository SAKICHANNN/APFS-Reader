using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace Apfs.Tests;

internal static partial class Suite
{
    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool LocalHardLink(string name,string existing,IntPtr security);
    sealed class OnLocalProgress(Action<ScanProgress> action):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>action(value);
    }

    public static void LocalCheck(string root)
    {
        var tmp=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"local-check",Guid.NewGuid().ToString("N")))).FullName;
        string Folder(string name)=>Directory.CreateDirectory(Path.Combine(tmp,name)).FullName;
        static string New(string folder,string name,byte[] bytes)
        {
            var target=Path.Combine(folder,name);
            using var stream=new FileStream(target,FileMode.CreateNew);
            stream.Write(bytes);
            return target;
        }
        LocalNameChecks(root,tmp);
        byte[] image=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        LocalPathSpellingTests(tmp,image);
        using var source=new BufferSource(image);
        using var session=new Session(source,"fixture","fixture");
        var view=session.Inspect(session.Layout.Single());
        var cat=session.Read(view.Selection.Volumes.Single());
        var first=cat.Find("欢迎使用.txt")!;
        var folder=cat.Find("旅行手记")!;
        byte[] content=Contents(cat,first.Path);
        string example=Folder("backup");
        int files=0,dirs=0;
        foreach(var entry in cat.Root.Descendants())
        {
            string p=Path.Combine(example,entry.Path.TrimStart('\\'));
            if(entry.IsFolder){Directory.CreateDirectory(p);dirs++;}
            else {New(Path.GetDirectoryName(p)!,entry.Name,Contents(cat,entry.Path));files++;}
        }
        var extra=New(example,"unrelated.txt",[1,2,3]);
        using var guard=new FileStream(extra,FileMode.Open,FileAccess.Read,FileShare.None);
        long before=source.DataReads;
        var plan=LocalReview.Preview(cat,cat.Root,example);
        Require(plan.State==ReviewState.Preview && plan.Totals is {Pending:11,FoldersPresent:4,Attention:0} &&
            plan.Rows.Count==files+dirs && plan.EligibleBytes==30659 && !plan.AllVisibleMatch &&
            plan.Rows.All(r=>r.SourceHash==null && r.LocalHash==null) && before==source.DataReads,
            "preview has fixed scope without data reads");
        var full=plan.Verify(true);
        Require(full.AllVisibleMatch && full.AllCompared && full.Totals is {Pending:0,Matches:11,MatchedBytes:30659} &&
            full.Rows.All(r=>r.Source.IsFolder || r.LocalHash?.Length==64 && r.LocalRepeat==r.LocalHash &&
                r.SourceHash==r.LocalHash && r.SourceRepeat==r.LocalHash),"two independent reads per side incl. empty files");
        Require(plan.State==ReviewState.Preview && plan.Totals.Pending==11,"preview immutable");
        Reject<InvalidOperationException>(()=>full.Verify(),"no implicit rerun");
        string backup=Path.Combine(example,folder.Name);
        var sub=LocalReview.Preview(cat,folder,backup).Verify();
        Require(sub.AllVisibleMatch && sub.Totals is {Matches:3,FoldersPresent:1} &&
            sub.Rows.All(x=>!x.Relative.StartsWith(folder.Name) && x.LocalRepeat==null && x.SourceRepeat==null),
            "subfolder matches without adding root twice");
        string chosen=New(tmp,"explicitly renamed.txt",content);
        var single=LocalReview.Preview(cat,first,chosen);
        Require(single.Verify(true).AllVisibleMatch && single.Rows.Single().Relative==Path.GetFileName(chosen),
            "explicitly selected individual filename");
        string report=Folder("reports");
        Reject<IOException>(()=>full.Save(example),"no report in compared folder");
        Reject<IOException>(()=>full.Save(backup),"no report under compared folder");
        var receipt=full.Save(report);
        string[] lines=File.ReadAllLines(receipt.Path);
        Require(lines.Length==17 && Digest(receipt.Path).Equals(receipt.Sha256,StringComparison.OrdinalIgnoreCase) &&
            JsonDocument.Parse(lines[0]).RootElement.GetProperty("visibleDataForksOnly").GetBoolean() &&
            !JsonDocument.Parse(lines[0]).RootElement.GetProperty("localExtrasChecked").GetBoolean() &&
            JsonDocument.Parse(lines[^1]).RootElement.GetProperty("allVisibleMatch").GetBoolean() &&
            !lines.Any(l=>l.Contains("unrelated.txt") || l.Contains(nameof(FileKey)) || l.Contains(Path.GetFileName(tmp))),
            "report covers only projected scope and omits unrelated paths and local ids");
        Require(Directory.GetFileSystemEntries(example,"*",SearchOption.AllDirectories).Length==files+dirs+1,
            "non-producing check");
        Console.WriteLine("PASS  local preview scope, folder and file matching, no implicit payloads, unrelated files untouched");

        byte[] altered=(byte[])content.Clone();altered[^1]^=1;
        var variants=Folder("variants");
        string wrong=New(variants,"wrong.txt",altered);
        var mismatch=LocalReview.Preview(cat,first,wrong).Verify(true);
        Require(!mismatch.AllVisibleMatch && mismatch.AllCompared && mismatch.Totals.Mismatches==1 &&
            mismatch.Rows[0].LocalHash!=mismatch.Rows[0].SourceHash && !cat.Faulted,"observed difference does not condemn original");
        string shortFile=New(variants,"short.txt",content[..^1]);
        before=source.DataReads;
        var smaller=LocalReview.Preview(cat,first,shortFile).Verify();
        Require(smaller.Totals is {SizeMismatches:1,Compared:0,Pending:0} && smaller.Rows[0].LocalLength==content.Length-1 &&
            source.DataReads==before,"different length never hashes either side");
        var missing=LocalReview.Preview(cat,first,Path.Combine(variants,"missing")).Verify();
        Require(!missing.AllVisibleMatch && missing.Totals.Missing==1 && !missing.AllCompared,"missing file");
        var noTree=LocalReview.Preview(cat,cat.Root,Folder("absent-folders"));
        Require(noTree.Totals is {Missing:15,Pending:0} &&
            noTree.Rows.Where(r=>r.Source.Parent!=cat.Root).All(r=>r.Reason=="本地未找到对应的上级目录。"),
            "missing parent excludes all descendants without searches");
        var invalidTree=Folder("wrong-folders");
        New(invalidTree,folder.Name,[]);
        var asFile=LocalReview.Preview(cat,cat.Root,invalidTree);
        Require(asFile.Totals is {Blocked:5,Missing:10,Pending:0} &&
            asFile.Rows.All(r=>r.Status==(r.Relative.StartsWith(folder.Name)?LocalStatus.LocalUnavailable:LocalStatus.Missing)),
            "wrong directory type and its subtree are unavailable, not missing");
        var wrongType=LocalReview.Preview(cat,first,Folder("file-as-folder")).Verify();
        Require(wrongType.Totals.Blocked==1,"directory in place of file");
        var lower=New(variants,"case-sensitive.txt",content);
        var casing=LocalReview.Preview(cat,first,Path.Combine(variants,"CASE-SENSITIVE.TXT"));
        Require(casing.Totals.Blocked+casing.Totals.Missing==1 && casing.Eligible==0,"literal name required");
        Require(LocalHardLink(Path.Combine(variants,"second-link.txt"),lower,IntPtr.Zero),"build internal linked-file fixture");
        Require(LocalReview.Preview(cat,first,lower).Totals.Blocked==1,"hard link rejected");
        string off=New(variants,"offline.txt",content);
        File.SetAttributes(off,FileAttributes.Offline);
        Require(File.GetAttributes(off).HasFlag(FileAttributes.Offline) &&
            LocalReview.Preview(cat,first,off).Totals.Blocked==1,"unavailable offline data excluded");
        Require(source.DataReads==before,"no APFS file contents for ineligible rows");
        foreach(var invalid in new[]{@"\\invalid\share\x",@"\\.\PhysicalDrive0",@"C:\path:stream","relative.txt"})
            Reject<ArgumentException>(()=>LocalReview.Preview(cat,first,invalid),"invalid target");
        string redirect=Path.GetFullPath(Path.Combine(root,"junction-check","redirect"));
        if(Directory.Exists(redirect))
        {
            Require((File.GetAttributes(redirect)&FileAttributes.ReparsePoint)!=0,"test setup is reparse path");
            Reject<IOException>(()=>LocalReview.Preview(cat,cat.Root,redirect),"do not follow directory redirection");
            Reject<IOException>(()=>LocalReview.Preview(cat,first,Path.Combine(redirect,"any.txt")),"reject reparse parent");
        }
        Console.WriteLine("PASS  same length mismatch, shorter file, inaccessible, missing, offline and redirected targets");

        string evolving=New(variants,"evolving.txt",content);
        var stale=LocalReview.Preview(cat,first,evolving);
        File.SetLastWriteTimeUtc(evolving,DateTime.UtcNow.AddDays(-10));
        var changed=stale.Verify(true);
        Require(!changed.AllVisibleMatch && changed.Totals.Changed==1 && changed.Rows[0].LocalHash==null &&
            changed.Rows[0].SourceHash==null && source.DataReads==before,"changed after preview before hash");
        var stable=LocalReview.Preview(cat,first,evolving);
        using(var lockFile=new FileStream(evolving,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var locked=stable.Verify();
            Require(locked.Totals.ReadErrors==1 && !session.Failed && source.DataReads==before,"sharing violation, APFS remains healthy");
        }
        Require(stable.Verify().AllVisibleMatch,"retry with original preview after exclusive reader closes");
        using(var stop=new CancellationTokenSource())
        {
            var cancelled=plan.Verify(cancel:stop.Token,progress:new OnLocalProgress(_=>stop.Cancel()));
            Require(cancelled.State==ReviewState.Cancelled && cancelled.Totals.Pending==11 && !cancelled.AllVisibleMatch &&
                !session.Failed,"preserve unverified files on cancellation");
            Reject<OperationCanceledException>(()=>LocalReview.Preview(cat,first,chosen,cancel:stop.Token),"cancel preview");
        }
        using(var stop=new CancellationTokenSource())
        {
            int started=0;
            source.ReadTrace=(offset,n)=>{if(offset>=128*4096 && ++started==4)stop.Cancel();};
            LocalReview partial;
            try{partial=plan.Verify(repeat:true,cancel:stop.Token);}
            finally{source.ReadTrace=null;}
            Require(partial.State==ReviewState.Cancelled && partial.Totals is {Matches:>0,Pending:>0} &&
                partial.Totals.Matches+partial.Totals.Pending==11 && !partial.AllVisibleMatch && !session.Failed,
                "partial consent scope preserves prior completed and unverified rows on mid-read cancellation");
        }
        var prior=session.CompareVersions(16);
        var old=LocalReview.Preview(prior.ReferenceTree,prior.ReferenceTree.Find(first.Path)!,chosen);
        Reject<InvalidOperationException>(()=>old.Verify(),"historical content requires consent");
        Require(old.Verify(acknowledge:true).AllVisibleMatch && old.Limited,"historical content clearly limited");
        session.CheckSpace();
        Reject<InvalidOperationException>(()=>plan.Verify(),"changed allocation decision invalidates ordinary comparison");
        Console.WriteLine("PASS  target replacement guards, exclusive readers, cancellation, historical consent and stale preview");
        using var unstable=new BufferSource((byte[])image.Clone());
        var changing=Open(unstable);
        var review=LocalReview.Preview(changing,changing.Find(first.Path)!,chosen);
        int reads=0;
        unstable.ReadTrace=(at,n)=>{if(at==130*4096 && ++reads==2)unstable.ChangeByteForTest(130*4096);};
        var fail=review.Verify(true);
        Require(fail.State==ReviewState.Stopped && fail.Totals is {Unstable:1,Matches:0} && changing.Faulted &&
            fail.Rows[0].SourceHash!=fail.Rows[0].SourceRepeat,"unstable source triggers fail-closed behavior");
        using(var conflict=new BufferSource(File.ReadAllBytes(Path.Combine(root,"sample","CrossedIndex.apfs"))))
        using(var src=new Session(conflict,"fixture","fixture"))
        {
            var v=src.Inspect(src.Layout.Single(),16);
            var tree=src.Read(v.Selection.Volumes.Single());
            var entry=tree.Root.Descendants().Single(e=>e.ObjectId==41);
            var cloned=New(tmp,"conflict.bin",new byte[entry.Length]);
            var initial=LocalReview.Preview(tree,entry,cloned);
            Require(initial.Eligible==1,"older file is present before discovery");
            src.CompareVersions(20);
            int hits=0;
            conflict.ReadTrace=(at,n)=>{if(at>=29*4096 && at<30*4096)hits++;};
            Reject<InvalidOperationException>(()=>initial.Verify(acknowledge:true),"protection invalidates local plan");
            var gated=LocalReview.Preview(tree,entry,cloned).Verify(acknowledge:true);
            Require(gated.Totals.Blocked==1 && gated.Rows[0].Status==LocalStatus.SourceUnavailable &&
                gated.Rows[0].LocalHash==null && hits==0,"no local or APFS hash when newer index overlaps");
        }
        using(var real=new ImageSource(Path.Combine(root,"fixtures","case_sensitive.img")))
        {
            var tree=Open(real);
            var mirror=Folder("case-and-forks");
            int expected=0;
            foreach(var item in tree.Root.Descendants())
            {
                var path=Path.Combine(mirror,item.Path.TrimStart('\\'));
                if(item.IsFolder)Directory.CreateDirectory(path);
                else if(item.Readable)
                {
                    New(Path.GetDirectoryName(path)!,item.Name,Contents(tree,item.Path));
                    expected++;
                }
            }
            var test=LocalReview.Preview(tree,tree.Root,mirror).Verify(true,true);
            Require(test.Totals.Matches==expected && test.Totals.WithResource>0 && test.Totals.Blocked>0 &&
                test.Totals.Missing==0 && !test.AllCompared &&
                test.Rows.Where(r=>r.Source.Readable).All(r=>r.LocalHash==tree.ComputeHash(r.Source)),
                "published case-sensitive APFS, resource forks and hardlinked files, link targets not followed");
        }
        Console.WriteLine("PASS  unavailable parent, protected extent, case-sensitive APFS, resource fork disclosure");
        LocalSaveChecks(tmp,image,root);
        using(var big=new ImageSource(Path.Combine(root,"sample","Crowded.apfs")))
        {
            var large=Open(big);
            string absent=Folder("empty");
            long initial=GC.GetAllocatedBytesForCurrentThread();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var wide=LocalReview.Preview(large,large.Root,absent);
            watch.Stop();
            long allocated=GC.GetAllocatedBytesForCurrentThread()-initial;
            Require(wide.Totals is {Count:100_000,Missing:100_000,Attention:100_000} && wide.Eligible==0 &&
                !wide.AllVisibleMatch && !Directory.EnumerateFileSystemEntries(absent).Any(),
                "large missing set retains every expected name without creating local files");
            Console.WriteLine($"PASS  100,000 metadata-only misses {watch.ElapsedMilliseconds:N0} ms, {allocated:N0} bytes allocated");
        }
        Console.WriteLine($"PASS  APFS changes stop local verification, {count} checks");
    }
}
