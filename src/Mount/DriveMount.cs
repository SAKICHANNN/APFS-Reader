using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Apfs.Core;
using Fsp;
namespace Apfs.Mount;

/// <summary>
/// 每个盘符独立采样。ActiveReads 为正在处理非空数据的读取回调数。
/// OpenReadHandles 估算尚未收到 Cleanup 的可读文件或分支打开次数，重复句柄合并。
/// LastReadAgo 为距上次成功返回数据的时间，尚未返回过数据时为空。
/// 系统缓存可绕过回调，预览和后台程序也可能读取。不能据此判断复制是否完成。
/// </summary>
public readonly record struct MountActivity(int ActiveReads,int OpenReadHandles,TimeSpan? LastReadAgo);

/// <summary>按回调和数据分支区分拒读，不保存文件名、路径或正文。</summary>
public enum MountDataDenial { FileOpen=1,FileRead,ResourceOpen,ResourceRead }

public sealed class MountCounters
{
    long bytes,requests,failures,tailBytes,deniedDataRequests;
    long lastRead,writes,writtenBytes;
    public long BytesWritten=>Interlocked.Read(ref writtenBytes);
    public long Writes=>Interlocked.Read(ref writes);
    internal void Written(uint n){Interlocked.Add(ref writtenBytes,n);Interlocked.Increment(ref writes);}
    int activeReads,openReads,lastDataDenial;
    string? last;
    internal Action? UnexpectedStop;
    public long BytesRead=>Interlocked.Read(ref bytes);
    public long Reads=>Interlocked.Read(ref requests);
    public long DecodedTailBytes=>Interlocked.Read(ref tailBytes);
    internal void ServedTail(int n)=>Interlocked.Add(ref tailBytes,n);
    public long Errors=>Interlocked.Read(ref failures);
    public string? LastError=>Volatile.Read(ref last);
    /// <summary>
    /// 因已知项目不可读而拒绝的 Open（有数据读取权限）或非空 Read 回调次数。
    /// 目录枚举、属性探测、未知路径、禁用的流、拒写及实际异常均不计入。
    /// 预览和重试可重复计数，未到达这些回调的请求不可见。不可据此推断复制结果。
    /// </summary>
    public long DeniedDataRequests=>Interlocked.Read(ref deniedDataRequests);
    public MountDataDenial? LastDataDenial
    {
        get
        {
            int value=Volatile.Read(ref lastDataDenial);
            return value==0?null:(MountDataDenial)value;
        }
    }
    internal void DenyData(MountDataDenial kind)
    {
        Volatile.Write(ref lastDataDenial,(int)kind);
        Interlocked.Increment(ref deniedDataRequests);
    }
    public MountActivity Activity
    {
        get
        {
            int active=Volatile.Read(ref activeReads),opened=Volatile.Read(ref openReads);
            long stamp=Volatile.Read(ref lastRead);
            return new(active,opened,stamp==0?null:Stopwatch.GetElapsedTime(stamp));
        }
    }
    // Admit an open/read and seal an idle drive under the same lock. A refused
    // detach never briefly denies service to a reader. No I/O under admission.
    readonly object admission=new();
    bool draining;
    internal bool TryDrain()
    {
        lock(admission)
        {
            if(draining || Volatile.Read(ref activeReads)!=0 || Volatile.Read(ref openReads)!=0)return false;
            draining=true;
            return true;
        }
    }
    internal bool TryBeginRead()
    {
        lock(admission)
        {
            if(draining)return false;
            Interlocked.Increment(ref activeReads);
            return true;
        }
    }
    internal void EndRead()=>Interlocked.Decrement(ref activeReads);
    internal bool TryOpen()
    {
        lock(admission)
        {
            if(draining)return false;
            Interlocked.Increment(ref openReads);
            return true;
        }
    }
    internal void Cleanup()
    {
        // 卸载可能丢弃尚未送达的清理请求。迟到的回调不能将已归零的计数减为负数。
        int n;
        do {n=Volatile.Read(ref openReads);}
        while(n>0 && Interlocked.CompareExchange(ref openReads,n-1,n)!=n);
    }
    internal void Unmounted()=>Interlocked.Exchange(ref openReads,0);
    internal void Add(uint n)
    {
        Interlocked.Add(ref bytes,n);Interlocked.Increment(ref requests);
        // 并发读取先完成的线程可能更晚发布结果，不让时间戳回退。
        long now=Stopwatch.GetTimestamp(),previous;
        do {previous=Volatile.Read(ref lastRead);}
        while(now>previous && Interlocked.CompareExchange(ref lastRead,now,previous)!=previous);
    }
    internal void Fail(string message){Volatile.Write(ref last,message);Interlocked.Increment(ref failures);}
    internal void Interrupted()
    {
        Fail("WinFsp 挂载已断开。");
        Volatile.Read(ref UnexpectedStop)?.Invoke();
    }
}

