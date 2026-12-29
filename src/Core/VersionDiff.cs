namespace Apfs.Core;

/// A path represents a sequence of original APFS names, never a Windows alias or an inode.
public enum VersionResult { OnlyReference, OnlyCurrent, ChangedFields, SameFields, Inconclusive }

[Flags]
public enum VersionFields
{
    None=0, Kind=1, ObjectId=2, Length=4, Created=8, Modified=16, Compression=32,
    MappedRanges=64, Attributes=128
}
[Flags]
public enum VersionWarnings
{
    None=0, ReferenceGap=1, CurrentGap=2, ReferenceUnavailable=4, CurrentUnavailable=8,
    ReferenceAttribute=16, CurrentAttribute=32, ReferenceIdentity=64, CurrentIdentity=128
}

public sealed class VersionRow
{
    public Entry? Reference {get;}
    public Entry? Current {get;}
    public VersionResult Result {get;}
    public VersionFields Fields {get;}
    public VersionWarnings Warnings {get;}
    public Entry DisplayEntry=>Current??Reference!;
    public bool CanHash=>Reference?.Readable==true && Current?.Readable==true;
    public bool Attention=>Warnings!=VersionWarnings.None || Result!=VersionResult.SameFields;
    internal VersionRow(Entry? reference,Entry? current,VersionResult result,VersionFields fields,VersionWarnings warnings)
    {Reference=reference;Current=current;Result=result;Fields=fields;Warnings=warnings;}
}

public sealed record VersionTotals(int OnlyReference,int OnlyCurrent,int ChangedFields,int SameFields,
    int Inconclusive,int WithWarnings,int Attention)
{
    public int Paired=>ChangedFields+SameFields+Inconclusive;
    public int Count=>Paired+OnlyCurrent+OnlyReference;
    public int ReferenceCount=>Paired+OnlyReference;
    public int CurrentCount=>Paired+OnlyCurrent;
}

public sealed class VersionDiff
{
    public IReadOnlyList<VersionRow> Rows {get;}
    public VersionTotals Totals {get;}
    VersionDiff(List<VersionRow> rows,VersionTotals totals){Rows=rows.AsReadOnly();Totals=totals;}
    // Also cap logical work. A large attribute or extent list may be shared by many hard links.
    internal const int MaxRows=1_000_000;
    const long MaxWork=50_000_000;
    readonly record struct Folder(Entry? Reference,Entry? Current,VersionWarnings Gaps);

