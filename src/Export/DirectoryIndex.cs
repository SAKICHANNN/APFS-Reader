using Apfs.Core;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Apfs.Export;

/// A directory listing is an observation, not a new APFS source or a backup.
/// It never contains a device path, an extent map, attribute values, or data forks.
public sealed record IndexOrigin(string Format,int Version,DateTime SavedUtc,Guid? Container,Guid Volume,
    string VolumeName,ulong VolumeXid,ulong? Checkpoint,ulong? Snapshot,bool Historical,bool Partial,
    int UnreachableFiles,int IndependentCandidates,bool? SpaceConsistent,string? ImageFormat,long? ZeroBytes);

public sealed record IndexTotals(int Entries,int Folders,int Files,int WithLayout,long LayoutBytes,int Issues,
    int GapFolders,int MissingBranches,int Aliases,int Images,int Videos,int Audio,int Documents);
public sealed record SavedIndex(string Path,long Length,string Sha256,IndexOrigin Origin,IndexTotals Totals);
public enum IndexFilter { All,Images,Videos,Audio,Documents,Folders,Issues,Aliases,Gaps,Conflicts,Files }

internal sealed record IndexRecord(int Number,int Parent,ulong ObjectId,string Name,string? Original,EntryKind Kind,
    long? Length,DateTime? CreatedUtc,DateTime? ModifiedUtc,int Children,int MissingBranches,int? ReportedChildren,
    bool WithLayout,bool Compressed,int Attributes,bool Resource,int UnavailableAttributes,AllocationCheck? Allocation,string? Problem)
{
    // Absent on ordinary rows, including every v1 row. An explicit null must
    // not make an undeclared extension look like an absent property.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? IdentityNotice {get;init=>field=value??throw new JsonException();}
}

public sealed class IndexRow
{
    internal readonly IndexRecord Record;
    internal int FirstChild {get;set;}=-1;
    internal int Depth {get;}
    internal int PathChars {get;}
    internal int OriginalChars {get;}
    public IndexRow? Parent {get;}
    public int Number=>Record.Number;
    public ulong ObjectId=>Record.ObjectId;
    public string Name=>Record.Name;
    public string OriginalName=>Record.Original??Name;
    public EntryKind Kind=>Record.Kind;
    public bool Folder=>Kind==EntryKind.Folder;
    public bool Alias=>Record.Original!=null;
    public int Children=>Record.Children;
    public int MissingBranches=>Record.MissingBranches;
    public int? ReportedChildren=>Record.ReportedChildren;
    public DateTime? CreatedUtc=>Record.CreatedUtc;
    public DateTime? ModifiedUtc=>Record.ModifiedUtc;
    public long? Length=>Record.Length;
    public bool WithLayout=>Record.WithLayout;
    public bool Compressed=>Record.Compressed;
    public int Attributes=>Record.Attributes;
    public bool Resource=>Record.Resource;
    public int UnavailableAttributes=>Record.UnavailableAttributes;
    public AllocationCheck? Allocation=>Record.Allocation;
    public string? Problem=>Record.Problem;
    public string? IdentityNotice=>Record.IdentityNotice;
    public bool Conflict=>Allocation is AllocationCheck.Conflict or AllocationCheck.IndexOverlap;
    public bool Issue=>Problem!=null || IdentityNotice!=null || Conflict || MissingBranches!=0 || UnavailableAttributes!=0;
    public FileGroup Group=>Kind==EntryKind.File?FileKinds.Classify(Name):FileGroup.Other;
    public string VirtualPath=>BuildPath(false);
    public string OriginalPath=>BuildPath(true);

