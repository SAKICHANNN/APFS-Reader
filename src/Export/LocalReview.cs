using Apfs.Core;
namespace Apfs.Export;

public enum LocalStatus
{
    Folder,Pending,Missing,SourceUnavailable,LocalUnavailable,LengthMismatch,Changed,
    Match,Mismatch,LocalError,SourceError,LocalUnstable,SourceUnstable
}
public sealed record LocalRow(Entry Source,string Relative,LocalStatus Status)
{
    internal LocalStamp? Stamp {get;init;}
    public long? LocalLength=>Stamp is {} v && !Source.IsFolder?v.Length:null;
    public string? LocalHash {get;internal init;}
    public string? SourceHash {get;internal init;}
    public string? LocalRepeat {get;internal init;}
    public string? SourceRepeat {get;internal init;}
    public string? Reason {get;internal init;}
    public string Label=>Status switch
    {
        LocalStatus.Folder=>"目录已找到",LocalStatus.Pending=>"待核对正文",
        LocalStatus.Missing=>"本地未找到",LocalStatus.SourceUnavailable=>"源项目受限",
        LocalStatus.LocalUnavailable=>"本地不可核对",LocalStatus.LengthMismatch=>"大小不同",
        LocalStatus.Changed=>"本地项目已变",LocalStatus.Match=>"正文一致",LocalStatus.Mismatch=>"正文不同",
        LocalStatus.LocalError=>"本地读取失败",LocalStatus.SourceError=>"源端读取失败",
        LocalStatus.LocalUnstable=>"本地复读不一致",LocalStatus.SourceUnstable=>"源端复读不一致",
        _=>throw new InvalidOperationException()
    };
    // A selected single local filename may be intentionally different. Only
    // APFS path components determine whether Windows has converted a name.
    public bool AncestorRenamed
    {
        get
        {
            for(var parent=Source.Parent;parent?.Parent!=null;parent=parent.Parent)
                if(parent.Renamed)return true;
            return false;
        }
    }
    public bool PathRenamed=>Source.Renamed || AncestorRenamed;
    public bool DisplayWarning=>WindowsNames.HasDisplayControl(Source.Path) || WindowsNames.HasDisplayControl(Relative);
    public bool NeedsNameReview=>Source.NeedsNameReview || PathRenamed || DisplayWarning;
    internal bool StatusIssue=>Status is not (LocalStatus.Folder or LocalStatus.Pending or LocalStatus.Match);
    public bool Issue=>StatusIssue || NeedsNameReview;
    public bool Different=>Status is LocalStatus.Mismatch or LocalStatus.LengthMismatch;
    public bool Blocked=>StatusIssue && !Different && Status!=LocalStatus.Missing;
}

public sealed record LocalTotals(int Count,int Directories,int Files,int Other,int FoldersPresent,int Pending,
    int Missing,int SizeMismatches,int Matches,int Mismatches,int Blocked,int Changed,int ReadErrors,int Unstable,
    int WithResource,int WithGaps,long MatchedBytes)
{
    public int Compared=>Matches+Mismatches;
    public int Different=>SizeMismatches+Mismatches;
    // These are counts of paths, not unique files. The categories can overlap.
    public int IdentityWarnings {get;internal init;}
    public int RenamedPaths {get;internal init;}
    public int DisplayWarnings {get;internal init;}
    public int NameReview {get;internal init;}
    internal int NameOnly {get;init;}
    public int Attention=>Count-FoldersPresent-Pending-Matches+NameOnly;
}

public sealed partial class LocalReview
{
    readonly FileKey rootIdentity;
    readonly int? sourceDisk;
    readonly Restrictions? policy;
    public Catalog Catalog {get;}
    public Entry Source {get;}
    public string LocalPath {get;}
    public string LocalFolder=>Source.IsFolder?LocalPath:Path.GetDirectoryName(LocalPath)!;
    public IReadOnlyList<LocalRow> Rows {get;}
    public LocalTotals Totals {get;}
    public int Eligible {get;}
    public long EligibleBytes {get;}
    public ReviewState State {get;}
    public bool Repeat {get;}
    public string? StopReason {get;}
    public bool AllCompared=>State==ReviewState.Finished && Totals.Files>0 && Totals.Files==Totals.Compared &&
        Totals.Other==0 && Totals.Directories==Totals.FoldersPresent;
    public bool AllVisibleMatch=>AllCompared && Totals.Mismatches==0;
    public bool Limited {get;}

