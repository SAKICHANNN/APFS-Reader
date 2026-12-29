using Apfs.Core;
namespace Apfs.Export;

internal readonly record struct CopyPart(Entry Entry,MacAttribute? Attribute=null,int Index=0)
{
    public bool Folder=>Attribute==null && Entry.IsFolder;
    public bool Readable=>Attribute?.Readable??Entry.Readable;
    public long Length=>Attribute?.Length??Entry.Length;
    public string? Problem=>Attribute?.Problem??Entry.Problem;
    public string Name=>Attribute==null?Entry.Name:Attribute.Resource?"ResourceFork.bin":$"{Index:D4}.bin";
    public string Relative=>Attribute==null?Entry.Path.TrimStart('\\'):$"{Entry.ObjectId:X16}\\{Name}";
}

public sealed class CopyPlan
{
    public Catalog Catalog {get;}
    internal OutputGuard Guard {get;}
    public IReadOnlyList<Entry> Items {get;}
    public int Files {get;}
    public int Unavailable {get;}
    public int Folders {get;}
    public long Bytes {get;}
    public int? PhysicalSource {get;}
    public int ResourceForks {get;}
    public int OptionalAttributes {get;}
    public int ExtraCount=>extra.Count;
    // Counts readable parts, including any exported attributes. It does not count skipped paths.
    public int IdentityWarnings {get;}
    public int TotalItems=>Files+Unavailable+ExtraCount;
    public bool Empty=>TotalItems==0 && Folders==0;
    public Comparison? Comparison {get;}
    internal BatchGuard? Previous {get;}
    internal LocalGuard? Local {get;init;}
    public bool FromLocalReview=>Local!=null;
    internal IReadOnlyDictionary<CopyPart,Supplement.Evidence>? Prior {get;}
    public bool IncludeAttributes {get;}
    readonly List<CopyPart> extra=[];
    internal IEnumerable<CopyPart> Parts=>Items.Select(e=>new CopyPart(e)).Concat(extra);
    internal CopyPlan(CopyPlan plan,HashSet<CopyPart> verified,Comparison comparison,BatchGuard previous,
        Dictionary<CopyPart,Supplement.Evidence> prior,CancellationToken cancel)
    {
        Catalog=plan.Catalog;PhysicalSource=plan.PhysicalSource;IncludeAttributes=plan.IncludeAttributes;
        Guard=plan.Guard;Guard.Check();
        Comparison=comparison;Previous=previous;Prior=prior;
        var items=new List<Entry>();
        foreach(var part in plan.Parts)
        {
            cancel.ThrowIfCancellationRequested();
            if(verified.Contains(part))continue;
            if(part.Attribute!=null)
            {
                extra.Add(part);
                if(part.Attribute.Resource)ResourceForks++;else OptionalAttributes++;
            }
            else
            {
                items.Add(part.Entry);
                if(part.Folder)Folders++;
                else if(part.Readable)Files++;
                else Unavailable++;
            }
            if(part.Readable)
            {
                if(part.Entry.IdentityNotice!=null)IdentityWarnings++;
                Bytes=checked(Bytes+part.Length);
            }
        }
        Items=items.AsReadOnly();
        Guard.Check();
        if(plan.TotalItems!=TotalItems+comparison.AlreadyMatched || plan.Folders!=Folders+comparison.MatchedFolders ||
            plan.Bytes!=Bytes+comparison.MatchedBytes)
            throw new InvalidDataException("补拷范围与本次选择不相符，已停止。");
    }
    public CopyPlan(Catalog catalog,IEnumerable<Entry> selected,int? sourceDisk=null,CancellationToken cancel=default,
        bool includeAttributes=false)
    {
        Catalog=catalog;PhysicalSource=sourceDisk;IncludeAttributes=includeAttributes;
        Guard=new(catalog);Guard.Check();
        var set=new HashSet<Entry>(selected);
        if(set.Count==0)throw new ArgumentException("请先选择文件或文件夹。");
        foreach(var item in set)catalog.RequireEntry(item);
        bool Included(Entry entry)
        {
            for(var parent=entry.Parent;parent!=null;parent=parent.Parent)if(set.Contains(parent))return true;
            return false;
        }
        var items=new List<Entry>();
        foreach(var first in set.Where(e=>!Included(e)).OrderBy(e=>e.Path,StringComparer.OrdinalIgnoreCase))
        {
            if(first.Parent!=null)items.Add(first);
            if(first.IsFolder)
                foreach(var child in first.Descendants()){cancel.ThrowIfCancellationRequested();items.Add(child);}
        }
        foreach(var entry in items)
        {
            if(entry.IsFolder)Folders++;
            else if(entry.Readable)
            {
                Files++;
                if(entry.IdentityNotice!=null)IdentityWarnings++;
                Bytes=checked(Bytes+entry.Length);
            }
            else Unavailable++;
        }
        var seen=new HashSet<ulong>();
        foreach(var entry in set.Contains(catalog.Root)?items.Prepend(catalog.Root):items)
        {
            cancel.ThrowIfCancellationRequested();
            if(entry.Attributes.Count==0 || !seen.Add(entry.ObjectId))continue;
            int index=0;
            foreach(var attr in entry.Attributes)
            {
                index++;
                if(attr.Resource)ResourceForks++;
                else
                {
                    OptionalAttributes++;
                    if(!IncludeAttributes)continue;
                }
                extra.Add(new(entry,attr,index));
                if(attr.Readable)
                {
                    if(entry.IdentityNotice!=null)IdentityWarnings++;
                    Bytes=checked(Bytes+attr.Length);
                }
            }
        }
        Items=items.AsReadOnly();
        Guard.Check();
        if(Bytes>long.MaxValue/3)throw new IOException("文件总量过大，请分批选择。");
    }
}

public enum CopyStage
{
    Copying, Rereading, CheckingTarget, Verified, Skipped, Failed,
    CheckPreviousBefore, CheckPreviousAfter, Finalizing
}

/// Work includes the scheduled passes of a failed entry. VerifiedBytes includes
/// only entries already published after both reads and the destination check.
/// Fraction describes the payload work, not the outcome or the batch receipt.
public sealed record CopyProgress(string Phase,string Path,int Done,int Total,long CheckedBytes,long TotalBytes,
    int Verified,int Failed,int Skipped,long FileBytes,long FileLength)
{
    public CopyStage Stage {get;init;}
    public long VerifiedBytes {get;init;}
    public int ReviewIndex {get;init;}
    public int ReviewCount {get;init;}
    public bool CheckingPrevious=>Stage is CopyStage.CheckPreviousBefore or CopyStage.CheckPreviousAfter;
    public bool DataPhase=>Stage is CopyStage.Copying or CopyStage.Rereading or CopyStage.CheckingTarget;
    public double Fraction=>TotalBytes>0?Math.Clamp(CheckedBytes/(3.0*TotalBytes),0,1):Total==0?0:(double)Done/Total;
}
public sealed record CopyResult(string Folder,string Manifest,int Planned,int Verified,int Failed,int Skipped,
    long VerifiedBytes,bool Cancelled,bool Stable,string? Error,int VerifiedAttributes=0)
{
    public string ManifestSha256 {get;init;}="";
    public Comparison? Comparison {get;init;}
    public int PreviousDifferences {get;init;}
    public int IdentityWarnings {get;init;}
    public int VerifiedFiles=>Verified-VerifiedAttributes;
    public bool Complete=>!Cancelled && Error==null && Stable && Failed==0 && Skipped==0 && Verified==Planned;
}
