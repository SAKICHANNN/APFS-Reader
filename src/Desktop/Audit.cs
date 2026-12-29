using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    CopyResult? lastCopy;
    async void ChooseAudit(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen)return;
        await Protect(async ()=>
        {
            var mode=await Ask("选择复核方式","\uE9D5",[
                Body("不用连接源盘。请使用「校验复制」保存的批次和核对记录。"),
                Caption("复核单批"),
                Body("选一份「核对记录.jsonl」，检查这批文件、附加数据和文件夹。独立核对批次也可使用。"),
                Caption("多批复核"),
                Body("选择同一个卷版本的多个批次，查看有哪些副本可以互相补足。先预检记录，再决定是否读文件。")],
                [("cancel","取消"),("many","多批复核…"),("one","复核单批…")]);
            if(mode=="one" && PickBatch() is string folder)await ReviewBatch(folder);
            if(mode=="many")
            {
                var pick=new OpenFolderDialog{Title="选择含「核对记录.jsonl」的批次文件夹，可多选",
                    Multiselect=true,DereferenceLinks=false,AddToRecent=false};
                if(pick.ShowDialog(this)==true)
                    await ReviewBatches(pick.FolderNames.Select(Previous).ToArray());
            }
        });
    }
    string? PickBatch()
    {
        var picker=new OpenFileDialog{Title="选择校验复制创建的核对记录",Multiselect=false,AddToRecent=false,
            Filter="核对记录|核对记录.jsonl",CheckFileExists=true,DereferenceLinks=false};
        if(picker.ShowDialog(this)!=true)return null;
        if(!string.Equals(Path.GetFileName(picker.FileName),"核对记录.jsonl",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择原批次中的「核对记录.jsonl」。");
        return Path.GetDirectoryName(picker.FileName)!;
    }
    internal async Task ReviewBatch(string folder)
    {
        var known=string.Equals(folder,lastCopy?.Folder,StringComparison.OrdinalIgnoreCase);
        var box=DigestInput("核对记录 SHA-256，可选",known?lastCopy!.ManifestSha256:"",out var input);
        var answer=await Ask("复核副本","\uE9D5",
            [Body("逐个读取这批已导出的文件和附加数据，检查大小与 SHA-256。无需连接源盘。"),
             Facts(("批次目录",folder)),Caption("核对记录的 SHA-256（可选）"),box,
             Body(known?"已填入本次运行中保存的摘要。":"如果另存过记录摘要，请粘贴在此。留空时仅将副本与目前的记录进行比较。")],
            [("cancel","取消"),("check","开始复核")]);
        if(answer!="check")return;
        string digest=input.Text.Trim();
        var result=await Work("复核副本","正在检查记录的格式、路径与统计。",
            (ct,p)=>Task.Run(()=>ArchiveAudit.Run(folder,digest==""?null:digest,p,ct),ct));
        var fields=new List<UIElement>{
            Facts(("原复制任务",result.OriginalComplete?"已完成":result.HasEnd?"仅完成一部分":"缺少完整结束记录"),
                ("核对记录",result.Pinned?"原摘要已匹配":"未提供原摘要"),
                ("已复核文件",$"{result.VerifiedFiles:N0} 个一致"),
                ("附加数据",$"{result.VerifiedAttributes:N0} 项一致"),
                ("文件夹",$"{result.VerifiedFolders:N0} 个存在"),
                ("检查相符",Display.Size(result.VerifiedBytes)),("复核异常",$"{result.Problems:N0} 项")),
            Body("只检查记录中已导出的内容和文件夹。无法据此确认源盘最初是否完好，也不检查后续添加的文件。")};
        if(result.IndependentManifest!=null)
        {
            fields.Add(Body("这是独立核对批次。只确认另存的文件内容，没有还原原路径或附加数据。"));
            fields.Add(Caption("独立核对时使用的清单 SHA-256"));
            fields.Add(ValueBox(result.IndependentManifest));
        }
        if(result.PreviousReceipts.Count>0)
        {
            fields.Add(Body($"这是补拷批次，之前用过 {result.PreviousReceipts.Count} 批记录。此次只复核本批，请保留全部批次。"));
            if(result.InheritedHistoryNeedsReview)fields.Add(Body("更早的补拷记录仍有待核实的提示。请保留各批记录，分别复查。这里没有将旧提示计入本批异常。"));
            if(result.PriorWarningsUnknown)
                fields.Add(Body("旧版单批记录没有保存补拷前的异常数。这里仅复核了当前批次，无法确定此前有多少异常。"));
            if(result.PriorWarnings>0)fields.Add(Body($"当时比对旧批次有 {result.PriorWarnings:N0} 条异常或差异，请分别复核旧批次。"));
            int n=0;
            foreach(string hash in result.PreviousReceipts)
            {
                fields.Add(Caption($"第 {++n} 批旧记录的 SHA-256"));
                fields.Add(ValueBox(hash));
            }
            if(result.PreviousDifferences>0)fields.Add(Body($"补拷时有 {result.PreviousDifferences:N0} 项与各自留存的一个旧摘要不符。每项至多保留一个旧摘要。"));
        }
        if(!result.OriginalComplete)
            fields.Add(Body($"原计划 {result.Planned:N0} 项，其中 {result.Recorded:N0} 项有已通过的文件或附加数据记录。此批次不完整。"));
        if(result.IdentityWarnings>0)fields.Add(Body($"本批核对记录中有 {result.IdentityWarnings:N0} 项名称或归属提示。字节相符无法消除这些疑问。"));
        if(result.PriorIdentityWarnings>0)fields.Add(Body($"参与补拷的旧批次记录中有 {result.PriorIdentityWarnings:N0} 项名称或归属提示。"));
        if(result.Partial || result.Historical)fields.Add(Body("复制时的来源是历史目录或受限的索引。"));
        if(result.Problems>0)
        {
            fields.Add(Caption(result.Problems>100?"前 100 项异常（完整列表可用命令行 audit 查看）":"异常明细"));
            foreach(var issue in result.Issues)
                fields.Add(Facts(("路径",issue.Path),("原因",issue.Reason)));
        }
        fields.Add(Caption("当前核对记录的 SHA-256"));
        fields.Add(ValueBox(result.ManifestSha256));
        fields.Add(Caption("批次目录"));
        fields.Add(ValueBox(result.Folder));
        bool warning=!result.Complete || result.Partial || result.Historical || result.PreviousDifferences>0 || result.PriorWarnings>0 || result.PriorWarningsUnknown || result.InheritedHistoryNeedsReview ||
            result.IdentityWarnings+result.PriorIdentityWarnings>0;
        string title=result.Problems>0?"有副本缺失、变化或无法读取":!result.Complete?"原批次未完成":"副本与记录一致";
        if(result.Complete && result.PreviousReceipts.Count>0)
            title=result.PriorWarningsUnknown?"本批相符，旧异常数未知":
                result.PreviousDifferences>0 || result.PriorWarnings>0?"本批复核通过，仍有历史差异":
                result.InheritedHistoryNeedsReview?"本批相符，早期记录需复查":"补拷副本与本批记录一致";
        if(result.Complete && result.IndependentManifest!=null)title="独立副本与记录一致";
        if(result.Complete && result.IdentityWarnings+result.PriorIdentityWarnings>0 && result.PreviousDifferences==0 && result.PriorWarnings==0)
            title="内容相符，请复查名称与归属";
        var choice=await Ask(title,warning?"\uE7BA":"\uE73E",fields,
            [("close","关闭"),("folder","打开目标文件夹")],warning);
        if(choice=="folder")OpenFolder(result.Folder);
    }
}
