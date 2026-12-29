using System.Buffers;
using System.Runtime.InteropServices;
using Info=Fsp.Interop.FileInfo;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Mount;

internal sealed partial class WorkspaceFileSystem
{
    public override int Read(object node,object desc,IntPtr buffer,ulong offset,uint length,out uint transferred)
    {
        transferred=0;
        lock(gate)
        {
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var n=(Node)node;
            if(n.Folder)return STATUS_FILE_IS_A_DIRECTORY;
            if(length==0)return STATUS_SUCCESS;
            if(offset>=(ulong)n.Length)return STATUS_END_OF_FILE;
            if(buffer==IntPtr.Zero || length>int.MaxValue)return STATUS_INVALID_PARAMETER;
            int count=(int)Math.Min(length,(ulong)n.Length-offset);
            if(!counters.TryBeginRead())return STATUS_DEVICE_NOT_CONNECTED;
            byte[]? scratch=null;
            int copied=0;
            try
            {
                scratch=ArrayPool<byte>.Shared.Rent(Math.Min(1024*1024,count));
                while(copied<count)
                {
                    int part=Math.Min(scratch.Length,count-copied);
                    if(tree.Read(n,(long)offset+copied,scratch.AsSpan(0,part))!=part)
                        throw new IOException("工作区读取提前结束。");
                    Marshal.Copy(scratch,0,IntPtr.Add(buffer,copied),part);
                    copied+=part;
                }
                if(Stopped)return STATUS_DEVICE_NOT_CONNECTED;
                transferred=(uint)count;counters.Add(transferred);
                return STATUS_SUCCESS;
            }
            catch(Exception ex){return ExceptionHandler(ex);}
            finally
            {
                try
                {
                    // A later window may have failed. Only clear the prefix
                    // we actually copied; a pre-transfer refusal writes nothing.
                    if(transferred==0 && copied!=0 && scratch!=null)
                    {
                        Array.Clear(scratch);
                        while(copied>0)
                        {
                            int nbytes=Math.Min(copied,scratch.Length);
                            copied-=nbytes;
                            Marshal.Copy(scratch,0,IntPtr.Add(buffer,copied),nbytes);
                        }
                    }
                }
                finally
                {
                    if(scratch!=null)ArrayPool<byte>.Shared.Return(scratch,true);
                    counters.EndRead();
                }
            }
        }
    }

    public override int Write(object node,object desc,IntPtr buffer,ulong offset,uint length,bool end,bool constrained,
        out uint transferred,out Info info)
    {
        lock(gate)
        {
            transferred=0;info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var n=(Node)node;
            if(n.Folder)return STATUS_FILE_IS_A_DIRECTORY;
            if(!active)return STATUS_ACCESS_DENIED;
            if(end)offset=(ulong)n.Length;
            // An application may already have been told that cached bytes were
            // accepted. Cover access/argument failures too, but not an empty
            // range, a discarded tail after truncation or an unlinked stream.
            bool pending=constrained && length>0 && offset<(ulong)n.Length && n.Body.Links>0;
            int Refuse(int status)=>pending?ReportFailure(new WorkspaceRefused(status),true):status;
            if(!CanWrite(node,desc) || (!Granted(node,desc,0x40000002) && offset!=(ulong)n.Length))
                return Refuse(STATUS_ACCESS_DENIED);
            if(constrained)length=offset>=(ulong)n.Length?0:(uint)Math.Min(length,(ulong)n.Length-offset);
            if(length==0){info=Describe(n);return Completion();}
            if(buffer==IntPtr.Zero || length>int.MaxValue)return Refuse(STATUS_INVALID_PARAMETER);
            if(offset>(ulong)MaxFile-length)return Refuse(STATUS_FILE_TOO_LARGE);
            try
            {
                tree.WriteBuffer(n,(long)offset,(int)length,(pos,bytes,count)=>
                    Marshal.Copy(IntPtr.Add(buffer,pos),bytes,0,count));
                info=Describe(n);
                if(Stopped){info=default;return Refuse(STATUS_DEVICE_NOT_CONNECTED);}
                transferred=length;
                counters.Written(transferred);
                return STATUS_SUCCESS;
            }
            catch(Exception ex){return ReportFailure(ex,pending);}
        }
    }

