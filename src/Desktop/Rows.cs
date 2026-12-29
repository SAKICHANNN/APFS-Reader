using Apfs.Core;
using Apfs.Reader;
using System.Text;
using System.ComponentModel;
namespace Apfs.Desktop;

internal enum TypeFilterKind { All, Images, Videos, Audio, Documents, Folders, Issues, Aliases, Gaps, MultipleNames, LinkCounts, Identity, Conflicts }
internal sealed class FileRow(Entry entry)
{
    public Entry Entry=>entry;
    public string Name=>entry.Name;
    public string Folder=>entry.Parent?.Path??@"\";
    // Keep the catalog keys above for search and ordering, including the
    // pre-sorted single-directory fast path. Escapes are never lookup keys.
    public string DisplayName=>IndexPathText.Display(Name);
    public string DisplayFolder=>IndexPathText.Display(Folder);
    public string Size=>entry.IsFolder||entry.Kind!=EntryKind.File || !entry.Readable && entry.Length==0?"—":Display.Size(entry.Length);
    public string Date=>Display.Stamp(entry.ModifiedUtc);
    static bool Conflict(Entry e)=>e.Allocation is AllocationCheck.Conflict or AllocationCheck.IndexOverlap ||
        e.Attributes.Count>0 && e.Attributes.Any(a=>a.Allocation is AllocationCheck.Conflict or AllocationCheck.IndexOverlap);
    public string State=>entry.Allocation==AllocationCheck.IndexOverlap?BrowserText.IndexOverlap:
        entry.Allocation==AllocationCheck.Conflict?BrowserText.Conflict:Conflict(entry)?BrowserText.ExtraConflict:entry.Problem!=null?entry.Kind switch
    {
        EntryKind.SymbolicLink=>BrowserText.LinkSkipped,EntryKind.Special=>BrowserText.Special,EntryKind.Missing=>BrowserText.Missing,
        EntryKind.Ambiguous=>BrowserText.Ambiguous,_=>BrowserText.Unreadable
    }:entry.IdentityNotice!=null?BrowserText.IdentityCheck:entry.MissingBranches>0?BrowserText.FolderGaps:entry.Resource!=null?entry.Length==0?BrowserText.OnlyFork:BrowserText.HasFork:
        entry.LinkCountDiffers?BrowserText.DifferentLinks:entry.VisibleNames>1?BrowserText.Aliases(entry.VisibleNames):
        entry.Renamed?BrowserText.Renamed:entry.IsFolder?BrowserText.Folder:entry.Length==0 && entry.Attributes.Count>0?BrowserText.HasAttributes:BrowserText.ContentStatus(entry.Status);
    public string Note=>entry.Problem??entry.IdentityNotice??(Conflict(entry)?BrowserText.ConflictInfo:
        entry.MissingBranches>0?Display.Gap(entry):entry.Resource!=null?
        BrowserText.ForkInfo:entry.Renamed?BrowserText.OriginalName+IndexPathText.Original(entry.OriginalName):
        entry.LinkCountDiffers?BrowserText.LinkInfo:
        entry.VisibleNames>1?BrowserText.AliasInfo:
        entry.IsFolder?BrowserText.ChildCount(entry.Children.Count):BrowserText.ReadableInfo);
    public string Hint=>IndexPathText.Display(entry.Path)+(entry.Renamed?BrowserText.NameHint+IndexPathText.Original(entry.OriginalName):"");
    public string StateColor=>entry.Problem!=null||entry.IdentityNotice!=null||entry.MissingBranches>0||Conflict(entry)||entry.LinkCountDiffers?
        "#985114":entry.Renamed||entry.VisibleNames>1?"#345FC3":"#586B85";
    public string Icon=>Glyph(entry.Kind,entry.Problem!=null,Category(entry));
    public string Color=>Tint(entry.Problem!=null,Category(entry));
    internal static string Glyph(EntryKind kind,bool problem,TypeFilterKind category)=>problem?kind==EntryKind.SymbolicLink?"\uE71B":"\uE7BA":category switch
    {
        TypeFilterKind.Folders=>"\uE8B7",TypeFilterKind.Images=>"\uEB9F",TypeFilterKind.Videos=>"\uE714",
        TypeFilterKind.Audio=>"\uE8D6",TypeFilterKind.Documents=>"\uE8A5",_=>"\uE7C3"
    };
    internal static string Tint(bool problem,TypeFilterKind category)=>problem?"#B96316":category switch
    {
        TypeFilterKind.Folders=>"#BE7E10",TypeFilterKind.Images=>"#138473",TypeFilterKind.Videos=>"#805BC4",
        TypeFilterKind.Documents=>"#336CD4",TypeFilterKind.Audio=>"#AC5B89",_=>"#6D83A0"
    };
    internal static TypeFilterKind Category(Entry item)=>Category(item.IsFolder,item.Name);
    internal static TypeFilterKind Category(bool folder,string name)
    {
        if(folder)return TypeFilterKind.Folders;
        return FileKinds.Classify(name) switch
        {
            FileGroup.Images=>TypeFilterKind.Images,FileGroup.Videos=>TypeFilterKind.Videos,
            FileGroup.Audio=>TypeFilterKind.Audio,FileGroup.Documents=>TypeFilterKind.Documents,
            _=>TypeFilterKind.All
        };
    }

