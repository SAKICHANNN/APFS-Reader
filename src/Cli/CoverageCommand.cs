using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static int CheckCoverage()
    {
        bool read=opt.Has("read"),repeat=opt.Has("repeat"),allCopies=opt.Has("all-copies");
        int? baseline=(int?)opt.Number("baseline");
        string rows=opt.Get("rows")??"issues";
        var reporter=new Throttle<ScanProgress>(p=>p.Step.Replace('\n',' '));
        var plan=BatchCoverage.Preview(opt.Batches,baseline,Token,reporter);
        string scope=baseline==null?"所选记录的路径并集":$"第 {baseline} 批列出的路径";
        Emit(new {type="coveragePlan",baseline,read,repeat,allCopies,listedOnly=true,sourceChecked=false,
            localExtrasChecked=false,atomicSnapshot=false,recheckMayRead=read,plan.Totals,plan.Batches},
            $"离线范围为{scope}，共 {plan.Totals.Count:N0} 项。未检查原盘或记录外的文件。"+
            (plan.Rows.Count==0?"范围为空，不能确认覆盖。":"")+
            (read?(allCopies?"检查所有无冲突的候选。":"每项按顺序核对到第一份合格副本。")+
                (repeat?"每份正文先读两遍。":"每份正文先读一遍。")+
                $"每遍候选正文最多 {Display.Size(plan.Totals.CandidateBytes)}。":"仅预检记录，未读取副本正文。")+
            $"使用 --read 后会逐项收尾复查，非原子快照。非 NTFS 或时间信息不足时最多另读 {Display.Size(plan.Totals.RecheckBytesUpperBound)}。");
        if(!opt.Json)
            foreach(var b in plan.Batches)
            {
                string history=b.PriorWarningsUnknown?"补拷前的异常数未记录。":
                    b.PriorWarnings>0?$"补拷前异常 {b.PriorWarnings:N0} 条。":"";
                string unlisted=b.UnlistedFolders is {} n?$"未列名目录 {n:N0} 个。":"旧格式未记录计划目录数。";
                Console.WriteLine($"第 {b.Number} 批  格式 {b.ReceiptFormat}  SHA-256 {b.Receipt}  "+
                    (b.Pinned?"已核对指定摘要。":"未提供独立摘要。")+
                    (b.Historical?"历史版本。":"")+(b.Partial?"原目录受限。":"")+
                    (!b.HasEnd?"记录无完整结尾。":!b.OriginalComplete?"原任务未完成。":"")+
                    $"正文和附加数据已记通过 {b.Recorded:N0} / 计划 {b.Planned:N0}，失败 {b.Failed:N0}，"+
                    $"跳过 {b.Skipped:N0}，中断 {b.Interrupted:N0}，未列名 {b.Unlisted:N0}。{unlisted}"+
                    (b.AlreadyMatched+b.MatchedFolders>0?$"补拷时另有 {b.AlreadyMatched+b.MatchedFolders:N0} 项已匹配，不在该批明细内。":"")+
                    (b.UnselectedReceipts>0?$"未选中引用的 {b.UnselectedReceipts} 份旧记录。":"")+history+
                    EarlierDigests(b.PreviousDifferences)+(b.InheritedHistoryNeedsReview?EarlierHistory:"")+
                    NameRisk(b.IdentityWarnings,b.PriorIdentityWarnings));
            }

        var result=read?plan.Verify(repeat,Token,reporter,allCopies):plan;
        bool interrupted=result.State is ReviewState.Cancelled or ReviewState.Stopped;
        foreach(var row in result.Rows)
        {
            if(Token.IsCancellationRequested)break;
            if(rows=="summary" || rows=="issues" && !row.Issue)continue;
            Emit(BatchCoverage.Item(row),$"{row.Label}   {DirectoryIndex.Label(row.Path)}   卷内 {DirectoryIndex.Label(row.Source)}"+
                (row.Attribute!=null?"   属性 "+DirectoryIndex.Label(row.Attribute):"")+
                (row.ChosenBatch is int chosen?$"   采用第 {chosen} 批":"")+
                (row.NameReview?"   请核对名称与归属":"")+(row.ConflictReason==null?"":"   "+row.ConflictReason));
            if(!opt.Json)foreach(var c in row.Candidates)ShowCoverageCandidate(c);
        }
        var t=result.Totals;
        Emit(result.Summary(),(interrupted?"本轮未完成，仅列出已取得的结果。":"")+
            $"已覆盖 {t.Covered:N0} / {t.Count:N0} 项，正文和附加数据 {Display.Size(t.CoveredBytes)}。"+
            $"无通过记录 {t.NoRecord:N0}，缺失 {t.Missing:N0}，受限 {t.Unavailable:N0}，不同 {t.Different:N0}，"+
            $"记录冲突 {t.Conflicts:N0}，待核对 {t.Pending:N0}，名称提醒 {t.NameReview:N0}。"+
            $"本轮候选未通过 {t.FailedChecks:N0} 次，缺失 {t.MissingChecks:N0}，受限 {t.UnavailableChecks:N0}，"+
            $"不同 {t.DifferentChecks:N0}，核对中变化 {t.ChangedChecks:N0}。采用后备副本 {t.Fallbacks:N0} 项。"+
            $"候选中尚未完成初检 {t.PendingChecks:N0} 项，初检相符但待收尾确认 {t.AwaitingRecheck:N0} 项（含目录）。"+
            $"实际完成首读 {t.FirstReads:N0} 份，复读 {t.SecondReads:N0} 份。"+
            (read?$"收尾确认 {t.Rechecked:N0} 项（含目录），其中完整重读通过 {t.Rehashed:N0} 份，额外核对 {Display.Size(t.RecheckBytes)}。":"")+
            (t.Unused>0?$"另有 {t.Unused:N0} 个重复候选未检查。":"")+
            (result.HasWarnings?"仍有警告或未核实的范围。":"")+(result.StopReason??""));
        if(result.State==ReviewState.Cancelled || Token.IsCancellationRequested)return 130;
        if(opt.Get("report") is string folder)
        {
            var saved=result.Save(Path.GetFullPath(folder),reporter,Token);
            Emit(new {type="coverageReport",saved},$"报告已保存并回读  {DirectoryIndex.Label(saved.Path)}  SHA-256 {saved.Sha256}");
        }
        if(result.State==ReviewState.Stopped || t.DifferentChecks+t.ChangedChecks+t.Conflicts>0)return 4;
        return result.AllListedCovered && !result.HasWarnings?0:3;
    }

    static void ShowCoverageCandidate(CoverageCandidate c)
    {
        string check=c.Check switch
        {
            CoverageCheck.NotEligible=>"无可采用的通过记录",
            CoverageCheck.Pending=>c.First==null?"尚未完成初检":"已取得首读摘要，初检未完成",
            CoverageCheck.Match=>c.Record=="folder"?"目录存在":c.Second==null?"摘要相符":"两遍摘要相符",
            CoverageCheck.Missing=>"缺失",CoverageCheck.Different=>"不同",
            CoverageCheck.Unavailable=>"受限",CoverageCheck.Changed=>"核对中发生变化",
            CoverageCheck.NotRead=>"重复候选未检查",CoverageCheck.Conflict=>"记录冲突，未检查",
            _=>throw new InvalidOperationException()
        };
        string detail=c.Check==CoverageCheck.Conflict?
            $"   {c.Path}   {c.Source}   对象 {c.ObjectId}   {c.Attribute}":"";
        Console.WriteLine(DirectoryIndex.Label($"  第 {c.Batch} 批  {check}"+detail+
            (c.Rehashed?"   收尾重读通过":c.Rechecked?"   收尾复查通过":c.Check==CoverageCheck.Match?"   尚未收尾确认":"")+
            (c.Reason==null?"":"   "+c.Reason)+(c.IdentityNotice==null?"":"   "+c.IdentityNotice)+
            (c.Digest==null?"":"   记录 "+c.Digest)+(c.First==null?"":"   首读 "+c.First)+
            (c.Second==null?"":"   复读 "+c.Second)));
    }
}
