namespace Apfs.Core;

// One blocking Windows wait per open bundle in the desktop/CLI session. No
// directory polling and no file reads. The owner always joins this wait before
// disposing either native notification handle (including initialization errors).
internal sealed class BundleMonitor:IDisposable
{
    sealed class Borrowed:WaitHandle
    {
        internal Borrowed(BundleWatch owner)
            =>SafeWaitHandle=new(owner.DangerousGetHandle(),ownsHandle:false);
    }
    static int live;
    internal static int Active=>Volatile.Read(ref live);
    readonly ManualResetEvent stop=new(false);
    readonly Thread worker;

    internal BundleMonitor(BundleWatch parent,BundleWatch bands,Action signal)
    {
        try
        {
            worker=new Thread(()=>
            {
                Interlocked.Increment(ref live);
                bool changed;
                try
                {
                    using var main=new Borrowed(parent);
                    using var parts=new Borrowed(bands);
                    changed=WaitHandle.WaitAny([stop,main,parts])!=0;
                }
                catch(Exception){changed=true;} // monitoring failure also invalidates the view
                finally{GC.KeepAlive(parent);GC.KeepAlive(bands);Interlocked.Decrement(ref live);}
                // signal may only flag the view and enqueue notification. Never
                // take a session, catalog, or source lock on the waiting thread.
                if(changed)signal();
            },262144){IsBackground=true,Name="APFS Reader | Sparse bundle"};
            worker.Start();
        }
        catch{stop.Dispose();throw;}
    }
    public void Dispose()
    {
        stop.Set();
        worker.Join();
        stop.Dispose();
    }
}