    public override int Overwrite(object node,object desc,uint attrs,bool replace,ulong allocation,out Info info)
    {
        lock(gate)
        {
            info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            if(!active || !Granted(node,desc,0x40000002))return STATUS_ACCESS_DENIED;
            if(allocation>MaxFile || allocation>(ulong)tree.FreeBytes)return STATUS_DISK_FULL;
            var n=(Node)node;
            if(tree.AdmissionSpace is {} quota &&
                Align(allocation)>(ulong)quota.RemainingBytes+Align((ulong)n.Length))return STATUS_DISK_FULL;
            try
            {
                tree.Overwrite(n,attrs,replace,Align(allocation));
                n.Body.AllocationHint=Align(allocation);
                info=Describe(n);
                return Completion();
            }
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }

    public override int SetFileSize(object node,object desc,ulong size,bool allocation,out Info info)
    {
        lock(gate)
        {
            info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            if(!active || !Granted(node,desc,0x40000002))return STATUS_ACCESS_DENIED;
            if(size>MaxFile)return STATUS_FILE_TOO_LARGE;
            var n=(Node)node;
            if(n.Folder)return STATUS_FILE_IS_A_DIRECTORY;
            ulong previous=Allocation(n);
            // Releasing unused allocation requires no new storage. Never
            // count a hint as backing space for growing the actual file.
            if(size>(ulong)n.Length && (!allocation || Align(size)>previous) &&
                (size-(ulong)n.Length>(ulong)tree.FreeBytes ||
                tree.AdmissionSpace is {} quota && Align(size)-Align((ulong)n.Length)>(ulong)quota.RemainingBytes))
                return STATUS_DISK_FULL;
            try
            {
                if(allocation && n.Length==0 && Align(size)>previous)
                    tree.CheckEmptyAllocation(n,Align(size));
                if(!allocation || size<(ulong)n.Length)tree.Resize(n,(long)size,granted:true);
                // Preserve unused units on EOF changes. Explicit allocation
                // and last-cleanup requests are the operations that trim it.
                n.Body.AllocationHint=allocation?Align(size):Math.Max(previous,Align(size));
                info=Describe(n);
                return Completion();
            }
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }
    public override int SetBasicInfo(object node,object desc,uint attrs,ulong creation,ulong access,ulong write,
        ulong change,out Info info)
    {
        lock(gate)
        {
            info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var n=(Node)node;
            if(!active || !Granted(node,desc,0x40000100))return STATUS_ACCESS_DENIED;
            if(attrs!=uint.MaxValue && (attrs&0x400U)!=0)return STATUS_NOT_SUPPORTED;
            try
            {
                tree.Basic(n,attrs,creation,access,write,change);
                info=Describe(n);
                return Completion();
            }
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }
    public override int CanDelete(object node,object desc,string path)
    {
        lock(gate)
        {
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            try
            {
                if(!active || !Granted(node,desc,0x10000))return STATUS_ACCESS_DENIED;
                tree.CanDelete((Node)node);
                return tree.FreeBytes>0?Completion():STATUS_DISK_FULL;
            }
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }
    public override int SetDelete(object node,object desc,string path,bool delete)
    {
        lock(gate)
        {
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            if(!active || !Granted(node,desc,0x10000))return STATUS_ACCESS_DENIED;
            if(delete)
            {
                int result=CanDelete(node,desc,path);
                if(result!=STATUS_SUCCESS)return result;
            }
            ((Node)node).DeletePending=delete;
            return Completion();
        }
    }
    public override int Rename(object node,object desc,string path,string target,bool replace)
    {
        lock(gate)
        {
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var n=(Node)node;
            if(!active || !Granted(node,desc,0x10000))return STATUS_ACCESS_DENIED;
            if(!ReferenceEquals(tree.Find(path),n))return STATUS_OBJECT_NAME_NOT_FOUND;
            if(n.DeletePending)return STATUS_DELETE_PENDING;
            try{tree.Rename(n,target,replace);return Completion();}
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }
    public override int ReadDirectory(object node,object desc,string pattern,string marker,IntPtr buffer,uint length,
        out uint count)
    {
        lock(gate)
        {
            count=0;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            if(!((Node)node).Folder)return STATUS_NOT_A_DIRECTORY;
            int status=SeekableReadDirectory(node,desc,pattern,marker,buffer,length,out count);
            if(!Stopped)return status;
            // Discard the page as a whole. Returning false from the per-entry
            // callback would misrepresent a partial directory as EOF.
            count=0;
            return STATUS_DEVICE_NOT_CONNECTED;
        }
    }
    sealed class Cursor {internal int Next;}
    public override bool ReadDirectoryEntry(object node,object desc,string pattern,string marker,ref object context,
        out string name,out Info info)
    {
        lock(gate)
        {
            var dir=(Node)node;var children=dir.Children!;
            if(context is not Cursor cursor)
            {
                int pos=0;
                if(string.IsNullOrEmpty(marker))pos=dir.Parent==null?0:-2;
                else if(marker==".")pos=dir.Parent==null?0:-1;
                else if(marker!="..")
                {
                    int high=children.Count;
                    while(pos<high)
                    {
                        int mid=pos+(high-pos)/2;
                        if(StringComparer.OrdinalIgnoreCase.Compare(children.Keys[mid],marker)<=0)pos=mid+1;
                        else high=mid;
                    }
                }
                context=cursor=new Cursor{Next=pos};
            }
            int i=cursor.Next++;
            if(i>=children.Count){name=null!;info=default;return false;}
            var entry=i switch{-2=>dir,-1=>dir.Parent!,_=>children.Values[i]};
            name=i switch{-2=>".",-1=>"..",_=>entry.Name};
            info=Describe(entry);
            return true;
        }
    }
    public override int GetDirInfoByName(object node,object desc,string name,out string normalized,out Info info)
    {
        lock(gate)
        {
            normalized=null!;info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var dir=(Node)node;
            if(!dir.Folder)return STATUS_NOT_A_DIRECTORY;
            var item=name switch{"."=>dir,".."=>dir.Parent,_=>dir.Child(name)};
            if(item==null)return STATUS_OBJECT_NAME_NOT_FOUND;
            normalized=name is "." or ".."?name:item.Name;
            info=Describe(item);
            return Completion();
        }
    }
}
