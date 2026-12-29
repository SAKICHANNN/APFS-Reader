using System.Windows;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    void AddBatchHistory(List<UIElement> fields,Comparison c)
    {
        foreach(var batch in c.Batches.Where(b=>b.HistoryNeedsReview))
        {
            string counts=batch.PriorWarningsUnknown?"没有保存补拷前的异常数。":
                batch.PriorWarnings>0?$"曾发现 {batch.PriorWarnings:N0} 条异常或差异。":"";
            if(batch.InheritedHistoryNeedsReview)counts+="更早的批次仍有待核实的提示。";
            if(batch.PreviousDifferences>0)counts+=$"当时有 {batch.PreviousDifferences:N0} 项另存内容与各自留存的一个旧摘要不符。";
            if(batch.PriorIdentityWarnings>0)counts+=$"当时有 {batch.PriorIdentityWarnings:N0} 条名称或归属提示。";
            fields.Add(Body($"第 {batch.Number} 批的历史记录  ·  "+counts));
        }
    }

    internal Task<CopyPlan?> CompareBatch(CopyPlan selection,string folder)
        =>CompareBatches(selection,[Previous(folder)]);

    internal async Task<CopyPlan?> CompareBatches(CopyPlan selection,IReadOnlyList<PreviousBatch> start,
        Func<string,string[]>? pickMore=null)
    {
        var examples=new List<ComparisonIssue>();
        CopyPlan remaining;
        PreviousBatch[]? batches;
        while(true)
        {
            batches=await ChooseBatches(selection,start,pickMore??AddBatchFolders);
            if(batches==null)return null;
            examples.Clear();
            try
            {
                remaining=await Work("正在核对旧批次","核对卷标识、版本和所选内容。",
                    (ct,p)=>Task.Run(()=>Supplement.ReviewMany(selection,batches,p,ct,
                        issue=>{if(examples.Count<15)examples.Add(issue);}),ct));
                break;
            }
            catch(Exception ex)when(!closed && !selection.Catalog.Faulted &&
                ex is System.IO.InvalidDataException or System.IO.IOException or ArgumentException or UnauthorizedAccessException)
            {
                string? choice=await Ask("旧批次未能核对","\uE7BA",[Body(Display.Error(ex)),
                    Body("未创建新副本。可以返回列表，核实文件夹和原来保存的摘要。")],
                    [("cancel","关闭"),("back","返回列表")],true);
                if(choice!="back")return null;
                start=batches;
            }
        }
        var c=remaining.Comparison!;
        bool canCopy=remaining.Files>0 || remaining.Folders>0 || remaining.ExtraCount>0;
        static string Contents(int files,int extra,int folders,long bytes)
            =>$"{files:N0} 个文件"+(extra>0?$"  ·  {extra:N0} 项附加数据":"")+
                (folders>0?$"  ·  {folders:N0} 个文件夹":"")+$"  ·  {Display.Size(bytes)}";
        var summary=new List<(string,string)>();
        if(canCopy)summary.Add(("需补拷",Contents(remaining.Files,remaining.ExtraCount,remaining.Folders,remaining.Bytes)));
        summary.Add(("已经核对一致",Contents(c.MatchedFiles,c.MatchedAttributes,c.MatchedFolders,c.MatchedBytes)));
        if(c.Unavailable!=0)summary.Add(("不可直接读取",$"{c.Unavailable:N0} 项"));
        if(c.WithoutRecord!=0)summary.Add(("没有匹配记录",$"{c.WithoutRecord:N0} 项，含文件夹"));
        summary.Add(("旧副本核对",$"{c.ArchiveIssues:N0} 条读取异常  ·  {c.SourceDifferences:N0} 条内容差异"));
        var fields=new List<UIElement>{Facts(summary.ToArray())};
        if(c.CheckNames)fields.Add(Body($"当前选择中有 {c.IdentityWarnings:N0} 项带名称或归属提示，旧批次全部记录中有 {c.PriorIdentityWarnings:N0} 项。内容一致仍需核对路径。"));
        if(canCopy)fields.Add(Body("未匹配的内容将另存到新批次。旧批次保持原样，请保留全部批次。"));
        fields.Add(Body(c.Pinned?"已核对全部旧记录的摘要。":"有旧记录未提供独立摘要。核对范围仅限当前选择。"));
        if(!c.PreviousCompleted)fields.Add(Body("有旧批次未完整通过。只沿用经过此次重新核对的项目。"));
        if(c.UnusedDuplicates!=0)
            fields.Add(Body($"另有 {c.UnusedDuplicates:N0} 条重复记录未复核副本，其中 {c.ConflictingRecords-c.LengthConflicts:N0} 条摘要与本次读取不同。"));
        if(c.LengthConflicts>0)
            fields.Add(Body($"另有 {c.LengthConflicts:N0} 条记录与本次所选项目的长度不符。这些记录对应的旧副本未计入已核对。"));
        AddBatchHistory(fields,c);
        if(c.SourceDifferences>0)fields.Add(Body("当前来源与旧副本存在差异。请保留所有版本，核对原件后再判断。"));
        if(batches.Length>1)
        {
            fields.Add(Caption("各批次采用情况"));
            foreach(var b in c.Batches)
            {
                int problems=b.ArchiveIssues+b.SourceDifferences+b.ConflictingRecords;
                fields.Add(Facts(($"第 {b.Number} 批",batches[b.Number-1].Folder),
                    ("本次采用",$"{b.Files:N0} 个文件  ·  {b.Attributes:N0} 项附加数据  ·  {b.Folders:N0} 个文件夹  ·  {Display.Size(b.Bytes)}"),
                    ("记录与异常",(b.Pinned?"已核对摘要":"未提供摘要")+(b.Completed?"":"  ·  原任务未完成")+$"  ·  {problems:N0} 条异常或差异")));
            }
        }
        if(examples.Count>0)
        {
            fields.Add(Caption("差异示例"));
            foreach(var item in examples)fields.Add(Facts(($"第 {item.Batch} 批",item.Path),("原因",item.Reason)));
        }
        bool warning=c.Warnings+c.Unavailable>0;
        string title=remaining.Empty?warning?"已有匹配副本，仍有差异":"所选项目与旧副本一致":canCopy?"补拷范围":"剩余项目不可读取";
        if(c.CheckNames && remaining.Empty && !warning)title="内容相符，请复查名称与归属";
        if(c.HistoryNeedsReview && remaining.Empty && !warning && !c.CheckNames)title="本次相符，旧记录需复查";
        warning|=c.CheckNames || c.HistoryNeedsReview;
        string? answer=await Ask(title,warning?"\uE7BA":"\uE73E",fields,
            canCopy?[("close","仅核对"),("copy","选择补拷位置")]:[("close","关闭")],warning);
        return answer=="copy"?remaining:null;
    }
}
