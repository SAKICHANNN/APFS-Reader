using Apfs.Core;
namespace Apfs.Mount;

internal sealed partial class ReadOnlyFileSystem
{
    const string ResourceStream="AFP_Resource";

    // 只接受目录已确认可读的独立资源分支。外部压缩描述可能到首次读取时才验证，
    // 因此压缩文件一律只显示正文。其他属性的名称和值都不参与路径解析。
    static MacAttribute? IndependentFork(Entry e)=>
        e.Readable && !e.UsesCompression && e.Resource is {Readable:true} fork?fork:null;

    Entry? Resolve(string path,out MacAttribute? fork,out bool blockedFork)
    {
        fork=null;blockedFork=false;
        if(!resourceStreams)return catalog.Find(path);
        int colon=path.IndexOf(':');
        if(colon<0)return catalog.Find(path);
        // WinFsp 已去掉流类型后缀，枚举时也会自动补回。
        if(colon==0 || path[colon-1] is '\\' or '/' ||
            !path.AsSpan(colon+1).Equals(ResourceStream,StringComparison.OrdinalIgnoreCase))return null;
        var e=catalog.Find(path[..colon]);
        if(e==null)return null;
        fork=IndependentFork(e);
        // Keep the same absent-stream result. Only a known independent fork
        // can be refused. Storage for compressed data is never offered here.
        blockedFork=fork==null && e is {Readable:true,UsesCompression:false,Resource.Readable:false};
        return fork==null?null:e;
    }

    public override int GetStreamInfo(object node,object desc,IntPtr buffer,uint length,out uint count)
    {
        count=0;
        if(!resourceStreams)return STATUS_INVALID_DEVICE_REQUEST;
        if(catalog.Faulted || ((Entry)node).Parent!=null && !Current())return STATUS_DEVICE_NOT_CONNECTED;
        return base.GetStreamInfo(node,desc,buffer,length,out count);
    }

    public override bool GetStreamEntry(object node,object desc,ref object context,out string name,
        out ulong size,out ulong allocation)
    {
        name=null!;size=allocation=0;
        if(!resourceStreams || node is not Entry {Kind:EntryKind.File} e)return false;
        MacAttribute? fork=null;
        if(context==null){name="";context=1;}
        else if(context is 1 && (fork=IndependentFork(e))!=null){name=ResourceStream;context=2;}
        else return false;
        var info=Describe(e,fork);
        size=info.FileSize;allocation=info.AllocationSize;
        return true;
    }
}
