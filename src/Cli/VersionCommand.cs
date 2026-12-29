using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static int DiffVersions(Session session,Catalog current,IProgress<ScanProgress> progress)
    {
        var pair=session.CompareVersions(opt.Number("from-checkpoint"),opt.Number("from-snapshot"),Token,progress);
        var totals=pair.Diff.Totals;
        if((pair.Reference.Protection??pair.Current.Protection) is {} guard)
            Console.Error.WriteLine($"跨版本区段与索引或管理区重叠，已拦截 {guard.BlockedStreams:N0} 个数据流。");
        VersionRow? chosen=null;
        if(pair.Limited)
            Console.Error.WriteLine("对照含历史检查点、部分目录或不可读记录。单侧列出不能证明删除，当前可读的内容可能与历史原文不同。");
        if(opt.Get("hash-pair") is string path)
        {
            if(pair.Limited && !opt.Accept)throw new ArgumentException("请确认对照风险后使用 --allow-partial。");
            var file=PathLookup.For(current.Root,opt.LookupMode,Token)(path)
                ??throw new ArgumentException("当前版本找不到该文件。");
            chosen=pair.Diff.Rows.SingleOrDefault(r=>r.Current==file);
            if(chosen==null || !chosen.CanHash)throw new ArgumentException("两边都要有对应的可读普通文件。");
            session.CompareFile(pair,chosen,Token,progress);
        }
        Emit(pair.Summary(),$"对照版 {pair.Reference.Label}  ·  当前版 {pair.Current.Label}   共 {totals.Count:N0} 条路径");
        if(!opt.Json)Console.WriteLine($"仅对照版 {totals.OnlyReference:N0}   仅当前版 {totals.OnlyCurrent:N0}   字段有变化 {totals.ChangedFields:N0}   "+
            $"字段相同 {totals.SameFields:N0}   字段难判断 {totals.Inconclusive:N0}   其中含提醒 {totals.WithWarnings:N0}"+
            (chosen==null?"   未读取文件正文。":"   已复读一对文件正文。"));
        var hash=chosen==null?null:pair.Hashes(chosen);
        if(chosen!=null && hash!=null)
        {
            Emit(new{type="versionHashes",item=pair.Item(chosen)},
                $"{chosen.Current!.Path}   正文 SHA-256 {(hash.Same?"相符":"不同")}   对照 {hash.ReferenceSha256}   当前 {hash.CurrentSha256}");
        }
        string? query=opt.Get("find");
        if(opt.Has("rows") || query!=null)
        {
            var filter=opt.Get("rows")??"all";
            foreach(var row in pair.Diff.Rows)
            {
                Token.ThrowIfCancellationRequested();
                if(!VersionLabels.Matches(row,query) || !Include(row,filter))continue;
                var name=row.DisplayEntry.Path;
                if(row.Reference is {} x && row.Current is {} y && x.Path!=y.Path)name=x.Path+" → "+y.Path;
                string fields=row.Fields==0?"":"   "+VersionLabels.Fields(row.Fields);
                string notes=row.Warnings==0?"":"   "+VersionLabels.Warnings(row.Warnings);
                Emit(pair.Item(row),$"{VersionLabels.Result(row.Result)}   {name}{fields}{notes}");
            }
        }
        if(opt.Get("report") is {} destination)
        {
            var saved=pair.Save(Path.GetFullPath(destination),progress,Token);
            Emit(new{type="versionReport",saved},$"已保存全部 {saved.Items:N0} 项到 {saved.Path}   SHA-256 {saved.Sha256}");
        }
        return hash is {Same:false}?4:pair.Limited?3:0;

        static bool Include(VersionRow row,string filter)=>filter switch
        {
            "attention"=>row.Attention,"reference"=>row.Result==VersionResult.OnlyReference,
            "current"=>row.Result==VersionResult.OnlyCurrent,"fields"=>row.Result==VersionResult.ChangedFields,
            "issues"=>row.Warnings!=0,"all"=>true,_=>throw new ArgumentException("无效的筛选项。")
        };
    }
}