    internal static VersionDiff Run(Entry referenceRoot,Entry currentRoot,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        List<VersionRow> rows=[];
        Queue<Folder> pending=new();
        pending.Enqueue(new(referenceRoot,currentRoot,0));
        int[] counts=new int[5];
        int warnings=0,attention=0;
        long work=0;
        var byName=new Dictionary<string,Entry>(StringComparer.Ordinal);
        while(pending.TryDequeue(out var folder))
        {
            cancel.ThrowIfCancellationRequested();
            var a=folder.Reference?.Children??Array.Empty<Entry>();
            var b=folder.Current?.Children??Array.Empty<Entry>();
            var gaps=WithGaps(folder.Gaps,folder.Reference,folder.Current);
            if(Math.Max(a.Count,b.Count)>MaxRows-rows.Count)throw TooLarge();
            if(a.Count==0){foreach(var y in b)Add(null,y,gaps);continue;}
            if(b.Count==0){foreach(var x in a)Add(x,null,gaps);continue;}
            for(int i=0;i<a.Count;i++)
            {
                if((i&2047)==0)cancel.ThrowIfCancellationRequested();
                if(!byName.TryAdd(a[i].OriginalName,a[i]))
                    throw new InvalidDataException("对照目录中有未隔离的同名记录。");
            }
            foreach(var y in b)
            {
                byName.Remove(y.OriginalName,out var x);
                Add(x,y,gaps);
            }
            foreach(var x in byName.Values)Add(x,null,gaps);
            // Do not repeatedly clear a wide directory's hash table for tiny subsequent folders.
            if(a.Count>4096)byName=new(StringComparer.Ordinal);
            else byName.Clear();
        }
        cancel.ThrowIfCancellationRequested();
        return new(rows,new(counts[0],counts[1],counts[2],counts[3],counts[4],warnings,attention));

        void Add(Entry? a,Entry? b,VersionWarnings inherited)
        {
            if(rows.Count>=MaxRows)throw TooLarge();
            if((rows.Count&2047)==0)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new("对照目录字段",rows.Count));
            }
            var issues=WithGaps(inherited,a,b);
            if(a?.NeedsNameReview==true)issues|=VersionWarnings.ReferenceIdentity;
            if(b?.NeedsNameReview==true)issues|=VersionWarnings.CurrentIdentity;
            Check(a,VersionWarnings.ReferenceUnavailable,VersionWarnings.ReferenceAttribute,ref issues);
            Check(b,VersionWarnings.CurrentUnavailable,VersionWarnings.CurrentAttribute,ref issues);
            VersionFields fields=0;
            VersionResult result;
            if(a==null)result=VersionResult.OnlyCurrent;
            else if(b==null)result=VersionResult.OnlyReference;
            else if(!Known(a)||!Known(b))result=VersionResult.Inconclusive;
            else
            {
                if(a.ObjectId!=b.ObjectId)fields|=VersionFields.ObjectId;
                if(a.Kind!=b.Kind)fields|=VersionFields.Kind;
                if(a.Length!=b.Length)fields|=VersionFields.Length;
                if(a.CreatedUtc!=b.CreatedUtc)fields|=VersionFields.Created;
                if(a.ModifiedUtc!=b.ModifiedUtc)fields|=VersionFields.Modified;
                if(a.UsesCompression!=b.UsesCompression)fields|=VersionFields.Compression;
                if(!SameLayout(a.Data,b.Data))fields|=VersionFields.MappedRanges;
                if(!SameAttributes(a.Attributes,b.Attributes))fields|=VersionFields.Attributes;
                result=fields!=0?VersionResult.ChangedFields:
                    issues!=0?VersionResult.Inconclusive:VersionResult.SameFields;
            }
            var row=new VersionRow(a,b,result,fields,issues);
            rows.Add(row);
            counts[(int)result]++;
            if(issues!=0)warnings++;
            if(row.Attention)attention++;
            if(a?.IsFolder==true || b?.IsFolder==true)pending.Enqueue(new(a,b,issues&GapFlags));
        }

        void Spend(int items)
        {
            work+=items;
            if(work>MaxWork)throw TooLarge();
        }

        void Check(Entry? e,VersionWarnings bad,VersionWarnings attr,ref VersionWarnings issues)
        {
            if(e==null)return;
            if(!e.IsFolder && !e.Readable || e.Problem!=null)issues|=bad;
            if(e.Attributes.Count==0)return;
            Spend(e.Attributes.Count);
            for(int i=0;i<e.Attributes.Count;i++)
                if(!e.Attributes[i].Readable){issues|=attr;break;}
        }

        bool SameLayout(Content? a,Content? b)
        {
            if(a==null || b==null)return true; // unavailable is handled separately
            return SameParts(a.Mapping,b.Mapping) && SameParts(a.HeaderMapping,b.HeaderMapping);
        }

        bool SameParts(ExtentData? x,ExtentData? y)
        {
            if(x==null || y==null)return x==y;
            if(x.Parts.Length!=y.Parts.Length)return false;
            Spend(x.Parts.Length);
            for(int i=0;i<x.Parts.Length;i++)
            {
                if(i>0 && (i&4095)==0)cancel.ThrowIfCancellationRequested();
                if(x.Parts[i]!=y.Parts[i])return false;
            }
            return true;
        }

        // FileTree presents resource first, then ordinal name order. Values are deliberately not read.
        bool SameAttributes(IReadOnlyList<MacAttribute> a,IReadOnlyList<MacAttribute> b)
        {
            if(a.Count!=b.Count)return false;
            for(int i=0;i<a.Count;i++)
            {
                if(i>0 && (i&2047)==0)cancel.ThrowIfCancellationRequested();
                if(a[i].Name!=b[i].Name || a[i].Length!=b[i].Length || !SameLayout(a[i].Data,b[i].Data))return false;
            }
            return true;
        }
    }

    static bool Known(Entry e)=>e.Kind is not (EntryKind.Missing or EntryKind.Ambiguous);
    static NotSupportedException TooLarge()=>new("目录或映射记录过多，已停止本次对照。没有返回不完整的结果。");
    const VersionWarnings GapFlags=VersionWarnings.ReferenceGap|VersionWarnings.CurrentGap;
    static VersionWarnings WithGaps(VersionWarnings gaps,Entry? a,Entry? b)
    {
        if(a?.MissingBranches>0)gaps|=VersionWarnings.ReferenceGap;
        if(b?.MissingBranches>0)gaps|=VersionWarnings.CurrentGap;
        return gaps;
    }
}
