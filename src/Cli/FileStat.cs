using Apfs.Core;
using Apfs.Export;
namespace Apfs.Cli;

internal static partial class Program
{
    static int Stat(Catalog catalog,Entry item)
    {
        int limit=(int)(opt.Number("limit")??250);
        Token.ThrowIfCancellationRequested();
        var m=item.Inode;
        var paths=item.FileNames;
        static object Value(InodeTime t)=>new{utc=t.IsoUtc,rawHex=t.RawHex,ticksUtc=t.Utc};
        static string Label(InodeTime t)=>t.IsoUtc??"未指定（原值为零）";
        var inode=m==null?null:new
        {
            created=Value(m.Created),modified=Value(m.Modified),changed=Value(m.Changed),accessed=Value(m.Accessed),
            m.Owner,m.Group,m.Permissions,m.ModeOctal,m.BsdFlags,m.WriteGeneration,m.LinkCount,m.ChildCount,
            rawCount=m.ReferenceCount
        };
        int shown=Math.Min(limit,paths.Count);
        Emit(new {type="stat",volume=catalog.Volume.Uuid,volumeXid=catalog.Volume.Xid,
                snapshot=catalog.Snapshot?.Xid,catalog.Partial,catalog.Historical,catalog.Quality,
                item.Path,item.OriginalPath,item.ObjectId,kind=item.Kind.ToString(),item.Readable,
                size=item.Kind==EntryKind.File?(long?)item.Length:null,item.Problem,item.IdentityNotice,item.MissingBranches,
                inode,item.VisibleNames,item.LinkCountDiffers,pathsShown=shown,truncated=shown<paths.Count},
            $"目录记录  {DirectoryIndex.Label(item.Path)}  ·  {catalog.Quality}  ·  卷版本 {catalog.Volume.Xid}");
        if(!opt.Json)
        {
            Console.WriteLine("原始路径  "+DirectoryIndex.Label(item.OriginalPath));
            Console.WriteLine($"对象编号  {item.ObjectId}  ·  {item.Kind}");
            if(m!=null)
            {
                Console.WriteLine($"创建时间  {Label(m.Created)}");
                Console.WriteLine($"内容修改  {Label(m.Modified)}");
                Console.WriteLine($"属性变更  {Label(m.Changed)}");
                Console.WriteLine($"最后访问  {Label(m.Accessed)}");
                Console.WriteLine($"Unix 模式  {m.ModeOctal}    UID {m.Owner}    GID {m.Group}    BSD 0x{m.BsdFlags:X8}    写入代数 {m.WriteGeneration}");
                if(item.IsFolder)Console.WriteLine($"直接子项  记录 {m.ChildCount?.ToString()??"未知"}    可见 {item.Children.Count}");
                if(item.Kind==EntryKind.File)
                {
                    Console.WriteLine($"硬链接  记录 {m.LinkCount?.ToString()??"未知"}    可见 {item.VisibleNames} 条路径");
                    if(item.LinkCountDiffers)Console.WriteLine("记录值和可见路径数不同。只列出已找到的名字。");
                    if(paths.Count>1)Console.WriteLine("下列路径在同一卷版本指向同一个对象。不能视为独立副本。");
                }
            }
            else Console.WriteLine("没有可确认的文件属性记录。");
            if(item.Problem!=null)Console.WriteLine(DirectoryIndex.Label(item.Problem));
            if(item.IdentityNotice!=null)Console.WriteLine(DirectoryIndex.Label(item.IdentityNotice));
            if(item.MissingBranches>0)Console.WriteLine($"目录中已定位 {item.MissingBranches} 个缺失分支。");
        }
        for(int i=0;i<shown;i++)
        {
            Token.ThrowIfCancellationRequested();
            var e=paths[i];
            Emit(new {type="fileName",e.ObjectId,e.Path,e.OriginalPath,e.IdentityNotice,selected=e==item},
                (e==item?"* ":"  ")+DirectoryIndex.Label(e.Path)+(e!=item && e.IdentityNotice!=null?"   "+DirectoryIndex.Label(e.IdentityNotice):""));
        }
        if(!opt.Json && shown<paths.Count)Console.WriteLine($"列出 {shown:N0} / {paths.Count:N0} 条路径。可调整 --limit。");
        return catalog.NeedsAttention || item.NeedsNameReview || item.Problem!=null || item.LinkCountDiffers || item.MissingBranches!=0?3:0;
    }
}
