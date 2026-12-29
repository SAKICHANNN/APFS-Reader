using Apfs.Core;
using Apfs.Mount;
namespace Apfs.Reader;

/// A verified single mount or an inseparable pair. Only owns the WinFsp instances it opened.
public sealed class MountedVolumes:IDisposable
{
    readonly object gate=new();
    readonly Catalog primary;
    readonly Catalog? other;
    int stopping;
    bool disposed;
    public DriveMount Current {get;}
    public DriveMount? Reference {get;}
    public VersionComparison? Comparison {get;}
    public bool IsMounted=>Current.IsMounted || Reference?.IsMounted==true;
    public bool Ready=>Volatile.Read(ref stopping)==0 && Current.Ready && Reference?.Ready!=false;
    public bool ResourceStreams=>Current.ResourceStreams;
    public bool UsesFolder=>Current.UsesFolder;
    public char? DriveLetter=>Current.DriveLetter;
    public char Letter=>Current.Letter;
    public string Root=>Current.Root;
    public string Letters=>UsesFolder?Root:Reference==null?Letter+":":Letter+": 和 "+Reference.Letter+":";
    public MountCounters Counters=>Current.Counters;
    internal event Action<MountedVolumes>? Stopped;

    internal MountedVolumes(Catalog catalog,DriveMount current,DriveMount? reference,VersionComparison? pair)
    {
        if(current.UsesFolder && (reference!=null || pair!=null) || reference?.UsesFolder==true)
            throw new ArgumentException("A temporary folder can show only one volume.");
        primary=catalog;other=pair?.ReferenceTree;
        Comparison=pair;
        Current=current;Reference=reference;
        if(other!=null)
        {
            primary.Invalidated+=PrimaryFailed;
            other.Invalidated+=ReferenceFailed;
        }
        current.Stopped+=LostDrive;
        if(reference!=null)
        {
            reference.Stopped+=LostDrive;
            _=StopSibling(current,reference);
            _=StopSibling(reference,current);
        }
    }

    // A stalled host teardown must not keep the other letter serving files.
    // Even an already pending stop must never run disposal on the caller's
    // thread, which could be a dispatcher or own an attribute handle.
    async Task StopSibling(DriveMount drive,DriveMount sibling)
    {
        await drive.StopRequested.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if(Volatile.Read(ref stopping)!=0 || sibling.StopRequested.IsCompleted)return;
        try{sibling.Dispose();}
        catch(Exception ex){primary.Invalidate(new IOException("未能卸载配对盘符。",ex));}
    }

    internal static MountedVolumes Open(Catalog catalog,char letter,bool acknowledge,
        VersionComparison? pair=null,char? referenceLetter=null,bool resourceStreams=false,
        MountRole singleRole=MountRole.Single)
    {
        var a=DriveLetters.Normalize(letter);
        if(singleRole!=MountRole.Single && (singleRole!=MountRole.EarlierLocal || pair!=null))
            throw new ArgumentException("An earlier local drive must open alone.");
        if((pair!=null)!=referenceLetter.HasValue || pair!=null && !ReferenceEquals(pair.CurrentTree,catalog))
            throw new ArgumentException("请选择本次对照和两个可用盘符。");
        if(pair!=null)
        {
            var b=DriveLetters.Normalize(referenceLetter!.Value);
            if(a==b)throw new ArgumentException("两个版本需要不同的盘符。");
            if(pair.Limited && !acknowledge)
                throw new InvalidOperationException("对照包含历史或受限记录，请明确确认风险后再同时挂载。");
            if(!DriveLetters.Free(a) || !DriveLetters.Free(b))throw new IOException("所选盘符已被占用，请重新选择。");
        }
        return OpenChecked(catalog,()=>DriveMount.Start(catalog,a,acknowledge,
            pair==null?singleRole:MountRole.Current,resourceStreams),pair,referenceLetter,acknowledge,resourceStreams);
    }

    internal static MountedVolumes OpenFolder(Catalog catalog,Func<IMountFolder> reserve,bool acknowledge,bool resourceStreams,
        MountRole role=MountRole.Single)
        =>OpenChecked(catalog,()=>DriveMount.StartFolder(catalog,reserve,acknowledge,resourceStreams,role),
            null,null,acknowledge,resourceStreams);

    static MountedVolumes OpenChecked(Catalog catalog,Func<DriveMount> start,VersionComparison? pair,char? referenceLetter,
        bool acknowledge,bool resourceStreams)
    {
        DriveMount? first=null,second=null;
        MountedVolumes? result=null;
        try
        {
            pair?.ReferenceTree.Verify();
            first=start();
            if(pair!=null)
                second=DriveMount.Start(pair.ReferenceTree,referenceLetter!.Value,acknowledge,MountRole.Reference,resourceStreams);
            result=new(catalog,first,second,pair);
            result.Check();
            catalog.Verify();
            pair?.ReferenceTree.Verify();
            if(!result.Ready)throw new IOException("挂载中断。");
            return result;
        }
        catch
        {
            try
            {
                if(pair?.ReferenceTree.Faulted==true)catalog.Invalidate(new IOException(pair.ReferenceTree.Failure));
            }
            finally
            {
                // 即使来源异常通知失败，也只回收本次已创建的挂载。
                if(result!=null)result.Dispose();
                else
                {
                    try{second?.Dispose();}
                    finally{first?.Dispose();}
                }
            }
            throw;
        }
    }

    public void Check()
    {
        EnsureReady();
        lock(gate)
        {
            EnsureReady();
            Current.Check();Reference?.Check();
            EnsureReady();
        }
    }
    void EnsureReady()
    {
        if(!Ready || primary.Faulted || other?.Faulted==true)
            throw new IOException("一个或多个只读盘符已经停止。");
    }
    void PrimaryFailed(string message)=>other?.Invalidate(new IOException(message));
    void ReferenceFailed(string message)=>primary.Invalidate(new IOException(message));

    void LostDrive()
    {
        if(Interlocked.Exchange(ref stopping,1)!=0)return;
        // Never close a sibling from a WinFsp notification or hold the session gate while joining the dispatcher.
        ThreadPool.QueueUserWorkItem(_=>
        {
            try{Dispose();}
            catch(Exception ex){primary.Invalidate(new IOException("未能完全卸载只读盘符。",ex));}
        });
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref stopping,1);
        lock(gate)
        {
            if(disposed)return;
            try{Reference?.Dispose();}
            finally{Current.Dispose();}
            Current.Stopped-=LostDrive;
            if(Reference!=null)Reference.Stopped-=LostDrive;
            if(other!=null)
            {
                primary.Invalidated-=PrimaryFailed;
                other.Invalidated-=ReferenceFailed;
            }
            disposed=true;
        }
        Stopped?.Invoke(this);
    }
}
