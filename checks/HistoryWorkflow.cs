using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using Apfs.Export;
namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task HistoryWorkflow()
    {
        var reader=w.Reader!;
        var catalog=reader.Catalog!;
        const string name="欢迎使用.txt",receipt="核对记录.jsonl";
        var selection=reader.Plan([catalog.Find(name)!]);
        string dest=Directory.CreateDirectory(Path.Combine(Root,"batch-ui",Guid.NewGuid().ToString("N"))).FullName;
        var one=VerifiedCopy.Run(selection,dest);
        string New(string key)
        {
            string f=Path.Combine(dest,key);
            Directory.CreateDirectory(Path.Combine(f,"文件"));
            return f;
        }
        string missing=New("missing");
        File.Copy(one.Manifest,Path.Combine(missing,receipt),false);
        var compare=w.CompareBatches(selection,[new(missing,one.ManifestSha256)]);
        await Dialog("核对并补拷");
        Action("开始核对");
        await Dialog("补拷范围",30000);
        Action("选择补拷位置");
        var left=await compare;
        Need(left is {Files:1,Comparison.Warnings:1,Comparison.ArchiveIssues:1},"absent previous file counted once");
        var saving=w.ExecuteCopy(left!,dest);
        await Dialog("已补拷，仍有历史差异",30000);
        await Snap("batch-history-copy");
        Action("关闭");
        var patch=await saving;
        Need(patch.PreviousDifferences==0 && patch.Complete,"archive issue independent from observed digest difference");

        async Task Check(string folder,string title,string message,string screen,CopyPlan? covered=null)
        {
            var audit=w.ReviewBatch(folder);
            await Dialog("复核副本");
            Action("开始复核");
            await Dialog(title,30000);
            Need(Rendered<TextBlock>(w.ModalContent).Any(b=>b.Text.Contains(message)),"separate history explanation "+message);
            await Snap(screen);
            await Smallest(screen,w.ModalButtons,w.DialogViewport);
            Action("关闭");
            await audit;
            var noCopy=w.CompareBatches(covered??selection,[new(folder)]);
            await Dialog("核对并补拷");
            Action("开始核对");
            await Dialog("本次相符，旧记录需复查",30000);
            Action("关闭");
            Need(await noCopy==null,"no duplicate copy for history-only warning");
        }
        await Check(patch.Folder,"本批复核通过，仍有历史差异","有 1 条异常","batch-history-audit");

        var lines=File.ReadAllLines(patch.Manifest).Select(x=>JsonNode.Parse(x)!.AsObject()).ToArray();
        Need(lines[0]["format"]!.GetValue<int>()==7 && lines[0].Remove("priorWarnings") &&
            lines[^1].Remove("PriorWarnings"),"single-batch count present at both ends");
        lines[0]["format"]=4;
        string legacy=New("legacy");
        File.Copy(Path.Combine(one.Folder,"文件",name),Path.Combine(legacy,"文件",name),false);
        using(var f=new FileStream(Path.Combine(legacy,receipt),FileMode.CreateNew,FileAccess.Write))
        using(var writer=new StreamWriter(f){NewLine="\n"})
            foreach(var line in lines)writer.WriteLine(line.ToJsonString());
        await Check(legacy,"本批相符，旧异常数未知","没有保存补拷前的异常数","batch-history-unknown");
        var travel=catalog.Find("旅行手记")!;
        var both=reader.Plan([catalog.Find(name)!,travel]);
        var inherited=Supplement.Review(both,legacy);
        var create=w.ExecuteCopy(inherited,dest);
        await Dialog("本批已核对，旧记录需复查",30000);
        Action("关闭");
        var third=await create;
        Need(third is {Complete:true,VerifiedFiles:3,Comparison.HistoryNeedsReview:true,Comparison.Warnings:0},
            "v8 preserves the unknown earlier state but no new warning");
        await Check(third.Folder,"本批相符，早期记录需复查","更早的补拷记录","batch-history-inherited",reader.Plan([travel]));
        var all=reader.Plan([catalog.Root]);
        var more=Supplement.ReviewMany(all,[new(third.Folder,third.ManifestSha256),new(one.Folder,one.ManifestSha256)]);
        create=w.ExecuteCopy(more,dest);
        await Dialog("本批已核对，旧记录需复查",30000);
        Action("关闭");
        var fourth=await create;
        Need(fourth is {Complete:true,VerifiedFiles:7,Comparison.HistoryNeedsReview:true,Comparison.Warnings:0},
            "v9 carries forward the inherited flag without summing the same warning");
        await Check(fourth.Folder,"本批相符，早期记录需复查","更早的补拷记录","batch-history-multiple",
            reader.Plan([catalog.Find("项目资料")!]));
        Console.WriteLine("PASS  WPF v4 unknown -> v8 -> v9 audit, comparison and visible inherited history");
        Need(File.Exists(one.Manifest) && File.Exists(patch.Manifest) &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(missing,"文件")).Any(),"no overwrite of previous batches");
        Console.WriteLine("PASS  WPF known single warning and legacy unknown, current content verified with both histories visible");
    }
}
