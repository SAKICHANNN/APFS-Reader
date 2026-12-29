using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Cli;

internal static partial class Program
{
    static int SaveIndex(Session session,IProgress<ScanProgress> reporter)
    {
        var output=Path.GetFullPath(opt.Get("to")!);
        var saved=session.SaveIndex(output,reporter,Token);
        Emit(new {type="index",saved,metadataOnly=true},
            $"已保存 {saved.Totals.Entries:N0} 项目录信息。清单不含文件正文。  {saved.Path}");
        if(!opt.Json)Console.WriteLine("目录文件 SHA-256  "+saved.Sha256);
        return saved.Origin.Partial||saved.Origin.Historical?3:0;
    }

    static int BrowseIndex()
    {
        var reporter=new Throttle<ScanProgress>(p=>$"{p.Step}  {p.Count/(double)(p.Total??1):P1}");
        var index=DirectoryIndex.Open(opt.Get("index")!,opt.Get("expected"),Token,reporter);
        var origin=index.Origin;
        var root=opt.Paths.Count==0?index.Root:PathLookup.For(index,opt.LookupMode,Token)(opt.Paths[0])
            ??throw new FileNotFoundException("离线目录里没有列出该路径。");
        var find=opt.Get("find");
        bool recursive=opt.Has("recursive")||find!=null;
        var kind=Enum.Parse<IndexFilter>(opt.Get("kind")??"all",true);
        int limit=(int)(opt.Number("limit")??250);
        if(!root.Folder && (recursive||opt.Has("kind")))
            throw new ArgumentException("只查看单个文件时，请去掉筛选和递归参数。");
        Emit(new {type="indexBegin",index.Origin,index.Totals,index.Sha256,index.Pinned,index.Length,
                folder=root.VirtualPath,limit,recursive,kind=kind.ToString(),find,metadataOnly=true},
            $"离线目录  {DirectoryIndex.Label(origin.VolumeName)}  版本 {origin.VolumeXid}   "+
            $"{index.Totals.Entries:N0} 项  ·  仅目录信息，不含文件正文");
        if(!opt.Json)
        {
            Console.WriteLine(origin.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")+"  "+
                (index.Pinned?"已对照外部摘要":"已核对内部结构，未对照外部摘要")+"   "+index.Sha256);
            Console.WriteLine($"按后缀分类   图片 {index.Totals.Images:N0}   视频 {index.Totals.Videos:N0}   "+
                $"需留意 {index.Totals.Issues:N0}   未关联到目录 {origin.UnreachableFiles:N0}");
            if(origin.Historical||origin.Partial)
                Console.WriteLine("此清单来自历史或受限目录，可能有缺失。未列出不能证明已删除。");
        }
        IEnumerable<IndexRow> query=root.Folder?index.Browse(root,recursive,kind,find,Token):[root];
        int count=0,shown=0;
        foreach(var row in query)
        {
            count++;
            if(shown>=limit)continue;
            string info=row.Folder?"目录":row.WithLayout?"有映射":row.Kind==EntryKind.Ambiguous?"路径冲突":"需留意";
            string notice=row.IdentityNotice is {} message?"  名称待核对  "+DirectoryIndex.Label(message):"";
            string bytes=row.Length?.ToString("N0")??"—";
            Emit(new {type="indexItem",row.Number,path=row.VirtualPath,originalPath=row.OriginalPath,row.ObjectId,
                    kind=row.Kind.ToString(),group=row.Group.ToString(),row.Length,row.CreatedUtc,row.ModifiedUtc,
                    row.WithLayout,row.Compressed,row.Resource,row.Attributes,row.UnavailableAttributes,
                    allocation=row.Allocation?.ToString(),row.Children,row.MissingBranches,row.ReportedChildren,
                    row.Problem,row.IdentityNotice,row.Alias,row.Issue},
                $"{(row.Issue?"!":" ")} {info,-4} {bytes,16}  {DirectoryIndex.Label(row.VirtualPath)}{notice}");
            shown++;
        }
        Emit(new {type="indexEnd",count,shown,truncated=count>shown},
            $"范围内 {count:N0} 项，已列出 {shown:N0} 项。"+(count>shown?"可调整 --limit。":""));
        return origin.Historical||origin.Partial?3:0;
    }
}