    public static List<FileRow> List(Catalog catalog,Entry folder,string phrase,TypeFilterKind filter,string sort,
        ListSortDirection direction,CancellationToken cancel,bool entireVolume=true)
    {
        phrase=phrase.Trim().Normalize(NormalizationForm.FormC).Replace('/','\\');
        bool global=entireVolume && (phrase.Length>0 || filter!=TypeFilterKind.All);
        bool fullPath=phrase.Contains('\\');
        var matches=global?new List<FileRow>():new List<FileRow>(folder.Children.Count);
        var source=global?catalog.Root.Descendants():folder.Children;
        int n=0,folders=0;
        foreach(var e in source)
        {
            if((n++&255)==0)cancel.ThrowIfCancellationRequested();
            if(filter switch
            {
                TypeFilterKind.All=>false,TypeFilterKind.Issues=>e.Problem==null,TypeFilterKind.Aliases=>!e.Renamed,
                TypeFilterKind.Gaps=>e.MissingBranches==0,
                TypeFilterKind.MultipleNames=>e.VisibleNames<=1,
                TypeFilterKind.LinkCounts=>!e.LinkCountDiffers,
                TypeFilterKind.Identity=>!e.NeedsNameReview,
                TypeFilterKind.Conflicts=>!Conflict(e),
                _=>Category(e)!=filter
            })continue;
            if(phrase.Length>0 && !(fullPath?e.Path:e.Name).Contains(phrase,StringComparison.OrdinalIgnoreCase) &&
                !(e.Renamed && e.OriginalName.Normalize(NormalizationForm.FormC).Contains(phrase,StringComparison.OrdinalIgnoreCase)))continue;
            if(e.IsFolder)folders++;
            matches.Add(new(e));
        }
        if(matches.Count>1)
        {
            cancel.ThrowIfCancellationRequested();
            // Every folder is populated in OrdinalIgnoreCase name order and
            // traversed as a contiguous group. A filtered subsequence from
            // one folder already has the desired order within both groups.
            if(sort is "Name" or "Folder" && matches[0].Entry.Parent==matches[^1].Entry.Parent)
            {
                if(direction==ListSortDirection.Descending)matches.Reverse();
                if(folders==0 || folders==matches.Count)return matches;
                var grouped=new List<FileRow>(matches.Count);
                foreach(bool wantFolder in new[]{true,false})
                {
                    foreach(var row in matches)
                    {
                        if((n++&1023)==0)cancel.ThrowIfCancellationRequested();
                        if(row.Entry.IsFolder==wantFolder)grouped.Add(row);
                    }
                }
                return grouped;
            }
            Sort(matches,sort,direction,cancel);
        }
        return matches;
    }

    public static void Sort(List<FileRow> matches,string sort,ListSortDirection direction,CancellationToken cancel)
    {
        var cmp=StringComparer.OrdinalIgnoreCase;
        int order=direction==ListSortDirection.Ascending?1:-1;
        int compareCount=0;
        try
        {
            matches.Sort((l,r)=>
            {
                if((++compareCount&8191)==0)cancel.ThrowIfCancellationRequested();
                if(l.Entry.IsFolder!=r.Entry.IsFolder)return l.Entry.IsFolder?-1:1;
                int diff=sort switch
                {
                    "Size"=>l.Entry.Length.CompareTo(r.Entry.Length),
                    "Date"=>Nullable.Compare(l.Entry.ModifiedUtc,r.Entry.ModifiedUtc),
                    "State"=>cmp.Compare(l.State,r.State),"Folder"=>cmp.Compare(l.Folder,r.Folder),
                    _=>cmp.Compare(l.Name,r.Name)
                };
                if(diff==0)diff=cmp.Compare(l.Name,r.Name);
                if(diff==0)diff=cmp.Compare(l.Folder,r.Folder);
                return Math.Sign(diff)*order;
            });
        }
        catch(InvalidOperationException)when(cancel.IsCancellationRequested){throw new OperationCanceledException(cancel);}
    }
}
