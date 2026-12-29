using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static int CheckCandidates(Catalog catalog,Entry folder,DigestList list,int? sourceDisk)
    {
        var reference=DigestReview.Preview(catalog,folder,list,Token);
        bool read=opt.Has("read");
        if(reference.Totals.Candidates==0 && opt.Items==null && !read)
        {
            if(opt.Has("report"))throw new ArgumentException("没有可供独立核对的线索，未生成报告。可用 verify --preview 保存完整清单预检。");
            Emit(new{type="independentPlan",manifest=list.Sha256,list.Pinned,volume=catalog.Volume.Uuid,
                xid=catalog.Volume.Xid,referenceCount=reference.Rows.Count,candidates=0,selected=0,bytes=0,read,
                catalog.DetachedSummary},"此目录没有通过独立核对筛选的记录。没有读取任何文件正文。");
            return 3;
        }
        var check=CandidateReview.Preview(reference,opt.Items,Token);
        Emit(new{type="independentPlan",manifest=list.Sha256,list.Pinned,volume=catalog.Volume.Uuid,
            xid=catalog.Volume.Xid,snapshot=catalog.Snapshot?.Xid,catalog.Historical,partial=catalog.Partial,
            root=folder.Path,referenceCount=reference.Rows.Count,reference.Totals.Candidates,selected=check.Rows.Count,
            check.Bytes,read,catalog.DetachedSummary},
            $"清单 {reference.Rows.Count:N0} 项，独立线索 {reference.Totals.Candidates:N0} 项。选中 {check.Rows.Count:N0} 项，每遍 {Display.Size(check.Bytes)}。"+
            (read?"将以可信清单核对两遍。":"只预检。")+"原目录项仍缺失。");
        if(read)
            check=check.Run(opt.Get("to") is {} dest?Path.GetFullPath(dest):null,sourceDisk,
                new Throttle<ScanProgress>(p=>p.Step.Replace('\n',' ')),Token);
        foreach(var r in check.Rows)
            Emit(ReviewReport.Item(r),$"{r.Expected.Number,6}  {r.Label}   {r.Expected.Path}  ·  对象 {r.Id}"+
                (r.First!=null?"  "+r.First:"")+(r.SavedName!=null?"  "+r.SavedName:""));
        Emit(new{type="independentResult",state=check.State.ToString(),check.AllMatched,check.Matches,check.Mismatches,
            check.Errors,check.Pending,check.MatchingBytes,check.StopReason,check.Batch},
            $"独立线索中，正文相符 {check.Matches:N0}，不同 {check.Mismatches:N0}，异常 {check.Errors:N0}，未完成 {check.Pending:N0}。"+
            (check.StopReason??"")+(check.Batch is {} job?$" 已另存 {job.Verified:N0} 项到 {job.Folder}  记录 SHA-256 {job.ManifestSha256}":""));
        if(opt.Get("report") is string directory && !Token.IsCancellationRequested)
        {
            var saved=ReviewReport.Save(check,Path.GetFullPath(directory),sourceDisk,
                new Throttle<ScanProgress>(p=>p.Step),Token);
            Emit(new{type="independentReport",saved},$"报告已保存并回读  {saved.Path}  SHA-256 {saved.Sha256}");
        }
        return check.State==ReviewState.Cancelled?130:
            check.State==ReviewState.Stopped || check.Mismatches+check.Errors>0?4:3;
    }

    static int VerifyFiles(Catalog catalog,Entry folder,DigestList list,int? sourceDisk)
    {
        bool preview=opt.Has("preview"),repeat=opt.Has("repeat");
        if(!preview && catalog.NeedsAttention && !opt.Accept)
            throw new ArgumentException("目录来自历史版本或索引不完整。可先用 --preview 预检，核对文件内容需指定 --allow-partial。");
        var review=DigestReview.Preview(catalog,folder,list,Token);
        var plan=review.Totals;
        Emit(new{type="verificationPlan",manifest=list.Sha256,list.Pinned,format=list.Format.ToString(),
            list.ChangedNames,volume=catalog.Volume.Uuid,xid=catalog.Volume.Xid,snapshot=catalog.Snapshot?.Xid,
            catalog.Historical,partial=catalog.Partial,root=folder.Path,preview,repeat,plan},
            $"{list.Label} · 共 {plan.Count:N0} 项，可读候选 {plan.Eligible:N0} 项，每遍 {Display.Size(plan.EligibleBytes)}。"+
            (list.Pinned?"清单指纹已核对。":"未提供清单指纹。")+$"  清单 SHA-256 {list.Sha256}");
        if(!preview)
            review=review.Verify(repeat,new Throttle<ScanProgress>(p=>p.Step.Replace('\n',' ')),Token);
        foreach(var row in review.Rows)
        {
            Emit(ReviewReport.Item(row),
                $"{row.Expected.Number,6}  {row.Label}   {row.Expected.Path}"+
                (row.First is string digest?"   "+digest:"")+(row.Reason is string reason?"   "+reason:""));
        }
        var t=review.Totals;
        string state=review.State switch
        {
            ReviewState.Preview=>"只预检，未核对内容",
            ReviewState.Finished=>"已完成本次检查",
            ReviewState.Cancelled=>"已取消",
            _=>"已停止"
        };
        Emit(new{type="verificationResult",state=review.State.ToString(),review.Repeated,review.AllMatched,review.StopReason,totals=t},
            $"{state}。摘要一致 {t.Matches:N0}，不同 {t.Mismatches:N0}，大小不同 {t.SizeMismatch:N0}，"+
            $"未定位 {t.Missing:N0}，不可读取 {t.Unavailable:N0}，读取失败 {t.ReadErrors:N0}，复读不一致 {t.Unstable:N0}，未核对内容 {t.Pending:N0}。"+
            (t.Candidates>0?$"未定位项中另有 {t.Candidates:N0} 条独立线索，可用 candidates 单独核对。":"")+
            (review.StopReason??""));
        if(opt.Get("report") is string directory && !Token.IsCancellationRequested)
        {
            var saved=ReviewReport.Save(review,Path.GetFullPath(directory),sourceDisk,
                new Throttle<ScanProgress>(p=>p.Step),Token);
            Emit(new{type="verificationReport",saved},$"报告已保存并回读  {saved.Path}  SHA-256 {saved.Sha256}");
        }
        return review.State==ReviewState.Cancelled?130:
            review.State==ReviewState.Stopped || t.Mismatches+t.SizeMismatch+t.ReadErrors+t.Unstable>0?4:
            !review.AllMatched || catalog.NeedsAttention?3:0;
    }
}
