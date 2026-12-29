using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace Apfs.Export;

/// The only delete-capable handle is for a randomly named, newly created
/// output in this job. The source is never opened here. Keep this handle
/// exclusive until the final non-replacing rename or disposal.
internal sealed class OutputFile:IDisposable
{
    const string Prefix=".apfs-",Suffix=".partial";
    internal static int TemporaryNameLength=>Prefix.Length+32+Suffix.Length;
    readonly SafeFileHandle handle;
    readonly string final;
    bool committed;
    bool disposed;
    public FileStream Stream {get;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int infoClass,byte[] info,uint length);

    internal OutputFile(string target)
    {
        final=target;
        var temp=Path.Combine(Path.GetDirectoryName(final)!,Prefix+Guid.NewGuid().ToString("N")+Suffix);
        handle=CreateFile(OutputDirectory.Extended(temp),0xC0010000,0,IntPtr.Zero,1,0x08000080,IntPtr.Zero);
        if(handle.IsInvalid)throw OutputDirectory.Error("无法创建临时副本。");
        try{Stream=new FileStream(handle,FileAccess.ReadWrite,65536,false);}
        catch{handle.Dispose();throw;}
    }
    public void Publish(DateTime? modified,OutputGuard? guard=null,CancellationToken cancel=default)
    {
        if(committed||disposed)throw new InvalidOperationException();
        Stream.Flush(true);
        if(modified.HasValue && modified.Value.Year>=1601)File.SetLastWriteTimeUtc(handle,modified.Value);
        var name=Encoding.Unicode.GetBytes(OutputDirectory.Extended(final));
        // x64 FILE_RENAME_INFO with ReplaceIfExists=false and RootDirectory=NULL.
        var record=new byte[24+name.Length];
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16),name.Length);
        name.CopyTo(record,20);
        // Never wait for a long-running bitmap check here. Only serialize
        // the final non-replacing rename with publishing a new read policy.
        var gate=guard?.Gate;
        if(gate!=null && (Monitor.IsEntered(gate) || !Monitor.TryEnter(gate)))
            throw new IOException("正在核对来源的读取限制，已停止保存。请核对后重新选择。");
        try
        {
            guard?.Check();
            cancel.ThrowIfCancellationRequested();
            if(!SetFileInformationByHandle(handle,3,record,(uint)record.Length))
                throw OutputDirectory.Error("校验完成，但无法以原名保存。未替换已有文件。");
            committed=true;
        }
        finally{if(gate!=null)Monitor.Exit(gate);}
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        try
        {
            if(!committed && !handle.IsClosed)
            {
                if(!SetFileInformationByHandle(handle,4,[1,0,0,0],4))
                    throw OutputDirectory.Error("未完成的临时副本可能仍保留为 .partial。");
            }
        }
        finally{Stream.Dispose();handle.Dispose();}
    }
}
