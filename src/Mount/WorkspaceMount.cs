using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Fsp;
namespace Apfs.Mount;

internal sealed class WorkspaceMount:IDisposable
{
    readonly object gate=new();
    readonly WorkspaceTree tree;
    readonly TaskCompletionSource ending=new(TaskCreationOptions.RunContinuationsAsynchronously);
    IDisposable? host;
    Func<CancellationToken,long?,bool>? drain;
    Action<Action,bool>? inspect;
    Func<bool>? saving;
    Action? activate;
    Func<bool,string[]>? pendingWrites;
    string? failure;
    internal uint Serial {get;}=(uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
    internal char Letter {get;}
    internal MountCounters Counters {get;}=new();
    internal Task Stopping=>ending.Task;
    internal WorkspaceTree Tree=>tree;
    internal string? Failure=>Volatile.Read(ref failure);
    WorkspaceMount(WorkspaceTree tree,char letter)
    {
        this.tree=tree;Letter=DriveLetters.Normalize(letter);
        Counters.UnexpectedStop=()=>Interrupt("WinFsp 挂载意外中断。");
        tree.Catalog.Invalidated+=Interrupt;
    }
    internal static WorkspaceMount Start(WorkspaceTree tree,char letter,bool pending=false,Action<bool>? publish=null)
    {
        tree.Catalog.Verify();
        if(!DriveLetters.Free(letter))throw new IOException("盘符已被占用。");
        MountRuntime.Prepare();
        var result=new WorkspaceMount(tree,letter);
        try{result.Connect(publish);result.Check();if(!pending)result.Activate();return result;}
        catch{result.Dispose();throw;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    void Connect(Action<bool>? publish)
    {
        var fs=new WorkspaceFileSystem(tree,Serial,Counters,Interrupt,pending:true,publish:publish);
        drain=fs.DrainRevision;activate=fs.Activate;pendingWrites=fs.PendingWriteClosures;inspect=fs.ReadState;
        saving=()=>fs.Saving;
        var owner=new FileSystemHost(fs);
        host=owner;
        int status=owner.MountEx(Letter+":",4,null,false,0);
        if(status<0)throw new IOException($"本地工作区未能挂载（0x{status:X8}）。"+Counters.LastError);
    }
    void Interrupt(string message)
    {
        if(Interlocked.CompareExchange(ref failure,message,null)==null)Counters.Fail(message);
        ending.TrySetResult();
    }
    internal void Check()
    {
        lock(gate)
        {
            if(ending.Task.IsCompleted || host==null)throw new IOException(Failure??"本地工作区已关闭。");
            try
            {
                DriveLetters.CheckWorkspace(Letter,Serial);
                if(tree.Failed || tree.Catalog.Faulted || ending.Task.IsCompleted)
                    throw new IOException(Failure??"工作区状态已变化。");
            }
            catch(Exception ex){Interrupt(ex.Message);throw;}
        }
    }
    internal void Activate()
    {
        lock(gate){Check();activate?.Invoke();activate=null;Check();}
    }
    internal void Settle(bool query=false)
    {
        lock(gate)
        {
            if(query && saving?.Invoke()==true)throw new WorkspacePublishingException();
            Check();
            var paths=pendingWrites?.Invoke(query);
            if(paths is not {Length:>0})return;
            // This runs on the manager, never under the callback lock.
            WorkspaceCacheRelease.Probe(Letter,Serial,paths);
            Check();
        }
    }
    internal void ReadState(Action capture,bool query=false)
    {
        lock(gate)
        {
            Settle(query);
            (inspect??throw new IOException("工作区已停止。"))(capture,query);
        }
    }
    internal bool TryDrain()=>TryDrain(default);
    internal bool TryDrain(CancellationToken cancel,long? generation=null)
    {
        lock(gate)
        {
            // A successful drain has already stopped the file system. Probing
            // the drive a second time can report ERROR_DEVICE_NOT_CONNECTED
            // and turn a completed save into an apparent volume failure.
            if(drain==null)return false;
            Settle();
            if(!drain(cancel,generation))return false;
            drain=null;
            return true;
        }
    }
    public void Dispose()
    {
        ending.TrySetResult();
        lock(gate)
        {
            // The dispatcher may deliver its final stop notification from
            // inside Dispose. Keep both subscriptions until it has returned.
            var owner=host;
            host=null;drain=null;activate=null;pendingWrites=null;inspect=null;saving=null;
            try
            {
                if(owner==null)return;
                owner.Dispose();
                if(Failure!=null)throw new IOException(Failure);
            }
            finally
            {
                tree.Catalog.Invalidated-=Interrupt;
                Volatile.Write(ref Counters.UnexpectedStop,null);
            }
        }
    }
}
