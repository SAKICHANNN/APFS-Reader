using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void LocalSaveChecks(string workspace,byte[] image,string root)
    {
        var output=Directory.CreateDirectory(Path.Combine(workspace,"independent")).FullName;
        var mirror=Directory.CreateDirectory(Path.Combine(workspace,"ordinary")).FullName;
        using var bytes=new BufferSource((byte[])image.Clone());
        using var s=new Session(bytes,"fixture","fixture");
        var current=s.Inspect(s.Layout.Single());
        var cat=s.Read(current.Selection.Volumes.Single());
        foreach(var item in cat.Root.Descendants())
        {
            string path=Path.Combine(mirror,item.Path.TrimStart('\\'));
            if(item.IsFolder){Directory.CreateDirectory(path);continue;}
            if(item.Name=="采访提纲.md")continue;
            byte[] data=Contents(cat,item.Path);
            if(item.Name=="行程表.csv")data=data[..^1];
            if(item.Name=="欢迎使用.txt")data[0]^=1;
            using var stream=new FileStream(path,FileMode.CreateNew);
            stream.Write(data);
        }
        string[] Originals(string dir)=>Directory.GetFiles(dir,"*",SearchOption.AllDirectories).Order()
            .Select(path=>Path.GetRelativePath(dir,path)+Digest(path)).ToArray();
        var original=Originals(mirror);
        var initial=LocalReview.Preview(cat,cat.Root,mirror);
        Require(initial.MayCopy && initial.Choices.Count(LocalSelection.All).Files==2 &&
            initial.Totals.Pending==9,"preflight only offers observable missing and different length files");
        Reject<InvalidOperationException>(()=>initial.PlanCopy(LocalSelection.Content),"no implicit pending files");
        Reject<ArgumentOutOfRangeException>(()=>initial.PlanCopy((LocalSelection)8),"invalid scope");
        Reject<InvalidOperationException>(()=>initial.PlanCopy(LocalSelection.None),"no implicit all");
        var all=initial.Verify(true);
        var picked=all.PlanCopy(LocalSelection.All);
        Require(picked.Files==3 && picked.Unavailable==0 && picked.Folders==0 &&
            picked.Bytes==all.Choices.Count(LocalSelection.All).Bytes &&
            picked.Items.All(e=>e.Name is "采访提纲.md" or "行程表.csv" or "欢迎使用.txt"),
            "exact three selected, no expansion or matches");
        Require(all.PlanCopy(LocalSelection.Differences).Files==2 &&
            all.PlanCopy(LocalSelection.Content).Items.Single().Name=="欢迎使用.txt" &&
            all.PlanCopy(LocalSelection.Length).Items.Single().Name=="行程表.csv" &&
            all.PlanCopy(LocalSelection.Missing).Items.Single().Name=="采访提纲.md","independent scopes");
        Reject<IOException>(()=>VerifiedCopy.Run(picked,mirror),"cannot write into ordinary backup");
        Reject<IOException>(()=>VerifiedCopy.Run(picked,Path.Combine(mirror,"旅行手记")),"or into any subfolder");
        Reject<InvalidOperationException>(()=>Supplement.Review(picked,mirror),"no inherited skip rules");
        Require(Originals(mirror).SequenceEqual(original),"no writes upon refusal");

        var saved=VerifiedCopy.Run(picked,output);
        Require(saved.Complete && saved.VerifiedFiles==3 && saved.VerifiedBytes==picked.Bytes &&
            ArchiveAudit.Run(saved.Folder,saved.ManifestSha256).Complete,"independent verifiable difference batch");
        CheckReceiptBudget(picked,saved);
        var records=File.ReadLines(saved.Manifest).Select(line=>JsonDocument.Parse(line).RootElement).ToArray();
        Require(records[0].GetProperty("selectedFromLocalReview").GetString()=="All" &&
            records[1..^1].Select(r=>r.GetProperty("localObservation").GetString()).Order()
                .SequenceEqual(new[]{"LengthMismatch","Mismatch","Missing"}),"selection provenance retained");
        foreach(var item in picked.Items)
            Require(File.ReadAllBytes(Path.Combine(saved.Folder,"文件",item.Path.TrimStart('\\')))
                .SequenceEqual(Contents(cat,item.Path)),"only live APFS bytes in independent batch");
        Require(Originals(mirror).SequenceEqual(original) &&
            Directory.EnumerateFiles(saved.Folder,"*",SearchOption.AllDirectories).Count()==4,
            "neither side updated, no extra payloads");
        using(var stop=new CancellationTokenSource())
        {
            Require(picked.Items[1].Name=="欢迎使用.txt","second file has a known non-inline block");
            bytes.ReadTrace=(offset,n)=>{if(offset==130*4096)stop.Cancel();};
            CopyResult partial;
            try{partial=VerifiedCopy.Run(picked,output,cancel:stop.Token);}
            finally{bytes.ReadTrace=null;}
            Require(partial.Cancelled && !partial.Complete && partial.VerifiedFiles==1 &&
                !ArchiveAudit.Run(partial.Folder,partial.ManifestSha256).Complete &&
                Directory.GetFiles(Path.Combine(partial.Folder,"文件"),"*",SearchOption.AllDirectories).Length==1 &&
                Originals(mirror).SequenceEqual(original),"cancel after first item keeps a distinct partial batch");
        }

        // Rename only the generated fixture between preview and output selection.
        string moved=Path.GetFullPath(Path.Combine(workspace,"renamed-ordinary"));
        string own=Path.GetFullPath(workspace);
        Require(Path.GetDirectoryName(mirror)==own && Path.GetDirectoryName(moved)==own &&
            !Directory.Exists(moved) && !File.Exists(moved) && !File.GetAttributes(mirror).HasFlag(FileAttributes.ReparsePoint),
            "fresh test fixture bounds");
        Directory.Move(mirror,moved);
        Reject<IOException>(()=>VerifiedCopy.Run(picked,Path.Combine(moved,"旅行手记")),"renamed backup excluded by directory identity");
        Reject<IOException>(()=>all.Save(moved),"report also excludes renamed backup");
        Require(Originals(moved).SequenceEqual(original),"renamed backup remains untouched");
        string placeholder=Directory.CreateDirectory(mirror).FullName;
        var rechecked=initial.Verify();
        Require(rechecked.State==ReviewState.Stopped && !rechecked.MayCopy &&
            !Directory.EnumerateFileSystemEntries(placeholder).Any(),"root substitution rejected");
        var empty=LocalReview.Preview(cat,cat.Root,placeholder);
        var exact=empty.PlanCopy(LocalSelection.Missing);
        Require(empty.Totals.Missing==15 && exact.Files==11 && exact.Items.All(e=>!e.IsFolder),"never expand a missing directory");
        var history=s.CompareVersions(16).ReferenceTree;
        var old=LocalReview.Preview(history,history.Root,placeholder).PlanCopy(LocalSelection.Missing);
        Require(history.Historical && old.Files==5,"historical observations have distinct fixed coverage");
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(old,output),"historical content requires confirmation");
        s.CheckSpace();
        Reject<InvalidOperationException>(()=>VerifiedCopy.Run(exact,output),"allocation policy changed after preparation");
        var ordered=LocalReview.Preview(cat,cat.Find("欢迎使用.txt")!,Path.Combine(moved,"欢迎使用.txt")).Verify(true);
        var stale=ordered.PlanCopy(LocalSelection.Content);
        bytes.ChangeByteForTest(130*4096);
        var rejected=VerifiedCopy.Run(stale,output);
        Require(!rejected.Complete && rejected.Failed==1 && rejected.Verified==0 && cat.Faulted &&
            !Directory.EnumerateFiles(Path.Combine(rejected.Folder,"文件"),"*",SearchOption.AllDirectories).Any() &&
            Originals(moved).SequenceEqual(original),"prior APFS observation pins source bytes until publication");
        Console.WriteLine("PASS  standalone APFS subsets, preflight, exact scopes, audit, cancellation, changed source and renamed roots");

        using var physical=new ImageSource(Path.Combine(root,"fixtures","case_sensitive.img"));
        var tree=Open(physical);
        var missing=LocalReview.Preview(tree,tree.Root,placeholder);
        var plan=missing.PlanCopy(LocalSelection.Missing,true);
        Require(plan.Files==tree.Stats.ReadableFiles && plan.ResourceForks>0 && plan.ExtraCount>plan.ResourceForks &&
            plan.Items.All(item=>item.Kind==EntryKind.File && item.Readable),"no linked targets, explicit extras, included resources");
        Require(!tree.NeedsAttention && missing.Totals.Blocked>0,"ordinary links do not imply an incomplete catalog");
        var recovered=VerifiedCopy.Run(plan,output);
        Require(recovered.Complete && recovered.VerifiedAttributes==plan.ExtraCount &&
            ArchiveAudit.Run(recovered.Folder,recovered.ManifestSha256).Complete,"resource streams saved separately and audited");
    }
}