    LocalReview(Catalog catalog,Entry root,string localPath,FileKey id,int? disk,LocalRow[] rows,int eligible,long bytes,
        ReviewState state=ReviewState.Preview,bool repeat=false,string? reason=null)
    {
        Catalog=catalog;Source=root;LocalPath=localPath;rootIdentity=id;sourceDisk=disk;
        Rows=Array.AsReadOnly(rows);State=state;Repeat=repeat;StopReason=reason;policy=catalog.Access.State;
        Eligible=eligible;EligibleBytes=bytes;Limited=catalog.NeedsAttention;
        int[] counts=new int[Enum.GetValues<LocalStatus>().Length];
        int dirs=0,files=0,resource=0,gaps=root.MissingBranches>0?1:0;
        int warnings=0,renamed=0,names=0,nameOnly=0,display=0;
        long matched=0;
        LocalGroup missing=default,differentSize=default,differentHash=default;
        foreach(var row in rows)
        {
            var entry=row.Source;
            if(entry.IsFolder)dirs++;
            else if(entry.Kind==EntryKind.File)files++;
            if(entry.Resource!=null)resource++;
            if(entry.IdentityNotice!=null)warnings++;
            bool converted=row.PathRenamed;
            if(converted)renamed++;
            bool displayWarning=row.DisplayWarning;
            if(displayWarning)display++;
            if(entry.NeedsNameReview || converted || displayWarning)
            {
                names++;
                if(!row.StatusIssue)nameOnly++;
            }
            if(entry.MissingBranches>0)gaps++;
            if(row.Status==LocalStatus.Match)matched=checked(matched+entry.Length);
            switch(Qualifies(row))
            {
                case LocalSelection.Missing:missing+=new LocalGroup(1,entry.Length);break;
                case LocalSelection.Length:differentSize+=new LocalGroup(1,entry.Length);break;
                case LocalSelection.Content:differentHash+=new LocalGroup(1,entry.Length);break;
            }
            counts[(int)row.Status]++;
        }
        Choices=new(missing,differentSize,differentHash);
        int N(LocalStatus s)=>counts[(int)s];
        Totals=new(rows.Length,dirs,files,rows.Length-dirs-files,N(LocalStatus.Folder),N(LocalStatus.Pending),
            N(LocalStatus.Missing),N(LocalStatus.LengthMismatch),N(LocalStatus.Match),N(LocalStatus.Mismatch),
            N(LocalStatus.SourceUnavailable)+N(LocalStatus.LocalUnavailable),N(LocalStatus.Changed),
            N(LocalStatus.LocalError)+N(LocalStatus.SourceError),N(LocalStatus.LocalUnstable)+N(LocalStatus.SourceUnstable),
            resource,gaps,matched){IdentityWarnings=warnings,RenamedPaths=renamed,DisplayWarnings=display,NameReview=names,NameOnly=nameOnly};
    }

