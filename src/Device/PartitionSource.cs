using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("Apfs.Reader")]
namespace Apfs.Device;

/// One server, one pinned child in the same interactive account, one immutable partition.
/// The elevated child possesses no output path, directory enumeration, decoder or UI.
public sealed class PartitionSource:ISource
{
    const uint Protocol=0x31524f41;
    const int MaxRead=1024*1024;
    readonly Stream pipe;
    readonly HelperExitWatch? child;
    readonly DevicePower? power;
    readonly CancellationTokenSource shutdown=new();
    readonly object gate=new(),signals=new();
    readonly byte[] header=new byte[16];
    uint sequence;
    int disposed;
    bool stopped,closed;
    volatile bool interruptedBeforeClose;
    string? interruption;
    public Target Device {get;}
    public long Length=>Device.Size;
    public bool Disconnected=>Volatile.Read(ref disposed)!=0 || shutdown.IsCancellationRequested || InterruptionReason!=null;
    public string? InterruptionReason=>power?.Interrupted==true?DevicePower.Message:
        Volatile.Read(ref interruption)??(Volatile.Read(ref disposed)==0 &&
            child?.Completion.IsCompletedSuccessfully==true && child.Completion.Result==HelperExitStatus.Confirmed?
            "只读助手已退出，已停止读取。请重新核对磁盘和分区后再打开。":null);
    /// Pending while the helper runs. After closing the channel, observation
    /// lasts at most two seconds. The task remains available after Dispose.
    public Task<HelperExitStatus> HelperExit {get;}
    // Read after Dispose. Includes inability to establish that an observed
    // helper was still live at close. Always check HelperExit separately.
    internal bool InterruptedBeforeClose=>interruptedBeforeClose;
    /// For failed opens, null means no helper observation was available.
    public static Task<HelperExitStatus>? GetHelperExit(Exception error)=>HelperExitWatch.FromFailure(error);
    public event Action? Interrupted;
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint client);

    PartitionSource(Stream pipe,HelperExitWatch? child,Target target,DevicePower? power)
    {
        this.pipe=pipe;this.child=child;Device=target;this.power=power;
        HelperExit=child?.Completion??Task.FromResult(HelperExitStatus.Unconfirmed);
        try
        {
            power?.Attach(Stop);
            if(child!=null)_=ObserveExitAsync();
        }
        catch{Dispose();throw;}
    }
    internal static PartitionSource ForPowerCheck(MemoryStream channel,Target target,DevicePower power)=>
        new(channel,null,target,power);
    internal static PartitionSource ForExitCheck(MemoryStream channel,Target target,HelperExitWatch child,DevicePower? power=null)=>
        new(channel,child,target,power);

    internal void AbortOpening(Exception error)
    {
        try{Dispose();}
        catch(Exception ex){Trace.TraceWarning("释放未打开的设备会话失败（{0}）。",ex.GetType().Name);}
        finally{child?.Close(error);}
    }

    async Task ObserveExitAsync()
    {
        if(await HelperExit.ConfigureAwait(false)==HelperExitStatus.Confirmed)Stop();
    }
    static void CloseChannel(Stream pipe,HelperExitWatch? child,Exception? failure=null)
    {
        try{pipe.Dispose();}
        catch(Exception ex) when(failure!=null)
        {
            Trace.TraceWarning("关闭失败的读取通道时发生异常（{0}）。",ex.GetType().Name);
        }
        finally{child?.Close(failure);}
    }
    // The channel gate serializes the read failure, interrupt and dispose paths.
    void CloseOnce(Exception? failure=null)
    {
        if(closed)return;
        closed=true;
        // Freeze the evidence under gate, immediately before the first pipe
        // close. Dispose marks the source retired earlier to cancel reads.
        // Stop and the exit continuation may be waiting or already suppressed.
        interruptedBeforeClose=Volatile.Read(ref interruption)!=null || power?.Interrupted==true ||
            child?.CheckExitAtClose()==true;
        CloseChannel(pipe,child,failure);
    }
    void Stop()
    {
        // Child exit may race power notification and disposal. Cancel pending
        // reads before waiting for the channel and deliver at most one event.
        lock(signals)
        {
            if(disposed!=0 || stopped)return;
            stopped=true;
            Interlocked.CompareExchange(ref interruption,InterruptionReason??"只读通道已断开，已停止读取。",null);
            shutdown.Cancel();
        }
        power?.Dispose();
        try{lock(gate)CloseOnce();}
        catch(Exception ex){Trace.TraceWarning("关闭中断的设备通道失败（{0}）。",ex.GetType().Name);}
        // Session callbacks can synchronously dispose or unmount. Hold no
        // device lock and never run them inside the native power notification.
        if(Volatile.Read(ref disposed)==0)Interrupted?.Invoke();
    }

    public static async Task<PartitionSource> OpenAsync(Target target,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        var power=DevicePower.Register();
        try
        {
            await Task.Run(()=>Discovery.Recheck(target,cancel),cancel).ConfigureAwait(false);
            power.Check();
            var path=BridgePath;
            using var guard=VerifyBinary(path);
            return await StartAsync(target,path,AppContext.BaseDirectory,true,cancel,power).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            power.Dispose();
            if(power.Interrupted)throw new IOException(DevicePower.Message,ex);
            throw;
        }
    }
    static string BridgePath=>Path.Combine(AppContext.BaseDirectory,"Apfs.Bridge.exe");
    public static void VerifyInstallation(){using var guard=VerifyBinary(BridgePath);}
    internal static FileStream VerifyBinary(string path)
    {
        string? digest=typeof(PartitionSource).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a=>a.Key=="ApfsBridge")?.Value;
        if(digest==null || digest.Length!=64 || !File.Exists(path))throw new IOException("缺少本版本配套的物理盘读取助手。");
        if(path.StartsWith(@"\\",StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) ||
           (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("读取助手必须从本地普通文件启动。");
        var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(f.Length is <32768 or >4*1024*1024 ||
               !Convert.ToHexString(SHA256.HashData(f)).Equals(digest,StringComparison.OrdinalIgnoreCase))
                throw new IOException("读取助手与当前应用不匹配，未请求管理员权限。");
            return f;
        }
        catch{f.Dispose();throw;}
    }
    // Test assembly can start its fixed lab executable unelevated. No caller-provided
    // executable can enter the elevation path.
    internal static Task<PartitionSource> LabAsync(Target target,string artifacts,CancellationToken cancel=default)
    {
        var path=Path.GetFullPath(Path.Combine(artifacts,"native","Apfs.Bridge.Lab.exe"));
        return StartAsync(target,path,Path.GetFullPath(Path.Combine(artifacts,"sample")),false,cancel);
    }

    internal static byte[] Encode(Target t)
    {
        t.Validate();
        byte[] packet=new byte[80];
        WriteUInt32LittleEndian(packet,Protocol);
        WriteUInt32LittleEndian(packet.AsSpan(4),1);
        WriteInt32LittleEndian(packet.AsSpan(8),t.DiskNumber);
        WriteInt32LittleEndian(packet.AsSpan(12),t.Sector);
        WriteInt64LittleEndian(packet.AsSpan(16),t.DiskSize);
        WriteInt64LittleEndian(packet.AsSpan(24),t.Offset);
        WriteInt64LittleEndian(packet.AsSpan(32),t.Size);
        t.DiskId.TryWriteBytes(packet.AsSpan(40,16));
        t.PartitionId.TryWriteBytes(packet.AsSpan(56,16));
        WriteInt32LittleEndian(packet.AsSpan(72),t.PartitionNumber);
        return packet;
    }
    static async Task<PartitionSource> StartAsync(Target target,string exe,string work,bool elevated,CancellationToken cancel,
        DevicePower? power=null)
    {
        cancel.ThrowIfCancellationRequested();
        power?.Check();
        byte[] hello=Encode(target);
        var nonce=Guid.NewGuid().ToString("N");
        var server=new NamedPipeServerStream("ApfsReader-"+nonce,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly|PipeOptions.FirstPipeInstance|PipeOptions.Asynchronous,64*1024,4096);
        HelperExitWatch? child=null;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var info=new ProcessStartInfo(exe)
            {
                WorkingDirectory=work,UseShellExecute=elevated,CreateNoWindow=!elevated,
                WindowStyle=ProcessWindowStyle.Hidden
            };
            if(elevated)info.Verb="runas";
            info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add(nonce);
            var proc=await Task.Run(()=>Process.Start(info),cancel).ConfigureAwait(false)
                ??throw new IOException("无法启动读取助手。");
            child=new(TimeSpan.FromSeconds(2));
            child.Listen(proc);
            power?.Check();
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var token=timeout.Token;
            var connect=server.WaitForConnectionAsync(token);
            var exited=child.Completion;
            if(await Task.WhenAny(connect,exited).ConfigureAwait(false)!=connect && !connect.IsCompletedSuccessfully)
            {
                token.ThrowIfCancellationRequested();
                throw new IOException($"读取助手在连接前退出（{proc.ExitCode}）。");
            }
            await connect.ConfigureAwait(false);
            if(!GetNamedPipeClientProcessId(server.SafePipeHandle,out uint id) || id!=proc.Id)
                throw new IOException("读取助手的进程身份不匹配。");
            // The UAC prompt can be open while the user reconnects hardware.
            // Reconfirm in the unelevated process before authorizing even the first sector read.
            if(elevated)
            {
                try
                {
                    await Task.Run(()=>Discovery.Recheck(target,token),token)
                        .WaitAsync(TimeSpan.FromSeconds(12),token).ConfigureAwait(false);
                }
                catch(TimeoutException ex)
                {
                    throw new IOException("等待设备身份复核超时，未开始读取。请重新检测。",ex);
                }
            }
            token.ThrowIfCancellationRequested();
            power?.Check();
            await server.WriteAsync(hello,token).ConfigureAwait(false);
            await server.ReadExactlyAsync(hello.AsMemory(0,16),token).ConfigureAwait(false);
            ValidateReply(hello,0,0);
            return new PartitionSource(server,child,target,power);
        }
        catch(Exception ex)
        {
            CloseChannel(server,child,ex);
            if(ex is Win32Exception { NativeErrorCode:1223 })
                throw new OperationCanceledException("已取消 Windows 管理员确认。",ex,cancel);
            if(ex is OperationCanceledException && !cancel.IsCancellationRequested)
                throw new IOException("读取助手连接超时，已关闭通道。",ex);
            throw;
        }
    }
    static void ValidateReply(byte[] data,uint id,int length)
    {
        if(ReadUInt32LittleEndian(data)!=Protocol || ReadUInt32LittleEndian(data.AsSpan(12))!=id)
            throw new IOException("只读通道的响应序号或协议不符。");
        int code=ReadInt32LittleEndian(data.AsSpan(4));
        if(code!=0)
        {
            string cause=code switch
            {
                5=>"Windows 拒绝读取物理盘。",
                34=>"磁盘或 GPT 分区身份不一致。",
                50=>"无法为此设备建立移除通知，已停止读取。",
                23=>"GPT 校验失败，两份分区表可能不一致。",
                11=>"分区表格式无效或区间有重叠。",
                1005=>"分区没有 APFS 容器标识。",
                1167=>"设备已断开。",
                1460=>"磁盘未及时响应。",
                _=>new Win32Exception(code).Message
            };
            throw new IOException($"已停止读取。{cause}（Windows {code}）");
        }
        if(ReadInt32LittleEndian(data.AsSpan(8))!=length)throw new IOException("读取助手返回的数据长度不符。");
    }

    public void Read(long offset,Span<byte> destination)
    {
        Bounds.Require(Length,offset,destination.Length);
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
            if(Disconnected)throw new IOException(InterruptionReason??"只读通道已关闭。");
            if(destination.Length==0)return;
            var requested=destination;
            byte[] buffer=ArrayPool<byte>.Shared.Rent(Math.Min(MaxRead,destination.Length));
            bool transferring=false;
            try
            {
                while(!destination.IsEmpty)
                {
                    if(Disconnected)throw new IOException(InterruptionReason??"只读通道已关闭。");
                    int n=Math.Min(MaxRead,destination.Length);
                    uint id=checked(++sequence);
                    using var timer=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    timer.CancelAfter(TimeSpan.FromSeconds(55));
                    var token=timer.Token;
                    WriteInt64LittleEndian(header,offset);WriteInt32LittleEndian(header.AsSpan(8),n);
                    WriteUInt32LittleEndian(header.AsSpan(12),id);
                    transferring=true;
                    pipe.WriteAsync(header.AsMemory(),token).AsTask().GetAwaiter().GetResult();
                    pipe.ReadExactlyAsync(header.AsMemory(),token).AsTask().GetAwaiter().GetResult();
                    ValidateReply(header,id,n);
                    pipe.ReadExactlyAsync(buffer.AsMemory(0,n),token).AsTask().GetAwaiter().GetResult();
                    transferring=false;
                    if(Disconnected)throw new IOException(InterruptionReason??"只读通道已关闭。");
                    buffer.AsSpan(0,n).CopyTo(destination);destination=destination[n..];offset+=n;
                }
            }
            catch(Exception e)
            {
                requested.Clear();
                var message=InterruptionReason??"设备连接中断，读取已停止。"+e.Message;
                // Local cancellation of a pending read is expected. An actual
                // EOF or invalid reply still counts if Dispose raced that read.
                if(Volatile.Read(ref disposed)==0 || transferring && e is not OperationCanceledException)
                    Interlocked.CompareExchange(ref interruption,message,null);
                shutdown.Cancel();
                CloseOnce(e);
                // EOF or a protocol error is conclusive for this channel even
                // when the helper itself has not exited. Do not await it.
                ThreadPool.UnsafeQueueUserWorkItem(static p=>p.Stop(),this,false);
                throw new IOException(InterruptionReason??message,e);
            }
            finally {ArrayPool<byte>.Shared.Return(buffer,true);}
            if(Disconnected)
            {
                requested.Clear();
                throw new IOException(InterruptionReason??"只读通道已关闭。");
            }
        }
    }
    public void Dispose()
    {
        lock(signals)
        {
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            shutdown.Cancel();
        }
        power?.Dispose();
        lock(gate)
        {
            try{CloseOnce();}
            finally{shutdown.Dispose();}
        }
    }
}