    internal IndexRow(IndexRecord record,IndexRow? parent)
    {
        Record=record;
        Parent=parent;
        Depth=parent==null?0:parent.Depth+1;
        PathChars=(parent?.Depth>0?parent.PathChars:0)+1+Name.Length;
        OriginalChars=(parent?.Depth>0?parent.OriginalChars:0)+1+OriginalName.Length;
    }
    // Never combine imported names with a host path. A backslash is a literal
    // character in an APFS component, not a separator in the original-name view.
    string BuildPath(bool original)
    {
        if(Parent==null)return original?"/":@"\";
        return string.Create(original?OriginalChars:PathChars,(this,original),static (dest,context)=>
        {
            var (entry,raw)=context;
            for(var e=entry;e.Parent!=null;e=e.Parent)
            {
                string part=raw?e.OriginalName:e.Name;
                part.AsSpan().CopyTo(dest[^part.Length..]);
                dest=dest[..^part.Length];
                dest[^1]=raw?'/':'\\';
                dest=dest[..^1];
            }
        });
    }
    public bool Matches(IndexFilter filter)=>filter switch
    {
        IndexFilter.All=>true,IndexFilter.Images=>Group==FileGroup.Images,IndexFilter.Videos=>Group==FileGroup.Videos,
        IndexFilter.Audio=>Group==FileGroup.Audio,IndexFilter.Documents=>Group==FileGroup.Documents,
        IndexFilter.Folders=>Folder,IndexFilter.Files=>Kind==EntryKind.File,IndexFilter.Issues=>Issue,
        IndexFilter.Aliases=>Alias,IndexFilter.Gaps=>MissingBranches>0,IndexFilter.Conflicts=>Conflict,
        _=>throw new ArgumentOutOfRangeException(nameof(filter))
    };
}

public sealed partial class DirectoryIndex
{
    readonly IndexRow[] rows;
    public IndexRow Root=>rows[0];
    public IndexOrigin Origin {get;}
    public IndexTotals Totals {get;}
    public string Sha256 {get;}
    public long Length {get;}
    public bool Pinned {get;}

    DirectoryIndex(IndexRow[] rows,IndexOrigin origin,IndexTotals totals,string sha256,long length,bool pinned)
    {
        this.rows=rows;
        Origin=origin;Totals=totals;Sha256=sha256;Length=length;Pinned=pinned;
    }
    public IndexRow this[int number]=>rows[number];

    public IndexRow? Find(string path)
    {
        var item=Root;
        if(path.Length>MaxPath)throw new ArgumentException("目录路径过长。");
        ReadOnlySpan<char> remaining=path.AsSpan().Trim(@"\/");
        if(remaining.IsEmpty)return item;
        foreach(var range in remaining.SplitAny(@"\/"))
        {
            var part=remaining[range];
            if(!item.Folder || part.IsEmpty || part is "." or ".." || part.Contains(':'))return null;
            int left=item.FirstChild,right=left+item.Children-1;
            bool found=false;
            while(left<=right)
            {
                int mid=left+(right-left)/2;
                var row=rows[mid];
                int diff=part.CompareTo(row.Name.AsSpan(),StringComparison.OrdinalIgnoreCase);
                if(diff<0)right=mid-1;
                else if(diff>0)left=mid+1;
                else{item=row;found=true;break;}
            }
            if(!found)return null;
        }
        return item;
    }
    public IEnumerable<IndexRow> Browse(IndexRow folder,bool recursive=false,IndexFilter filter=IndexFilter.All,
        string? query=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(!folder.Folder || (uint)folder.Number>=(uint)rows.Length || !ReferenceEquals(folder,rows[folder.Number]))
            throw new ArgumentException("请选择此离线目录中的文件夹。");
        if(!Enum.IsDefined(filter))throw new ArgumentOutOfRangeException(nameof(filter));
        string term=(query??"").Trim().Normalize();
        if(term.Length>1024)throw new ArgumentException("查询文字过长。");
        bool paths=term.Contains('\\')||term.Contains('/');
        if(paths)term=term.Replace('/','\\');
        // Siblings are contiguous. An entire generation of the requested subtree
        // is also contiguous in the breadth-first format, even below the root.
        int first=folder.FirstChild,last=first+folder.Children;
        while(first>=0)
        {
            int next=-1,width=0;
            for(int i=first;i<last;i++)
            {
                if((i&255)==0)cancel.ThrowIfCancellationRequested();
                var row=rows[i];
                if(recursive && row.Children>0)
                {
                    if(next<0)next=row.FirstChild;
                    width+=row.Children;
                }
                if(!row.Matches(filter))continue;
                if(term.Length>0 && !(paths?row.VirtualPath:row.Name).Contains(term,StringComparison.OrdinalIgnoreCase) &&
                    !(row.Alias && row.OriginalName.Normalize().Contains(term,StringComparison.OrdinalIgnoreCase)))continue;
                yield return row;
            }
            first=next;last=next+width;
        }
        cancel.ThrowIfCancellationRequested();
    }
}
