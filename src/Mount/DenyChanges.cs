using System.Security.AccessControl;
using Info=Fsp.Interop.FileInfo;
using Vol=Fsp.Interop.VolumeInfo;
namespace Apfs.Mount;

// A write request is never translated into a call on ISource, even if sent by
// a client which already holds a read handle or has special Windows privileges.
internal sealed partial class ReadOnlyFileSystem
{
    public override int SetVolumeLabel(string label,out Vol info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int Create(string path,uint options,uint access,uint attrs,byte[] sd,ulong allocation,
        out object node,out object desc,out Info info,out string name)
    {node=desc=null!;info=default;name=null!;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int CreateEx(string path,uint options,uint access,uint attrs,byte[] sd,ulong allocation,IntPtr extra,
        uint extraLength,bool reparse,out object node,out object desc,out Info info,out string name)
    {node=desc=null!;info=default;name=null!;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int Overwrite(object node,object desc,uint attrs,bool replace,ulong allocation,out Info info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int OverwriteEx(object node,object desc,uint attrs,bool replace,ulong allocation,IntPtr ea,uint length,out Info info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int Write(object node,object desc,IntPtr buffer,ulong offset,uint length,bool end,bool constrained,
        out uint transferred,out Info info)
    {transferred=0;info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int SetBasicInfo(object node,object desc,uint attrs,ulong created,ulong accessed,ulong written,
        ulong changed,out Info info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int SetFileSize(object node,object desc,ulong size,bool allocation,out Info info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int CanDelete(object node,object desc,string path)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int SetDelete(object node,object desc,string path,bool delete)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int Rename(object node,object desc,string path,string target,bool replace)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int SetSecurity(object node,object desc,AccessControlSections sections,byte[] sd)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int SetReparsePoint(object node,object desc,string name,byte[] data)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int DeleteReparsePoint(object node,object desc,string name,byte[] data)=>STATUS_MEDIA_WRITE_PROTECTED;
    public override int SetEa(object node,object desc,IntPtr ea,uint length,out Info info)
    {info=default;return STATUS_MEDIA_WRITE_PROTECTED;}
    public override int SetEaEntry(object node,object desc,ref object context,string name,byte[] value,bool needEa)
        =>STATUS_MEDIA_WRITE_PROTECTED;
    public override int Control(object node,object desc,uint code,IntPtr input,uint inSize,IntPtr output,uint outSize,out uint n)
    {n=0;return STATUS_INVALID_DEVICE_REQUEST;}
    public override int Flush(object node,object desc,out Info info)
    {info=node is Apfs.Core.Entry e?Describe(e,(desc as ReadHandle)?.Fork):default;return STATUS_SUCCESS;}
}
