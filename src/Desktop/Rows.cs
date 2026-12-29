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
    public string State=>entry.Allocation==AllocationCheck.IndexOverlap?"跨版本区段冲突":
        entry.Allocation==AllocationCheck.Conflict?"分配冲突":Conflict(entry)?"附加数据冲突":entry.Problem!=null?entry.Kind switch
    {
        EntryKind.SymbolicLink=>"链接未跟随",EntryKind.Special=>"特殊文件",EntryKind.Missing=>"记录缺失",
        EntryKind.Ambiguous=>"路径冲突",_=>"不可读取"
    }:entry.IdentityNotice!=null?"名称待核对":entry.MissingBranches>0?"目录有缺口":entry.Resource!=null?entry.Length==0?"仅资源分支":"含资源分支":
        entry.LinkCountDiffers?"链接数不同":entry.VisibleNames>1?$"同一对象 · {entry.VisibleNames:N0} 路径":
        entry.Renamed?"已转换名称":entry.IsFolder?"文件夹":entry.Length==0 && entry.Attributes.Count>0?"含扩展属性":entry.Status;
    public string Note=>entry.Problem??entry.IdentityNotice??(Conflict(entry)?"部分附加数据使用的块被标为空闲。主数据仍可单独读取。":
        entry.MissingBranches>0?Display.Gap(entry):entry.Resource!=null?
        "独立资源分支不在文件正文内。使用「校验复制」可单独保存。":entry.Renamed?"原名  "+IndexPathText.Original(entry.OriginalName):
        entry.LinkCountDiffers?"记录的链接数与当前可见路径数不同，详情见「路径与标识」。":
        entry.VisibleNames>1?"同一文件的多个名字不能当成独立副本。双击可查看所有可见路径。":
        entry.IsFolder?$"{entry.Children.Count:N0} 个子项":"文件布局可读取，内容完整性需另行校验。");
    public string Hint=>IndexPathText.Display(entry.Path)+(entry.Renamed?"\n原名  "+IndexPathText.Original(entry.OriginalName):"");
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