public enum MountRole { Single, Current, Reference }
public sealed partial class DriveMount:IDisposable
{
    readonly Catalog catalog;
    readonly object gate=new();
    readonly uint serial;
    internal uint Serial=>serial;
    IDisposable? host;
    readonly TaskCompletionSource stopping=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public char Letter {get;}
    public MountRole Role {get;}
    public bool ResourceStreams {get;}
    public string Root=>Letter+@":\";
    public MountCounters Counters {get;}=new();
    // IsMounted stays true until host teardown succeeds. No new operation
    // may rely on the letter once an asynchronous stop has been requested.
    public bool IsMounted=>Volatile.Read(ref host)!=null;
    public bool Ready=>IsMounted && !StopRequested.IsCompleted && !catalog.Faulted;
    /// <summary>停卷开始时完成，不能据此认定盘符已释放。</summary>
    public Task StopRequested=>stopping.Task;
    public event Action? Stopped;
    internal DriveMount(Catalog catalog,char letter,MountRole role,bool resourceStreams,IDisposable? attached=null)
    {
        this.catalog=catalog;Role=role;
        ResourceStreams=resourceStreams;
        Letter=DriveLetters.Normalize(letter);
        serial=(uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
        if(attached!=null)Own(attached);
    }
    void Own(IDisposable handle)
    {
        host=handle;
        Counters.UnexpectedStop=RequestStop;
        catalog.Invalidated+=OnFailure;
    }
    public static DriveMount Start(Catalog catalog,char letter,bool allowUncertain=false,MountRole role=MountRole.Single,
        bool resourceStreams=false)
    {
        if(catalog.NeedsAttention && !allowUncertain)
            throw new InvalidOperationException("检查点、索引或分配记录存在风险。请先阅读警告并明确选择继续。");
        catalog.Verify();
        if(!DriveLetters.Free(letter))throw new IOException("盘符已被占用，请选择其他盘符。");
        MountRuntime.Prepare();
        var mount=new DriveMount(catalog,letter,role,resourceStreams);
        try
        {
            mount.Connect();
            return mount;
        }
        catch
        {
            mount.Dispose();
            throw;
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    void Connect()
    {
        lock(gate)
        {
            var fs=new ReadOnlyFileSystem(catalog,serial,Counters,Role,ResourceStreams);
            var handle=new FileSystemHost(fs);
            Own(handle);
            int result=handle.MountEx(Letter+":",4,null,false,0);
            if(result<0)throw new IOException($"WinFsp 挂载失败（0x{result:x8}）。"+Counters.LastError);
            DriveLetters.CheckVolume(Letter,serial,ResourceStreams);
            catalog.Verify();
            if(!Ready)throw new IOException("只读挂载已中断。");
        }
    }
    void OnFailure(string message)=>RequestStop(message);
    void RequestStop()=>RequestStop(null);
    void RequestStop(string? failure)
    {
        if(!stopping.TrySetResult())return;
        if(failure!=null)Counters.Fail(failure);
        ThreadPool.QueueUserWorkItem(_=>
        {
            try{Dispose();}
            catch(Exception e){Counters.Fail(e.Message);}
        });
    }
    // Called with and without gate. In particular, a selection may already
    // have a file open on the volume. Never wait for teardown from here.
    void VerifyIdentity(Action verify)
    {
        ObjectDisposedException.ThrowIf(!Ready,this);
        try{verify();}
        catch(Exception ex) when(ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            RequestStop("Windows 未能核实本次挂载。"+ex.Message);
            throw;
        }
        ObjectDisposedException.ThrowIf(!Ready,this);
    }
    void CheckVolume()=>DriveLetters.CheckVolume(Letter,serial,ResourceStreams);
    public void Check()=>CheckLocked(CheckVolume);
    internal void CheckLocked(Action verify)
    {
        ObjectDisposedException.ThrowIf(!Ready,this);
        lock(gate)VerifyIdentity(verify);
    }
    public void Dispose()
    {
        stopping.TrySetResult();
        lock(gate)
        {
            if(host==null)return;
            catalog.Invalidated-=OnFailure;
            Volatile.Write(ref Counters.UnexpectedStop,null);
            host.Dispose();
            Volatile.Write(ref host,null);
        }
        Stopped?.Invoke();
    }
}
