using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Export;
namespace Apfs.Desktop;

public partial class MainWindow
{
    // Keep untrusted labels separate from status text. A literal "\u202E" must
    // remain distinguishable from an escaped directional override.
    StackPanel EvidenceField(string label,string raw)
    {
        const int limit=32768;
        bool shortened=raw.Length>limit;
        string text=shortened?raw[..(char.IsHighSurrogate(raw[limit-1])?limit-1:limit)]:raw;
        if(DirectoryIndex.Label(text)!=text)
        {
            text=DirectoryIndex.Label(text.Replace(@"\",@"\\"));
            label+=@"（已转义，\\ 表示一个反斜杠）";
        }
        if(text.Length>limit)
        {
            shortened=true;
            text=text[..(char.IsHighSurrogate(text[limit-1])?limit-1:limit)];
        }
        if(shortened)label+=$"（仅显示开头，原文 {raw.Length:N0} 个 UTF-16 单元）";
        var title=Caption(label);
        title.TextWrapping=TextWrapping.Wrap;
        var box=ValueBox(text);
        box.MaxHeight=92;
        box.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
        AutomationProperties.SetName(box,label);
        return new StackPanel{Children={title,box}};
    }

    Expander EvidenceSection(string label,bool open,Func<UIElement> details)
    {
        var header=Caption(label);
        header.TextWrapping=TextWrapping.Wrap;
        var section=new Expander{Header=header,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetName(section,label);
        section.Expanded+=(_,_)=>section.Content??=details();
        section.IsExpanded=open;
        return section;
    }

    static string EvidenceOutcome(CoverageCandidate c)=>c.Check switch
    {
        CoverageCheck.NotEligible=>"原记录未通过，未检查",
        CoverageCheck.Pending=>c.First==null?"初检未完成":"已有初读摘要，初检未完成",
        CoverageCheck.Match when !c.Rechecked=>"初检相符，尚未完成终检",
        CoverageCheck.Match=>c.Record=="folder"?"目录已确认":"摘要相符，终检通过",
        CoverageCheck.Missing=>"副本缺失",
        CoverageCheck.Unavailable=>"无法完成核对",
        CoverageCheck.Different=>"大小或摘要不同",
        CoverageCheck.Changed=>"副本在核对时变化或缺失",
        CoverageCheck.NotRead=>"已有初检相符副本，此候选未读",
        CoverageCheck.Conflict=>"记录冲突，未检查",
        _=>throw new InvalidOperationException()
    };

    static string EvidenceFolder(PreviousBatch[] inputs,int number)
        =>number>0 && number<=inputs.Length?inputs[number-1].Folder:"未提供对应批次位置";

    UIElement EvidenceCandidate(CoverageCandidate c,bool chosen,PreviousBatch[] inputs)
    {
        bool folder=c.Record=="folder";
        string record=c.Record switch
        {
            "folder"=>"列出目录","verified"=>"已记通过","failed"=>"失败","skipped"=>"跳过",
            "interrupted"=>"中断",_=>"未知"
        };
        string final=c.Rechecked?folder?"目录身份已确认":c.Rehashed?"已完整重读并确认摘要":"已复查文件身份、大小和时间":
            c.Check==CoverageCheck.Match?"未完成，不能计入覆盖":"无终检通过结果";
        var panel=new StackPanel();
        var fields=panel.Children;
        fields.Add(Facts(("原复制记录",record),("本轮核对",EvidenceOutcome(c)),("终检",final),
            ("采用情况",chosen?"本项采用此副本":"未采用")));
        if(c.Reason!=null)fields.Add(Body(c.Reason));
        if(c.IdentityNotice!=null)fields.Add(EvidenceField("原记录的名称与归属提醒",c.IdentityNotice));
        fields.Add(EvidenceField("批次文件夹",EvidenceFolder(inputs,c.Batch)));
        fields.Add(EvidenceField("批次内相对路径",c.Path));
        fields.Add(EvidenceField("卷内原路径",c.Source));
        if(c.Attribute!=null)fields.Add(EvidenceField("属性名",c.Attribute));
        fields.Add(Facts(("对象编号",c.ObjectId==0?"未记录":c.ObjectId.ToString()),
            ("项目类型",folder?"目录":c.Attribute==null?"文件正文":"附加数据")));
        if(!folder)
        {
            fields.Add(Caption("正文或附加数据的 SHA-256"));
            fields.Add(Facts(("记录大小",c.Size is long n?$"{n:N0} 字节":"未记录"),
                ("记录摘要",c.Digest??"无通过摘要"),("初读摘要",c.First??"未取得"),
                ("复读摘要",c.Second??"未取得"),("终检读取",$"{c.RecheckBytes:N0} 字节")));
        }
        return panel;
    }

    internal Task CoverageRowDetails(CoverageRow row,IReadOnlyList<PreviousBatch> paths)
    {
        var inputs=paths.ToArray();
        List<UIElement> fields=[
            Facts(("本项结果",row.Status==CoverageStatus.Pending?"尚未完成核对":row.Label),
                ("采用副本",row.ChosenBatch is int n?$"第 {n} 批":"无")),
            EvidenceField("批次内相对路径",row.Path),EvidenceField("卷内原路径",row.Source)];
        if(row.Attribute!=null)fields.Add(EvidenceField("属性名",row.Attribute));
        if(row.ConflictReason!=null)fields.Add(Body(row.ConflictReason+" 以上路径仅供定位，请逐批对照原记录。"));
        if(row.NameReview)fields.Add(Body("名称或归属待核对。请对照卷内原路径、对象编号、属性名和输出名称。摘要相符也不能证明名称或归属正确。"));
        if(row.ChosenBatch is int chosenBatch && row.Candidates.Any(c=>c.Failed && c.Batch<chosenBatch))
            fields.Add(Body("本项采用后备副本。前面的候选未通过核对，仍需查看失败原因。"));
        if(row.HasUnfinishedChecks)fields.Add(Body("有候选尚未完成初检或终检。仅通过终检的候选可计入覆盖。"));
        fields.Add(Caption($"候选记录  ·  {row.Candidates.Count:N0} 条"));
        fields.Add(Body("展开查看各批记录与本轮结果。名称相同不足以确认副本。未取得摘要可能是未读取或读取未完成。目录只确认目录本身，未检查原盘。"));
        foreach(var c in row.Candidates)
        {
            bool chosen=row.ChosenBatch==c.Batch && c.Rechecked;
            string title=$"第 {c.Batch} 批  ·  {EvidenceOutcome(c)}"+(chosen?"  ·  已采用":"");
            fields.Add(EvidenceSection(title,chosen || row.Candidates.Count==1,()=>EvidenceCandidate(c,chosen,inputs)));
        }
        return Ask("副本核对明细","\uE946",fields,[("back","返回")],row.Issue);
    }

    UIElement EvidenceBatch(CoverageBatch b,BatchCoverage report,PreviousBatch[] inputs)
    {
        var panel=new StackPanel();
        var fields=panel.Children;
        fields.Add(EvidenceField("批次文件夹",EvidenceFolder(inputs,b.Number)));
        fields.Add(Facts(("记录 SHA-256",b.Receipt),
            ("输入固定",b.Pinned?"与预先指定的 SHA-256 相符":"未指定独立摘要，无法确认记录是否曾被更改"),
            ("记录格式",$"v{b.ReceiptFormat}"),("卷 UUID",b.Volume.ToString("D")),("版本 XID",b.Xid.ToString()),
            ("来源范围",(b.Historical?"历史版本":"未标为历史版本")+(b.Partial?"，原目录受限":""))));
        if(b.Snapshot!=null)fields.Add(EvidenceField("快照名",b.Snapshot));
        else fields.Add(Body("记录未指定快照。"));
        fields.Add(Caption("原复制任务"));
        fields.Add(Facts(("完成情况",!b.HasEnd?"记录缺少完整结尾":b.OriginalComplete?"原任务已完成":"原任务未完成"),
            ("正文及附加数据",$"计划 {b.Planned:N0} 项，已记通过 {b.Recorded:N0} 项，未列名 {b.Unlisted:N0} 项"),
            ("原任务异常",$"失败 {b.Failed:N0} 项，跳过 {b.Skipped:N0} 项，中断 {b.Interrupted:N0} 项"),
            ("目录",$"已列名 {b.Folders:N0} 个，"+(b.UnlistedFolders is int n?$"未列名 {n:N0} 个":"旧格式未记录计划目录数")),
            ("名称与归属",b.IdentityWarnings>0?$"本批提醒 {b.IdentityWarnings:N0} 项":"本批未列出提醒")));
        if(b.PreviousReceipts.Count!=0)
        {
            fields.Add(Caption("补拷前的历史"));
            fields.Add(Facts(("当时已匹配",$"正文及附加数据 {b.AlreadyMatched:N0} 项，目录 {b.MatchedFolders:N0} 个。未列入本批明细"),
                ("补拷前异常",b.PriorWarningsUnknown?"旧格式未记录异常数":$"{b.PriorWarnings:N0} 条"),
                ("旧摘要差异",$"{b.PreviousDifferences:N0} 项与留存的旧摘要不同，每项最多留存一个旧摘要"),
                ("名称与归属",b.PriorIdentityWarnings>0?$"旧批次全记录中有 {b.PriorIdentityWarnings:N0} 项提醒":"未列出旧批次提醒"),
                ("引用的记录",$"共 {b.PreviousReceipts.Count} 份，本次未选 {b.UnselectedReceipts} 份")));
            if(b.InheritedHistoryNeedsReview)fields.Add(Body("更早批次还有待复查的记录。本轮计数不包含这些历史提醒。"));
            if(b.UnselectedReceipts>0)fields.Add(Body("未选择的旧记录未被自动打开。补拷时已匹配的项目不能据此认定本次仍有副本。"));
            var references=b.PreviousReceipts.Select((hash,i)=>
            {
                var selected=report.Batches.FirstOrDefault(x=>hash.Equals(x.Receipt,StringComparison.OrdinalIgnoreCase));
                string origin=selected==null?"未选":$"第 {selected.Number} 批";
                return ($"引用 {i+1} · {origin}",hash);
            }).ToArray();
            fields.Add(EvidenceSection("引用记录的 SHA-256",false,()=>Facts(references)));
        }
        return panel;
    }

    internal Task CoverageBatchDetails(BatchCoverage report,IReadOnlyList<PreviousBatch> paths)
    {
        var inputs=paths.ToArray();
        var t=report.Totals;
        string state=report.State switch
        {
            ReviewState.Preview=>"仅预检记录，未核对副本",ReviewState.Finished=>"本轮核对已结束",
            ReviewState.Cancelled=>"已取消，仅保留已取得的结果",ReviewState.Stopped=>"已停止，仅保留已取得的结果",
            _=>throw new InvalidOperationException()
        };
        string scope=report.Baseline is int n?$"仅第 {n} 批列出的路径，其他批次提供对应候选":"所选记录的路径并集";
        List<UIElement> fields=[Facts(("本轮状态",state),("核对范围",scope),
            ("列名项目",$"{t.Count:N0} 项，含文件 {t.Files:N0} 个、附加数据 {t.Attributes:N0} 项、目录 {t.Folders:N0} 个"))];
        if(report.StopReason!=null)fields.Add(Body(report.StopReason));
        if(t.Count==0)fields.Add(Body("范围为空，无法确认覆盖。"));
        if(report.State!=ReviewState.Preview)
            fields.Add(Facts(("核对方式",(report.AllCopies?"检查所有无冲突的合格候选":"每项按序核对到初检相符的副本")+
                    (report.Repeated?"，初检时每份正文读两遍":"，初检时每份正文读一遍")),
                ("已覆盖",$"{t.Covered:N0} / {t.Count:N0} 项，其中采用后备副本 {t.Fallbacks:N0} 项"),
                ("候选未完成",$"初检 {t.PendingChecks:N0} 项，初检相符但未终检 {t.AwaitingRecheck:N0} 项"),
                ("另有未读",$"跳过重复候选 {t.Unused:N0} 项")));
        fields.Add(Body("只核对记录列出的路径。未检查原盘或记录外的文件。逐项终检无法保证所有副本在同一时刻都有效。"));
        fields.Add(Caption($"所选批次  ·  {report.Batches.Count} 份记录"));
        fields.Add(Body("以下统计按每批原记录分别列出。历史项目可能重叠，未列名数量不能跨批相加，也不能据此判断已补齐。旧格式可能未记录名称提醒。"));
        foreach(var b in report.Batches)
        {
            bool baseline=report.Baseline==b.Number;
            string title=$"第 {b.Number} 批"+(baseline?"  ·  基准":"")+(b.HasWarnings?"  ·  有提醒":"")+
                (b.Pinned?"  ·  已核对指定摘要":"  ·  未指定摘要");
            fields.Add(EvidenceSection(title,baseline || report.Batches.Count==1,()=>EvidenceBatch(b,report,inputs)));
        }
        return Ask("批次与历史记录","\uE946",fields,[("back","返回")],report.HasWarnings);
    }
}
