using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class CopyObserver(Action<CopyProgress> act):IProgress<CopyProgress>
    {
        public void Report(CopyProgress value)=>act(value);
    }

    static void ReuseObservationCases(string root,CopyPlan plan)
    {
        var item=plan.Catalog.Find("欢迎使用.txt")!;
        var part=new CopyPlan(plan.Catalog,[item]);
        CopyResult Save()=>VerifiedCopy.Run(part,root);
        string Body(CopyResult r)=>Path.Combine(r.Folder,"文件",item.Name);
        static void Edit(string path)
        {
            var time=File.GetLastWriteTimeUtc(path);
            var bytes=File.ReadAllBytes(path);
            bytes[^1]^=4;
            File.WriteAllBytes(path,bytes);
            File.SetLastWriteTimeUtc(path,time);
        }
        var a=Save();
        var b=Save();
        var before=Supplement.ReviewMany(plan,[Batch(a),Batch(b)]);
        Require(before.Previous!.Inputs[0].Used.Count==1 && before.Previous.Inputs[1].Used.Count==0,"only adopted observations retained");
        using(var dir=OutputDirectory.ForAudit(a.Folder,default))
        {
            long read=0;
            Require(before.Previous.Inputs[0].Used[0].Check(dir,new byte[11],n=>read=n,default,true) &&
                read==item.Length && read>0,"coarse filesystem fallback reads the entire file");
        }
        Edit(Body(a));
        var previous=Directory.GetDirectories(root).ToHashSet();
        Reject<IOException>(()=>VerifiedCopy.Run(before,root),"changed adopted bytes despite identical length and mtime");
        Require(previous.SetEquals(Directory.GetDirectories(root)),"preflight change creates nothing");
        var c=Save();
        var late=Supplement.ReviewMany(plan,[Batch(b),Batch(c)]);
        bool changed=false;
        var changedMidRun=VerifiedCopy.Run(late,root,new CopyObserver(p=>
        {
            if(changed || p.Phase!="正在复制")return;
            Edit(Body(b));changed=true;
        }));
        Require(changed && changedMidRun is {Complete:false,Stable:false,VerifiedFiles:10,Error:not null} &&
            ArchiveAudit.Run(changedMidRun.Folder,changedMidRun.ManifestSha256) is
                {OriginalComplete:false,HasEnd:true,Matches:true,Complete:false},
            "mid-copy edit does not invalidate new bytes or claim complete coverage");
        var extra=Save();
        var duplicates=Supplement.ReviewMany(plan,[Batch(c),Batch(extra)]);
        Edit(Body(extra));
        Require(VerifiedCopy.Run(duplicates,root) is {Complete:true,VerifiedFiles:10},
            "unread duplicates never count as adopted evidence");
        var named=Save();
        var gap=Supplement.Review(plan,named.Folder);
        var path=Body(named);
        File.Move(path,path+".renamed",false);
        Reject<IOException>(()=>VerifiedCopy.Run(gap,root),"removed path with unchanged journal");
        var final=Save();
        var after=Supplement.Review(plan,final.Folder);
        using var stop=new CancellationTokenSource();
        var abort=VerifiedCopy.Run(after,root,new CopyObserver(p=>
        {
            if(p.Phase.StartsWith("收尾复查",StringComparison.Ordinal))stop.Cancel();
        }),stop.Token);
        Require(abort is {Cancelled:true,VerifiedFiles:10,Complete:false} &&
            ArchiveAudit.Run(abort.Folder) is {OriginalComplete:false,Matches:true},
            "cancelling at final review is not completion");
        Console.WriteLine("PASS  recheck adopted paths before and after copy, retained mtime, interruption, unused overlap and full rehash fallback");
    }
}
