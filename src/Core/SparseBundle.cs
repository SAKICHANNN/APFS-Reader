using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
namespace Apfs.Core;

internal sealed class SparseBundle:ISparseSource
{
    public SparseDetails Details {get;}
    public long Length=>layout.Size;
    internal string Folder=>root.Folder;
    internal bool Failed=>failed;
    internal int OpenBands=>cache.Count;

    readonly object gate=new();
    readonly InputPath root;
    readonly SafeFileHandle bands;
    readonly BundleWatch parentWatch,bandWatch;
    readonly LocalStamp rootStamp,bandStamp;
    readonly List<BundleMember> settings=[];
    readonly BundleLayout layout;
    readonly BandIndex inventory;
    readonly BandFiles cache;
    BundleMonitor? monitor;
    volatile bool failed;
    bool closed;

    internal SparseBundle(string path,CancellationToken cancel=default)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("稀疏包需要 Windows 本地目录检查。");
        root=new(path,cancel);
        try
        {
            if(!root.Folder.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择以 .sparsebundle 结尾的稀疏包文件夹。");
            string folder=Path.Combine(root.Folder,"bands");
            // A freshly populated NTFS directory can publish a deferred LAST_WRITE
            // event on its first directory-handle close. Do the non-authoritative
            // path probe before the watch. Reopen, pin and inventory from scratch
            // under both watches. No event after the baseline is suppressed.
            WindowsInput.Open(folder,true,exact:true)!.Dispose();
            parentWatch=new(root.Folder);
            rootStamp=WindowsInput.Stamp(root.Handle,true);
            // Fixed metadata order is part of the component digest specification.
            // Never read token bytes. Nonempty markers are outside the supported subset.
            var info=Meta("Info.plist",required:true)!;
            var backup=Meta("Info.bckup");
            Meta("token",empty:true);
            Meta("lock",empty:true);
            layout=info.Parse();
            if(backup!=null && backup.Parse()!=layout)
                throw new InvalidDataException("稀疏包的主配置与备份互相矛盾。");
            bands=WindowsInput.Open(folder,true,exact:true,list:true)!;
            bandWatch=new(folder);
            bandStamp=WindowsInput.Stamp(bands,true);
            if(rootStamp.Key.Volume!=bandStamp.Key.Volume)throw new IOException("分片目录与稀疏包不在同一卷上。");
            cache=new(folder);
            inventory=new(layout,bands,bandStamp.Key.Volume,cancel);
            long extra=settings.Sum(m=>m.Length);
            if(inventory.Used>long.MaxValue-extra)throw new InvalidDataException("稀疏包总大小超出支持范围。");
            Details=new("SPARSEBUNDLE v1",inventory.Used+extra,Length,layout.Band,layout.Count,inventory.Rows.Count,
                Length-inventory.Covered,inventory.Covered-inventory.Used,true,backup!=null);
            Stable();
        }
        catch{Dispose();throw;}
    }
    BundleMember? Meta(string name,bool empty=false,bool required=false)
    {
        var handle=root.OpenFile(name,exact:true,probe:empty,allowAbsent:!required);
        if(handle==null)return null;
        var file=new BundleMember(name,handle);
        settings.Add(file);
        if(empty && file.Length!=0)
            throw new NotSupportedException("稀疏包的保护或锁定标记非空。仅支持未加密、未锁定的本地包。");
        return file;
    }
    void Guard()
    {
        ObjectDisposedException.ThrowIf(closed,this);
        if(failed)throw new IOException("稀疏包的原始视图已失效，请重新打开。");
        parentWatch.Check();
        bandWatch.Check();
    }

    internal void Subscribe(Action changed)
    {
        lock(gate)
        {
            if(monitor!=null)throw new InvalidOperationException("当前稀疏包已有监测。");
            Stable();
            monitor=new(parentWatch,bandWatch,()=>
            {
                failed=true;
                ThreadPool.UnsafeQueueUserWorkItem(static notify=>notify(),changed,preferLocal:false);
            });
            Guard();
        }
    }
    void Stable()
    {
        Guard();
        if(rootStamp!=WindowsInput.Stamp(root.Handle,true) || bandStamp!=WindowsInput.Stamp(bands,true))
            throw new IOException("稀疏包目录状态已变化，不能继续使用当前视图。");
        foreach(var m in settings)m.Check();
        cache.Check();
        Guard();
    }

    void IBufferedSource.BeginPass(bool checkLayout,CancellationToken cancel)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            try{if(checkLayout)Stable();else Guard();}
            catch{failed=true;throw;}
        }
    }
    public void Read(long offset,Span<byte> destination)
    {
        Bounds.Require(Length,offset,destination.Length);
        lock(gate)
        {
            try
            {
                Guard();
                while(!destination.IsEmpty)
                {
                    long number=Math.DivRem(offset,layout.Band,out long within);
                    int take=(int)Math.Min(layout.Band-within,destination.Length);
                    int supplied=0;
                    if(inventory.Lookup(number,out var row))
                    {
                        var band=cache.Get(row);
                        supplied=(int)Math.Clamp(band.Length-within,0L,take);
                        if(supplied>0)band.Read(within,destination[..supplied]);
                    }
                    if(supplied!=take)destination[supplied..take].Clear();
                    destination=destination[take..];
                    offset+=take;
                }
                Guard();
            }
            catch{failed=true;throw;}
        }
    }

    // Component stream (ASCII): prefix + name NUL decimal-length NUL lowercase-SHA256 LF.
    // Fixed metadata order, then numeric band order. No path comes from untrusted XML.
    string Components(ImageScanner scanner,CancellationToken cancel)
    {
        using var result=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        result.AppendData("APFS Reader sparsebundle v1\n"u8);
        long progress=0;
        void Add(BundleMember file)
        {
            Guard();
            file.Check();
            string hash=scanner.Stored(file,null,"核对稀疏包中的配置和分片",progress,Details.StoredBytes);
            file.Check();
            var row=FormattableString.Invariant($"{file.Name}\0{file.Length}\0{hash}\n");
            result.AppendData(Encoding.ASCII.GetBytes(row));
            progress+=file.Length;
        }
        foreach(var file in settings)Add(file);
        foreach(var row in inventory.Rows)
        {
            cancel.ThrowIfCancellationRequested();
            Add(cache.Get(row));
        }
        if(progress!=Details.StoredBytes)throw new IOException("未能读完所有已登记的稀疏包成员。");
        return Convert.ToHexStringLower(result.GetHashAndReset());
    }

    public ImageVerification Verify(ImageScanner scanner,CancellationToken cancel)
    {
        lock(gate)
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                Stable();
                string components=Components(scanner,cancel);
                Stable();
                string logical=scanner.Stored(this,null,"核对还原后的逻辑扇区");
                Stable();
                return new(Details.StoredBytes,Length,components,logical,null,false,0,0){Sparse=Details};
            }
            catch(OperationCanceledException){throw;}
            catch{failed=true;throw;}
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(closed)return;
            closed=true;
            monitor?.Dispose();
            cache?.Dispose();
            bandWatch?.Dispose();
            bands?.Dispose();
            foreach(var f in settings)f.Dispose();
            parentWatch?.Dispose();
            root.Dispose();
        }
    }
}