    // Visit only names that the APFS drive exposes. Never enumerate a user's unrelated
    // local files. In particular a missing directory is not a request for a name search.
    public static LocalReview Preview(Catalog catalog,Entry root,string path,int? sourceDisk=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        catalog.RequireEntry(root);
        if(!root.IsFolder && root.Kind!=EntryKind.File)throw new ArgumentException("请选普通文件或文件夹。");
        if(!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\",StringComparison.Ordinal) ||
            path.Length<3 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("请选择本机文件或文件夹。");
        string target=Path.TrimEndingDirectorySeparator(WindowsNames.FullLocalPath(path,file:!root.IsFolder));
        string parent=root.IsFolder?target:Path.GetDirectoryName(target)??throw new ArgumentException("请指定本地文件。");
        string leaf=root.IsFolder?"":Path.GetFileName(target);
        if(!root.IsFolder)OutputDirectory.CheckPart(leaf);
        cancel.ThrowIfCancellationRequested();
        catalog.Verify(true,cancel);
        var policy=catalog.Access.State;
        using var local=OutputDirectory.ForLocal(parent,sourceDisk,cancel);
        var identity=local.LocalRoot;
        List<LocalRow> rows=[];
        var seen=new Dictionary<FileKey,int>();
        var rejected=new Dictionary<Entry,LocalStatus>();
        long last=-2000,bytes=0,chars=0;
        int eligible=0;
        int prefix=root.Parent==null?1:root.Path.Length+1;
        IEnumerable<Entry> scope=root.IsFolder?root.Descendants():[root];
        foreach(var entry in scope)
        {
            cancel.ThrowIfCancellationRequested();
            if(rows.Count>=300_000)throw new NotSupportedException("本次对照超过 300,000 项，请选择较小的目录。");
            string relative=root.IsFolder?entry.Path[prefix..]:leaf;
            if((chars+=relative.Length)>64L*1024*1024)
                throw new NotSupportedException("本次路径总长度过大，请分目录核对。");
            if(Environment.TickCount64-last>=120)
            {
                last=Environment.TickCount64;
                progress?.Report(new("仅检查本地名称、类型和大小",rows.Count));
                catalog.Verify(false,cancel);
            }
            if(!entry.IsFolder && !entry.Readable)
            {
                rows.Add(new(entry,relative,LocalStatus.SourceUnavailable){Reason=entry.Problem??entry.Status});
                continue;
            }
            // Descendants is breadth-first. A parent that was not opened safely
            // cannot become a new search root if it appears later in this run.
            if(entry.Parent is {} parentEntry && rejected.TryGetValue(parentEntry,out var blocked))
            {
                if(entry.IsFolder)rejected.Add(entry,blocked);
                rows.Add(new(entry,relative,blocked){Reason=blocked==LocalStatus.Missing?
                    "本地未找到对应的上级目录。":"未能安全打开本地上级目录。"});
                continue;
            }
            try
            {
                if(entry.IsFolder)
                {
                    local.LocalFolder(relative);
                    rows.Add(new(entry,relative,LocalStatus.Folder){Stamp=local.FolderStamp});
                    continue;
                }
                local.LocalFolder(Path.GetDirectoryName(relative)??"");
                using var proof=local.CheckLocal(Path.GetFileName(relative),out var stamp);
                if(proof==null)
                {
                    rows.Add(new(entry,relative,LocalStatus.Missing){Reason="未找到对应的本地文件。"});
                    continue;
                }
                if(!seen.TryAdd(stamp.Key,rows.Count))
                {
                    const string message="多个路径指向同一本地文件，无法逐项确认。";
                    int index=seen[stamp.Key];
                    var earlier=rows[index];
                    if(earlier.Status==LocalStatus.Pending){eligible--;bytes-=earlier.Source.Length;}
                    rows[index]=earlier with {Status=LocalStatus.LocalUnavailable,Reason=message};
                    rows.Add(new(entry,relative,LocalStatus.LocalUnavailable){Reason=message});
                    continue;
                }
                bool equal=stamp.Length==entry.Length;
                rows.Add(new(entry,relative,equal?LocalStatus.Pending:LocalStatus.LengthMismatch){Stamp=stamp});
                if(equal){eligible++;bytes=checked(bytes+entry.Length);}
            }
            catch(Exception ex) when(LocalFailure(ex))
            {
                var status=IsMissing(ex)?LocalStatus.Missing:LocalStatus.LocalUnavailable;
                if(entry.IsFolder)rejected.Add(entry,status);
                rows.Add(new(entry,relative,status){Reason=ex.Message});
            }
        }
        cancel.ThrowIfCancellationRequested();
        catalog.Verify(true,cancel);
        if(!ReferenceEquals(policy,catalog.Access.State))throw new InvalidOperationException("读取限制已变，请重新预检。");
        return new(catalog,root,target,identity,sourceDisk,rows.ToArray(),eligible,bytes);
    }

    static bool IsMissing(Exception ex)=>ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003);
    static bool LocalFailure(Exception ex)=>ex is (IOException or UnauthorizedAccessException or InvalidDataException) &&
        (ex.HResult&0xffff) is not (21 or 23 or 31 or 55 or 121 or 995 or 1117 or 1167);
}
