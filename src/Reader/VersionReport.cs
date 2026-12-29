using Apfs.Core;
using Apfs.Export;
namespace Apfs.Reader;

public sealed partial class VersionComparison
{
    readonly Dictionary<VersionRow,VersionHashes> checks=[];
    public int CheckedFiles {get;private set;}
    public int DifferentFiles {get;private set;}
    public bool Limited=>Reference.Historical || Current.Historical || Reference.Partial || Current.Partial ||
        Diff.Totals.WithWarnings>0;

    public VersionHashes? Hashes(VersionRow row)
    {
        lock(checks)return checks.GetValueOrDefault(row);
    }
    internal VersionHashes Remember(VersionRow row,VersionHashes result)
    {
        lock(checks)
        {
            if(checks.TryGetValue(row,out var prior))
            {
                if(!ReferenceTree.ConfirmReads(prior.ReferenceSha256,result.ReferenceSha256) ||
                    !CurrentTree.ConfirmReads(prior.CurrentSha256,result.CurrentSha256))
                    throw new IOException("与本次对照先前的读取结果不符，已停止读取。");
            }
            else
            {
                checks.Add(row,result);
                CheckedFiles++;
                if(!result.Same)DifferentFiles++;
            }
            return result;
        }
    }
    public object Summary()=>new{type="versionSummary",ContainerId,VolumeId,Reference,Current,Limited,Diff.Totals,
        CheckedFiles,DifferentFiles,scope="Exact original path components. No inference of deletion or historical integrity. Hashes cover data forks only."};

    static object? Describe(Entry? e)=>e==null?null:new
    {
        e.Path,e.OriginalName,e.ObjectId,kind=e.Kind.ToString(),length=e.Kind==EntryKind.File?(long?)e.Length:null,
        e.CreatedUtc,e.ModifiedUtc,e.Readable,e.Problem,e.IdentityNotice,e.UsesCompression,allocation=e.Allocation?.ToString(),
        e.MissingBranches,attributes=e.Attributes.Count
    };

    public object Item(VersionRow row)=>DescribeRow(row,Hashes(row));
    static object DescribeRow(VersionRow row,VersionHashes? hashes)=>new
    {
        type="versionItem",result=row.Result.ToString(),fields=row.Fields.ToString(),warnings=row.Warnings.ToString(),
        reference=Describe(row.Reference),current=Describe(row.Current),hashes
    };

    /// Always save the complete table, irrespective of a displayed subset.
    public SavedReport Save(string destination,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Dictionary<VersionRow,VersionHashes> snapshot;
        object begin;
        int different;
        lock(checks)
        {
            snapshot=new(checks);
            different=DifferentFiles;
            begin=new{type="versionsBegin",format=1,savedUtc=DateTime.UtcNow,items=Diff.Rows.Count,summary=Summary()};
        }
        object End()=>new{type="versionsEnd",sourceStoppedAtSave=CurrentTree.Faulted || ReferenceTree.Faulted,
            Diff.Totals,checkedFiles=snapshot.Count,differentFiles=different};
        object ItemAt(int index)
        {
            var row=Diff.Rows[index];return DescribeRow(row,snapshot.GetValueOrDefault(row));
        }
        return ReviewReport.SaveTable(destination,ReferenceView.Session.Device?.DiskNumber,Diff.Rows.Count,begin,
            ItemAt,End,progress,cancel);
    }
}

public static class VersionLabels
{
    public static string Result(VersionResult result)=>result switch
    {
        VersionResult.OnlyReference=>"仅对照版列出",VersionResult.OnlyCurrent=>"仅当前版列出",
        VersionResult.ChangedFields=>"字段有变化",VersionResult.SameFields=>"字段相同",_=>"字段难判断"
    };
    public static string Fields(VersionFields fields)
    {
        if(fields==0)return "—";
        List<string> labels=[];
        if((fields&VersionFields.Kind)!=0)labels.Add("类型");
        if((fields&VersionFields.ObjectId)!=0)labels.Add("对象编号");
        if((fields&VersionFields.Length)!=0)labels.Add("长度");
        if((fields&VersionFields.Created)!=0)labels.Add("创建时间");
        if((fields&VersionFields.Modified)!=0)labels.Add("修改时间");
        if((fields&VersionFields.Compression)!=0)labels.Add("压缩方式");
        if((fields&VersionFields.MappedRanges)!=0)labels.Add("区段映射");
        if((fields&VersionFields.Attributes)!=0)labels.Add("附加数据记录");
        return string.Join("、",labels);
    }
    public static string Warnings(VersionWarnings issues)
    {
        if(issues==0)return "";
        List<string> labels=[];
        if((issues&VersionWarnings.ReferenceGap)!=0)labels.Add("对照路径有目录缺口");
        if((issues&VersionWarnings.CurrentGap)!=0)labels.Add("当前路径有目录缺口");
        if((issues&VersionWarnings.ReferenceUnavailable)!=0)labels.Add("对照项不可直接读取");
        if((issues&VersionWarnings.CurrentUnavailable)!=0)labels.Add("当前项不可直接读取");
        if((issues&VersionWarnings.ReferenceAttribute)!=0)labels.Add("对照附加数据受限");
        if((issues&VersionWarnings.CurrentAttribute)!=0)labels.Add("当前附加数据受限");
        if((issues&VersionWarnings.ReferenceIdentity)!=0)labels.Add("对照名称或归属待核对");
        if((issues&VersionWarnings.CurrentIdentity)!=0)labels.Add("当前名称或归属待核对");
        return string.Join("、",labels);
    }
    public static bool Matches(VersionRow row,string? find)
    {
        if(string.IsNullOrWhiteSpace(find))return true;
        return Hit(row.Reference) || Hit(row.Current);
        bool Hit(Entry? e)=>e!=null && (e.Path.Contains(find,StringComparison.OrdinalIgnoreCase) ||
            e.OriginalName.Contains(find,StringComparison.OrdinalIgnoreCase));
    }
}
