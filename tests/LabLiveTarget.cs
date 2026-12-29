using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Images;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Mount;

// Lab-only, non-reopenable block container. The .apfswork suffix is used
// solely for CREATE_NEW and the verified parent locks, never for a journal.
// No output path, image bytes, stream or existing file can be adopted.
internal sealed class LabLiveTarget:IDisposable
{
    const int Block=4096;
    readonly LabCycleOrigin origin;
    readonly WorkspaceFileGuard guard;
    readonly object gate=new();
    readonly int size;
    bool busy,disposed,failed;
    int generation;
    string digest;
    internal string Folder {get;}
    internal string FileName {get;}=Guid.NewGuid().ToString("N")+".apfswork";
    // On failure these describe the last verified endpoint, not the possibly
    // interrupted bytes remaining in the isolated file.
    internal string CurrentSha256 {get{lock(gate)return digest;}}
    internal int Generation {get{lock(gate)return generation;}}
    internal bool Failed {get{lock(gate)return failed;}}

    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateDirectory(string path,nint security);

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("Live COW test: "+reason);
    }
    static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));

    internal LabLiveTarget(LabCycleOrigin origin)
    {
        this.origin=LabCycleOrigin.Checked(origin);
        size=origin.MiB<<20;
        string project=Environment.CurrentDirectory;
        Need(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(project,dedicated:true) &&
            typeof(LabLiveTarget).Assembly.Location.StartsWith(
                Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "expected the local test assembly in its own project worktree");
        string artifacts=Path.Combine(project,"artifacts");
        using var pinned=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        Folder=Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
        if(!CreateDirectory(Folder,0))throw new IOException("Cannot create an exclusive test folder.");
        using var folderPin=new InputPath(Folder);
        guard=WorkspaceFileGuard.Open(Path.Combine(Folder,FileName),true);
        try
        {
            Need(guard.Stream.Length==0 && guard.AvailableBytes()>=size+(128L<<20),"new file or free space");
            using var blank=new FreshImage(origin.MiB,origin.Container,origin.Volume,origin.Label,origin.Created,[],
                static (_,_,_)=>throw new InvalidOperationException("No external content on a blank target."));
            byte[] seed=new byte[size];
            blank.Read(0,seed);
            digest=LabCycle.BlankSha256(origin);
            Need(Hash(seed)==digest,"unexpected initial bytes");
            guard.Stream.Write(seed);
            guard.Stream.Flush(true);
            var read=new byte[size];
            Read(read,digest);
            Need(read.AsSpan().SequenceEqual(seed),"initial readback");
            Inspect(read,1);
            generation=1;
        }
        catch{guard.Dispose();throw;}
    }

    static void Inspect(byte[] bytes,int xid)
    {
        using var source=new Apfs.Tests.BufferSource(bytes);
        var box=new Container(source);
        Need(box.Latest.Xid==(ulong)xid && box.Checkpoints.Count==Math.Min(xid,3),"unexpected checkpoint window");
        int expected=xid;
        foreach(var checkpoint in box.Checkpoints)
        {
            var view=box.Inspect(checkpoint);
            var catalog=view.Read(view.Volumes.Single());
            Need(checkpoint.Xid==(ulong)expected-- && !catalog.Partial && catalog.Volume.Xid==checkpoint.Xid &&
                catalog.VolumeSpace.Consistent && view.CheckSpace(catalog).Consistent &&
                catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"invalid retained catalog or allocation");
            catalog.Verify();
        }
    }

    void Ready()
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(failed || busy)
            {
                failed=true;
                throw new InvalidOperationException("Live COW target failed or re-entered.");
            }
            busy=true;
        }
    }

    void CheckActive()
    {
        lock(gate)
            if(failed || disposed)throw new InvalidOperationException("Live COW target was interrupted.");
    }

    // Never hold gate over a callback. An overlapping operation poisons even
    // the outer call, including when the callback swallowed the inner error.
    T Exclusive<T>(Func<T> operation,LabCycle? publish=null)
    {
        Ready();
        try
        {
            T result=operation();
            lock(gate)
            {
                CheckActive();
                if(publish!=null)
                {
                    digest=publish.FinalSha256;
                    generation=publish.Generation;
                }
                busy=false;
            }
            return result;
        }
        catch
        {
            lock(gate)
            {
                failed=true;
                busy=false;
                if(disposed)guard.Dispose();
            }
            throw;
        }
    }

    void Read(byte[] bytes,string expected)
    {
        CheckActive();
        var file=guard.Stream;
        Need(file.Length==size,"wrong physical size");
        file.Position=0;
        file.ReadExactly(bytes);
        Need(Hash(bytes)==expected,"physical digest mismatch");
    }

    internal byte[] ReadVerified()=>Exclusive(()=>
    {
        var bytes=new byte[size];
        Read(bytes,digest);
        return bytes;
    });

    internal string Publish(LabCycle plan,Action<LabCycleStage>? beforeFlush=null)=>Exclusive(()=>
    {
        ArgumentNullException.ThrowIfNull(plan);
        Need(plan.Origin==origin && plan.ExpectedSize==size && plan.Generation==generation+1 &&
            plan.PreviousSha256==digest,"unexpected source or generation");
        var batches=plan.Plan();
        var bytes=new byte[size];
        var page=new byte[Block];
        var file=guard.Stream;
        Read(bytes,digest);
        plan.VerifyPlan(bytes,batches);
        string expected=digest;
        foreach(var batch in batches)
        {
            Read(bytes,expected);
            var after=plan.Snapshot(batch.Stage);
            expected=Hash(after);
            foreach(var write in batch.Pages)
            {
                CheckActive();
                int at=checked(write.Block*Block);
                file.Position=at;
                file.ReadExactly(page);
                Need(Hash(page)==write.BeforeSha256 && page.AsSpan().SequenceEqual(bytes.AsSpan(at,Block)) &&
                    write.After.Span.SequenceEqual(after.AsSpan(at,Block)),"page mismatch");
                file.Position=at;
                file.Write(write.After.Span);
            }
            CheckActive();
            beforeFlush?.Invoke(batch.Stage);
            CheckActive();
            file.Flush(true); // retain the full seven boundaries, even when a phase has no changed pages
            Read(bytes,expected);
            Need(bytes.AsSpan().SequenceEqual(after),"full stage readback");
        }
        Need(expected==plan.FinalSha256,"final plan mismatch");
        Read(bytes,plan.FinalSha256);
        Inspect(bytes,plan.Generation);
        return expected;
    },plan);

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            if(busy){failed=true;return;} // active owner releases the handle on its failure path
            try{guard.Dispose();}
            catch{failed=true;throw;}
        }
    }
}
