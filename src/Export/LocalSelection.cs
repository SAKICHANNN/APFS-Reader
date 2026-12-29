using Apfs.Core;
namespace Apfs.Export;

[Flags]
public enum LocalSelection
{
    None=0, Missing=1, Length=2, Content=4,
    Differences=Length|Content, All=Missing|Differences
}

public readonly record struct LocalGroup(int Files,decimal Bytes)
{
    public static LocalGroup operator +(LocalGroup a,LocalGroup b)=>new(checked(a.Files+b.Files),checked(a.Bytes+b.Bytes));
}

public sealed record LocalChoices(LocalGroup Missing,LocalGroup Length,LocalGroup Content)
{
    public LocalGroup Count(LocalSelection selection)
    {
        if((selection&~LocalSelection.All)!=0)throw new ArgumentOutOfRangeException(nameof(selection));
        LocalGroup total=default;
        if((selection&LocalSelection.Missing)!=0)total+=Missing;
        if((selection&LocalSelection.Length)!=0)total+=Length;
        if((selection&LocalSelection.Content)!=0)total+=Content;
        return total;
    }
}

// Only in-process observations can produce a selection. A JSON report is not a
// capability. Neither the Windows path nor a missing directory becomes an input
// to the APFS reader. Every source object is taken directly from the live catalog.
internal sealed record LocalGuard(LocalReview Review,LocalSelection Selection,
    IReadOnlyDictionary<Entry,LocalRow> Selected)
{
    internal void Check(string destination)
    {
        Review.RequireSelection(Selection);
        Review.RequireOutside(destination);
    }
    internal void DuringCopy()
    {
        if(!Review.MayCopy)throw new VerifiedCopy.Mismatch("核对后来源或读取限制发生变化，已停止另存。");
    }

    internal string? EarlierRead(CopyPart part)=>part.Attribute==null?Selected[part.Entry].SourceHash:null;
    internal string? Reason(CopyPart part)=>part.Attribute==null?Selected[part.Entry].Status.ToString():null;
}

public sealed partial class LocalReview
{
    public LocalChoices Choices {get;}
    public bool MayCopy=>State is ReviewState.Preview or ReviewState.Finished && !Catalog.Faulted &&
        ReferenceEquals(Catalog.Access.State,policy) && Choices.Count(LocalSelection.All).Files>0;

    static LocalSelection Qualifies(LocalRow row)
    {
        if(row.Source.Kind!=EntryKind.File || !row.Source.Readable)return LocalSelection.None;
        return row.Status switch
        {
            LocalStatus.Missing=>LocalSelection.Missing,
            LocalStatus.LengthMismatch=>LocalSelection.Length,
            LocalStatus.Mismatch=>LocalSelection.Content,
            _=>LocalSelection.None
        };
    }

    internal void RequireSelection(LocalSelection selection)
    {
        if(!MayCopy)throw new InvalidOperationException("当前核对结果不能用于另存。请检查来源和核对状态。");
        if(Choices.Count(selection).Files==0)throw new InvalidOperationException("所选范围没有可另存的普通文件。");
    }

    internal string RequireOutside(string destination)
    {
        string path=Path.TrimEndingDirectorySeparator(WindowsNames.FullLocalPath(destination));
        string under=Path.EndsInDirectorySeparator(LocalPath)?LocalPath:LocalPath+"\\";
        if(path.Equals(LocalPath,StringComparison.OrdinalIgnoreCase) ||
            Source.IsFolder && path.StartsWith(under,StringComparison.OrdinalIgnoreCase))
            throw new IOException("请在所核对的本地副本之外选择位置。原有副本和文件夹会保留。");
        return path;
    }

    internal void ExcludeRoot(OutputDirectory output)
    {
        if(Source.IsFolder)output.ExcludeFolder(rootIdentity);
    }

    public CopyPlan PlanCopy(LocalSelection selection,bool includeAttributes=false,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        RequireSelection(selection);
        Dictionary<Entry,LocalRow> picked=new();
        foreach(var row in Rows)
        {
            cancel.ThrowIfCancellationRequested();
            if((Qualifies(row)&selection)!=0)
                picked.Add(row.Source,row);
        }
        var guard=new LocalGuard(this,selection,picked);
        var plan=new CopyPlan(Catalog,picked.Keys,sourceDisk,cancel,includeAttributes){Local=guard};
        RequireSelection(selection);
        if(plan.Files!=Choices.Count(selection).Files || plan.Folders!=0 || plan.Unavailable!=0 || plan.Items.Count!=plan.Files)
            throw new InvalidOperationException("另存范围已变化，请重新预检。");
        return plan;
    }
}
