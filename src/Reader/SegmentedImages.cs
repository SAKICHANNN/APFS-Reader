using Apfs.Core;

namespace Apfs.Reader;

public sealed partial class Session
{
    public const int MaxImageSegments=UdifSource.MaxSegments;

    /// Paths in validated segment order. Never enumerate siblings or infer a missing part from a name.
    public IReadOnlyList<string> SegmentFiles {get;private init;}=Array.Empty<string>();

    /// File pickers may return files in selection order. CLI callers supply the exact segment order.
    /// In either case a second pass validates the complete group before a container is inspected.
    public static Session SegmentedImage(IReadOnlyList<string> paths,CancellationToken cancel=default,
        bool useRecordedOrder=false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancel.ThrowIfCancellationRequested();
        int count=paths.Count;
        if(count is <2 or >MaxImageSegments)
            throw new ArgumentException($"请选择同一套分段 DMG 的全部文件，共 2 至 {MaxImageSegments} 段。");
        var selected=new string[count];
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            string path=paths[i];
            if(string.IsNullOrWhiteSpace(path))throw new ArgumentException("没有提供分段镜像路径。");
            string full=WindowsNames.FullLocalPath(path,file:true);
            if(full.Contains(@".sparsebundle\",StringComparison.OrdinalIgnoreCase) ||
                full.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("不能将稀疏包或它的成员当作分段 DMG。请单独打开整个稀疏包。");
            if(!names.Add(full))throw new InvalidDataException("同一个分段文件已被多次选择。");
            selected[i]=full;
        }

        var parts=new ImageSource[count];
        var opened=new List<ImageSource>(count);
        UdifSource? joined=null;
        try
        {
            for(int i=0;i<count;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var file=new ImageSource(selected[i],cancel);
                opened.Add(file);
                int slot=useRecordedOrder?UdifSource.SegmentNumber(file,count,cancel)-1:i;
                if((uint)slot>=(uint)count || parts[slot]!=null)
                    throw new InvalidDataException("分段镜像的段号无效或重复。请只选择同一组的全部文件。");
                parts[slot]=file;
            }
            var files=Array.AsReadOnly(Array.ConvertAll(parts,part=>part.PathName));
            joined=UdifSource.OpenSegments(parts,cancel);
            cancel.ThrowIfCancellationRequested();
            var session=new Session(joined,Path.GetFileName(files[0])+$"  ·  {count} 段",files[0]){SegmentFiles=files};
            // Until returned, the joined source below is still owned here.
            // This session has no device or bundle event subscriptions.
            cancel.ThrowIfCancellationRequested();
            return session;
        }
        catch
        {
            if(joined!=null)joined.Dispose();
            else foreach(var file in opened)file.Dispose();
            throw;
        }
    }
}
