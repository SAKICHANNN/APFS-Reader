using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

// Only the two entry points in the running installation may talk to a worker.
// No global service, network endpoint, file-based control record or PID kill.
internal static class DrivePipe
{
    const PipeOptions Flags=PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous;
    const int Maximum=1024*1024;
    static readonly JsonSerializerOptions Options=new()
    {
        MaxDepth=10,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        IgnoreReadOnlyProperties=true
    };
    [DllImport("kernel32",SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool WaitNamedPipe(string name,uint timeout);

    internal static readonly string Executable=Environment.ProcessPath??"";
    static readonly string Folder=Path.GetDirectoryName(Executable)??"";
    static readonly int SessionId=ProcessSession();
    static readonly Lazy<string> Prefix=new(MakePrefix);

    static int ProcessSession()
    {
        using var process=Process.GetCurrentProcess();
        return process.SessionId;
    }

    internal static bool SameInstall(string? path)
    {
        if(string.IsNullOrEmpty(path) || string.IsNullOrEmpty(Folder) ||
            !string.Equals(Path.GetDirectoryName(path),Folder,StringComparison.OrdinalIgnoreCase))return false;
        string name=Path.GetFileName(path);
        return name.Equals("APFSReader.exe",StringComparison.OrdinalIgnoreCase) ||
            name.Equals("apfs.exe",StringComparison.OrdinalIgnoreCase);
    }
    static string MakePrefix()
    {
        using var user=WindowsIdentity.GetCurrent();
        if(user.User==null || SessionId==0 || !SameInstall(Executable) ||
            new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("请在当前桌面以普通权限启动同一目录中的 APFSReader.exe 或 apfs.exe。");
        string key=FormattableString.Invariant($"{SessionId}|{user.User.Value}|{Folder.ToUpperInvariant()}");
        return "APFSReader.Drive.v1."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]+".";
    }
    internal static string Startup(Guid id)=>Prefix.Value+"start."+id.ToString("N");
    internal static string Control(char letter)=>Prefix.Value+DriveLetters.Normalize(letter);

    // ERROR_SEM_TIMEOUT means that every instance is in use. Connecting may
    // still succeed. A nonexistent pipe returns FILE_NOT_FOUND immediately.
    internal static bool Exists(string name)
    {
        if(WaitNamedPipe(@"\\.\pipe\"+name,1))return true;
        return Marshal.GetLastWin32Error() switch
        {
            2=>false,121 or 231=>true,
            _=>throw new IOException("无法确认后台盘符管理通道的状态。")
        };
    }
    internal static NamedPipeServerStream Listen(string name)=>new(name,PipeDirection.InOut,1,
        PipeTransmissionMode.Byte,Flags|PipeOptions.FirstPipeInstance,8192,8192);

    internal static NamedPipeClientStream Client(string name)=>new(".",name,PipeDirection.InOut,Flags,
        TokenImpersonationLevel.Identification);

    // Retain a process handle until the exchange ends. Do not rely on a PID,
    // a SID, or contents of a request supplied by the peer in isolation.
    internal static Process Verify(PipeStream pipe,int? expected=null)
    {
        int pid;
        bool ok=pipe is NamedPipeClientStream?
            GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid):
            GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid);
        if(!ok || pid<=0 || pid==Environment.ProcessId || expected.HasValue && expected!=pid)
            throw new IOException("后台连接不属于本次启动的进程。");
        Process? peer=null;
        try
        {
            peer=Process.GetProcessById(pid);
            _=peer.SafeHandle;
            if(peer.HasExited || peer.SessionId!=SessionId || !SameInstall(peer.MainModule?.FileName) ||
                !pipe.IsConnected || peer.HasExited)
                throw new IOException("请使用同一登录会话和程序目录管理后台盘符。");
            return peer;
        }
        catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            peer?.Dispose();
            throw new IOException("后台进程退出或无法核对其身份。",ex);
        }
        catch {peer?.Dispose();throw;}
    }

    internal sealed record Message(string Kind,Guid Id=default,DriveRequest? Request=null,DriveStatus? Status=null,
        string? Text=null,byte[]? Key=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] VolumeOffer? Offer=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? Selected=null);
    internal static async Task Send(Stream pipe,Message message,CancellationToken cancel)
    {
        byte[] body=JsonSerializer.SerializeToUtf8Bytes(message,Options);
        if(body.Length is 0 or >Maximum)throw new IOException("后台盘符请求过长。");
        var prefix=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix,body.Length);
        await pipe.WriteAsync(prefix,cancel).ConfigureAwait(false);
        await pipe.WriteAsync(body,cancel).ConfigureAwait(false);
    }
    internal static async Task<Message> Receive(Stream pipe,CancellationToken cancel)
    {
        var prefix=new byte[4];
        await pipe.ReadExactlyAsync(prefix,cancel).ConfigureAwait(false);
        int n=BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if(n is <=0 or >Maximum)throw new InvalidDataException("后台盘符消息长度无效。");
        byte[] body=new byte[n];
        await pipe.ReadExactlyAsync(body,cancel).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Message>(body,Options)??throw new InvalidDataException("未收到后台盘符消息。");
    }
}
