using Microsoft.Win32.SafeHandles;
namespace Apfs.Core;

// Never open a member until its parent directory and all ancestors are pinned.
// Directory inventory is not sufficient to establish file identity.
internal sealed class BundleMember:ISource
{
    readonly SafeFileHandle handle;
    readonly LocalStamp stamp;
    internal string Name {get;}
    public long Length=>stamp.Length;

    internal BundleMember(string name,SafeFileHandle opened,LocalStamp? expected=null)
    {
        try
        {
            Name=name;
            handle=opened;
            stamp=WindowsInput.Stamp(handle,false);
            if(expected is {} prior && prior!=stamp)
                throw new IOException("当前分片的身份、长度或时间与打开稀疏包时不一致。");
        }
        catch{opened.Dispose();throw;}
    }
    internal void Check()
    {
        if(stamp!=WindowsInput.Stamp(handle,false))
            throw new IOException("稀疏包成员已更改，已停止读取。");
    }
    internal BundleLayout Parse()
    {
        if(Length is <=0 or >BundleLayout.PlistLimit)throw new InvalidDataException("稀疏包配置大小超出范围。");
        var contents=new byte[(int)Length];
        Read(0,contents);
        Check();
        return BundleLayout.Parse(contents);
    }
    public void Read(long offset,Span<byte> destination)
    {
        Bounds.Require(Length,offset,destination.Length);
        while(!destination.IsEmpty)
        {
            int n=RandomAccess.Read(handle,destination,offset);
            if(n==0)throw new EndOfStreamException("已登记的稀疏包分片意外结束，不能填零。");
            destination=destination[n..];
            offset+=n;
        }
    }
    public void Dispose()=>handle.Dispose();
}

// No bytes are cached across passes. Keep only a small set of file handles,
// and never retain a handle after its stamp diverges from the original entry.
// All operations on this class are serialized by SparseBundle.
internal sealed class BandFiles(string folder):IDisposable
{
    const int Capacity=64;
    readonly LinkedList<(long Index,BundleMember File)> recent=[];
    readonly Dictionary<long,LinkedListNode<(long Index,BundleMember File)>> open=[];
    internal int Count=>open.Count;

    internal BundleMember Get(BandRow band)
    {
        if(open.TryGetValue(band.Number,out var hit))
        {
            recent.Remove(hit);
            recent.AddFirst(hit);
            return hit.Value.File;
        }
        if(open.Count>=Capacity)
        {
            var old=recent.Last!.Value;
            open.Remove(old.Index);
            recent.RemoveLast();
            old.File.Dispose();
        }
        string name=band.Name;
        var handle=WindowsInput.Open(Path.Combine(folder,name),false,exact:true)!;
        var file=new BundleMember("bands/"+name,handle,band.Stamp);
        try{open.Add(band.Number,recent.AddFirst((band.Number,file)));}
        catch{file.Dispose();throw;}
        return file;
    }
    internal void Check()
    {
        foreach(var current in recent)current.File.Check();
    }
    public void Dispose()
    {
        foreach(var current in recent)current.File.Dispose();
        open.Clear();
        recent.Clear();
    }
}
