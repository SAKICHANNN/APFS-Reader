using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static int VerifyLocal(Catalog catalog,Entry selected,int? disk)
    {
        var reporter=new Throttle<ScanProgress>(p=>p.Step.Replace('\n',' '));
        bool read=opt.Has("read"),repeat=opt.Has("repeat");
        if(read && catalog.NeedsAttention && !opt.Accept)
            throw new ArgumentException("此目录含历史或受限记录，请先预检。确认风险后可指定 --allow-partial。");
        var preview=LocalReview.Preview(catalog,selected,WindowsNames.FullLocalPath(opt.Get("local")!,file:!selected.IsFolder),disk,Token,reporter);
        Emit(new{type="localPlan",volume=catalog.Volume.Uuid,xid=catalog.Volume.Xid,snapshot=catalog.Snapshot?.Xid,
            root=selected.Path,catalog.Historical,partial=catalog.Partial,preview.Limited,read,repeat,preview.Eligible,
            preview.EligibleBytes,preview.Totals,localExtrasChecked=false,visibleDataForksOnly=true},
            $"按 Windows 路径检查所选范围，可核对 {preview.Eligible:N0} 个文件。每端每遍 {Display.Size(preview.EligibleBytes)}。"+
            (read?repeat?"两边各读取两遍。":"两边各读取一遍。":"仅预检，未读取正文。")+
            "不会查找本地多出的文件，也不核对附加数据。");
        var result=read?preview.Verify(repeat,opt.Accept,Token,reporter):preview;
        var filter=opt.Get("rows")??"issues";
        foreach(var row in result.Rows)
        {
            if(filter=="summary" || filter=="issues" && !row.Issue || filter=="different" && !row.Different)continue;
            string names=row.NeedsNameReview?"   请核对名称与归属":"";
            if(row.Source.IdentityNotice is {} notice)names+="   "+notice;
            if(row.Source.Renamed)names+="   当前名称已转换";
            if(row.AncestorRenamed)names+="   上级目录名称已转换";
            if(row.DisplayWarning)names+="   含方向、换行或控制字符，转义文字仅供查看";
            if(row.PathRenamed)names+="   卷内原路径 "+DirectoryIndex.Label(row.Source.OriginalPath);
            Emit(LocalReview.Item(row),$"{row.Label}   {DirectoryIndex.Label(row.Source.Path)}"+names+
                (row.SourceHash is {} a?"   APFS "+a:"")+(row.LocalHash is {} b?"   本地 "+b:"")+
                (row.Reason is {} error?"   "+error:""));
        }
        var t=result.Totals;
        Emit(result.Summary(),$"正文一致 {t.Matches:N0}，正文不同 {t.Mismatches:N0}，大小不同 {t.SizeMismatches:N0}，"+
            $"本地未找到 {t.Missing:N0}，受限或已变 {t.Blocked+t.Changed:N0}，读取异常 {t.ReadErrors+t.Unstable:N0}，"+
            $"尚未核对 {t.Pending:N0}。"+
            (t.NameReview>0?$"需核对名称或归属 {t.NameReview:N0} 项，其中 {t.RenamedPaths:N0} 项的路径含已转换名称。":"")+
            (t.DisplayWarnings>0?$"含方向、换行或控制字符 {t.DisplayWarnings:N0} 项。":"")+
            (result.StopReason??""));
        if(opt.Get("report") is string folder && !Token.IsCancellationRequested)
        {
            var saved=result.Save(folder,reporter,Token);
            Emit(new{type="localReport",saved},$"报告已保存并回读  {saved.Path}  SHA-256 {saved.Sha256}");
        }
        if(opt.Get("save") is string choice && result.State==ReviewState.Finished)
        {
            var scope=choice switch
            {
                "missing"=>LocalSelection.Missing,"different"=>LocalSelection.Differences,
                "both"=>LocalSelection.All,_=>throw new ArgumentException("请选择另存范围。")
            };
            var subset=result.Choices.Count(scope);
            if(subset.Files==0)
                Emit(new{type="localSelection",choice,files=0,bytes=0},"没有符合条件的普通文件，未新建批次。");
            else
            {
                var plan=result.PlanCopy(scope,opt.Has("attributes"),Token);
                Emit(new{type="localSelection",choice,plan.Files,plan.Bytes,plan.ResourceForks,plan.ExtraCount,plan.IdentityWarnings},
                    NameRisk(plan.IdentityWarnings,0)+$"将从 APFS 另存 {plan.Files:N0} 个文件、{plan.ExtraCount:N0} 项附加数据，共 {Display.Size(plan.Bytes)}。");
                var copy=VerifiedCopy.Run(plan,Path.GetFullPath(opt.Get("to")!),
                    new Throttle<CopyProgress>(CopyStatus),Token,opt.Accept);
                Emit(new{type="localCopy",result=copy},
                    $"新批次通过核对 {copy.VerifiedFiles:N0} 个文件、{copy.VerifiedAttributes:N0} 项附加数据，"+
                    $"跳过 {copy.Skipped:N0}，失败 {copy.Failed:N0}。{copy.Error}  {copy.Folder}\n核对记录 SHA-256  {copy.ManifestSha256}");
                if(copy.Cancelled)return 130;
                if(!copy.Complete)return 4;
                if(copy.IdentityWarnings>0 && t.Different+t.ReadErrors+t.Unstable+t.Changed==0)return 3;
            }
        }
        return result.State==ReviewState.Cancelled?130:result.State==ReviewState.Stopped ||
            t.Different+t.ReadErrors+t.Unstable+t.Changed>0?4:result.AllVisibleMatch && !result.Limited && t.NameReview==0?0:3;
    }
}
