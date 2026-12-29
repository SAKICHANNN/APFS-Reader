using System.Diagnostics;
using System.IO.Pipes;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using Microsoft.Win32.SafeHandles;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalScaleTests(string root,Action<FreshImage>? inspect=null)
    {
        MountRuntime.Prepare();
        RunLocalScale(root,inspect);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void RunLocalScale(string root,Action<FreshImage>? inspect)
    {
        int before=count;
        ChangedDirectoryNames();
        LocalFilePublication();
        LocalDirectoryPublication();
        var watch=Stopwatch.StartNew();
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","local-scale-"+Guid.NewGuid().ToString("N"))).FullName;
        var created=LocalDrives.Create(Path.Combine(dir,"Scale.apfswork"),"Scale");
        var request=LocalDrives.Connection(created.Workspace);
        using var session=Session.Image(created.Starter.Path);
        var view=session.Inspect(session.Layout.Single());
        var source=session.Read(view.Selection.Volumes.Single());
        session.CheckSpace();
        string identity=session.WorkspaceIdentity();
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        using var handle=new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        var stream=new ContinuationFile(handle);
        using var log=new WorkspaceLog(stream,identity,true);
        log.StartFingerprint();
        Require(log.Fingerprint==created.InitialWorkspaceSha256,"same header as the fresh pair");
        const int limit=LocalDrives.MaxEntries;
        Require(limit==32768 && NativeVolumes.MaxEntries==1536,"separate limits");
        // One real encoded manifest avoids tens of thousands of flushes.
        // Subsequent edits still take the regular journal and replay path.
        string Name(int i)=>i switch
        {
            0=>FirstPeer,1=>LastPeer,2=>AlbumPeer,3=>FilmPeer,
            4=>new string('图',240),5=>new string('z',234)+"📷.jpg",_=>$"IMG_{i:D6}.jpg"
        };
        const ulong first=WorkspaceTree.FirstNew;
        ulong now=WorkspaceTree.Now;
        var names=Enumerable.Range(0,limit).Select(i=>new WorkspaceName(first+(ulong)i,1,Name(i),false,false)).ToArray();
        var files=names.Select(n=>new WorkspaceContent(n.Key,WorkspaceTree.Archive,now,now,now,now,
            WorkspaceData.Original(0))).ToArray();
        files[5]=files[5] with{Attributes=0x2120};
        files[6]=files[6] with{Attributes=0x2020};
        files[7]=files[7] with{Attributes=0x120};
        files[8]=files[8] with{Attributes=0x24};
        files[9]=files[9] with{Attributes=0x2124};
        files[500]=files[500] with{Attributes=WorkspaceTree.ReadOnly|WorkspaceTree.Archive};
        var manifest=new WorkspaceManifest(first+limit,names,files);
        var encoded=manifest.Encode();
        log.Commit(encoded);
        WorkspaceTree Open()
        {
            var tree=new WorkspaceTree(source,log,()=>64L<<30);
            LocalDrives.Bind(request,session,tree,log.Fingerprint,default);
            return tree;
        }
        var tree=Open();
        long generation=log.Generation,length=log.FileBytes;
        string? fingerprint=log.Fingerprint;
        Require(tree.LocalItems==limit && tree.Root.Children!.Count==limit && LocalDrives.Remaining(tree)==LocalDrives.CapacityBytes-limit*4096L,
            "charge every name once");
        var fs=new WorkspaceFileSystem(tree,44,new MountCounters(),message=>throw new Exception(message));
        Require(fs.Create(@"\overflow",0,3,0,[],0,out _,out _,out _,out _)==STATUS_DISK_FULL &&
            log.Generation==generation && log.FileBytes==length && log.Fingerprint==fingerprint && !tree.Failed,
            "entry cap refuses before any append");
        var lengths=new List<long>{length};
        var edit=Stopwatch.StartNew();
        tree.Delete(tree.Find("\\"+Name(37))!);
        lengths.Add(log.FileBytes);
        Require(tree.LocalItems==limit-1,"one entry available after unlink");
        var replacement=tree.Create(@"\replacement.raw",false,0);
        lengths.Add(log.FileBytes);
        tree.Write(replacement,0,[7,2,9,11,16,5,4]);
        lengths.Add(log.FileBytes);
        tree.Rename(tree.Find("\\"+Name(500))!,@"\旅行.jpg",false);
        lengths.Add(log.FileBytes);
        edit.Stop();
        Console.WriteLine("RECORDS  "+string.Join(" ",lengths));
        Require(tree.Generation==generation+4 && !tree.Failed && log.Fingerprint!=fingerprint &&
            tree.Root.Children?.Count==limit,"replace and rename at the limit");
        log.VerifyCommitted(default);
        DirectoryLogChecks(dir,handle,stream,log,identity,lengths);
        var replay=Open();
        var measured=FreshWorkspace.MeasureLocal(replay,replay.Generation,replay.StoredBytes,default);
        using var output=FreshWorkspace.Export(session,replay,fit:true);
        Require(output.Length==measured.Length && measured.Prefix==(output.UsedBytes+(4L<<20)-1)/(4L<<20)*(4L<<20),
            "full catalog size matches the estimate");
        var catalog=InspectFresh(output);
        var expected=names.Select(n=>n.Name).ToHashSet(StringComparer.Ordinal);
        expected.Remove(Name(37));expected.Remove(Name(500));
        expected.Add("replacement.raw");expected.Add("旅行.jpg");
        Require(expected.Count==limit && catalog.Root.Children.Count==limit &&
            catalog.Root.Children.All(n=>expected.Remove(n.Name)) && expected.Count==0,"every exact name after export");
        Require(catalog.Find("旅行.jpg")!.Inode!.Mode==0x8124,"ReadOnly survives rename, replay and export");
        var data=new byte[7];
        catalog.Read(catalog.Find("replacement.raw")!,0,data);
        Require(data.AsSpan().SequenceEqual(new byte[]{7,2,9,11,16,5,4}),"replacement content after export");
        output.VerifyWorkspace();
        inspect?.Invoke(output);
        Require(log.Generation==generation+4 && new FileInfo(created.Workspace).Length==4096,
            "the synthetic journal stayed in memory");
        // For many long names the block table can fill before the 32 GiB
        // logical budget. Both the manager and WinFsp must see that limit.
        using var longLog=new WorkspaceLog(new ContinuationFile(handle),identity,true);
        longLog.StartFingerprint();
        var prefix=new string('图',225);
        var wideNames=names.Select((n,i)=>n with{Name=prefix+i.ToString("D6")}).ToArray();
        var wide=new WorkspaceManifest(first+limit,wideNames,files).Encode();
        longLog.Commit(wide);
        var longTree=new WorkspaceTree(source,longLog,()=>32L<<30);
        LocalDrives.Bind(request,session,longTree,longLog.Fingerprint,default);
        Require(longTree.LocalItems==limit && replay.LocalItems==limit,"counts across replay and wide names");
        long left=LocalDrives.Remaining(longTree);
        long upper=(WorkspaceManifest.WideLimit-wide.Length)/WorkspaceManifest.BlockBytes*(long)WorkspaceData.Page;
        var full=new WorkspaceFileSystem(longTree,45,new MountCounters(),message=>throw new Exception(message));
        Require(WorkspaceManifest.IsWide(wide) && upper<(12L<<30) && left<=upper && left>upper-(2L<<20) &&
            full.GetVolumeInfo(out var info)==0 && info.TotalSize==LocalDrives.CapacityBytes &&
            info.FreeSize==(ulong)left,"directory metadata reduces the reported free bytes");
        longTree.Write(longTree.Find("\\"+wideNames[21].Name)!,0,[1,2,3]);
        Require(LocalDrives.Remaining(longTree)<left && !longTree.Failed,
            "existing files remain editable at the entry cap");
        longLog.VerifyCommitted(default);
        // 32,768 rows of 512 bytes, except the first row saves 106
        // bytes. After the 56-byte envelope exactly 50 bytes remain.
        // A legal 240-unit name can still be too large for this revision.
        using var tightLog=new WorkspaceLog(new ContinuationFile(handle),identity,true);
        tightLog.StartFingerprint();
        string stem=new string('图',140)+"AB";
        var tightNames=names.Select((n,i)=>n with{Name=i==0?new string('图',106)+"ABCD":
            stem+i.ToString("D6")}).ToArray();
        var tight=new WorkspaceManifest(first+limit,tightNames,files).Encode();
        Require(tight.Length==WorkspaceManifest.Limit-50,"exact long-name budget");
        tightLog.Commit(tight);
        var tightTree=new WorkspaceTree(source,tightLog,()=>32L<<30);
        // Retain the exact v1 capacity regression for an older worker.
        tightTree.Bind(new BlankVolumeAdmission((int)((16L<<30)/4096),standalone:true));
        var live=new WorkspaceFileSystem(tightTree,46,new MountCounters(),message=>throw new Exception(message));
        var firstFile=tightTree.Find("\\"+tightNames[0].Name)!;
        string longest="\\"+new string('界',240);
        var previous=(tightLog.FileBytes,tightLog.Generation,tightLog.Fingerprint);
        int refused=0;
        try{tightTree.Rename(firstFile,longest,false);}
        catch(WorkspaceRefused ex){refused=ex.Status;}
        Require(refused==STATUS_DISK_FULL && !tightTree.Failed && tightTree.Find(longest)==null &&
            previous==(tightLog.FileBytes,tightLog.Generation,tightLog.Fingerprint) &&
            tightTree.Find("\\"+tightNames[0].Name)==firstFile && LocalDrives.Remaining(tightTree)==0 &&
            live.GetVolumeInfo(out var zero)==0 && zero.FreeSize==0,"long rename refused before any append");
        tightTree.Rename(tightTree.Find("\\"+tightNames[1].Name)!,@"\a",false);
        tightTree.Rename(firstFile,longest,false);
        var again=new WorkspaceTree(source,tightLog,()=>32L<<30);
        LocalDrives.Bind(request,session,again,tightLog.Fingerprint,default);
        Require(again.AdmissionSpace?.CapacityBytes==32L<<30 && LocalDrives.Remaining(again)>0,
            "a confirmed legacy journal can resume under the new budget");
        Require(again.Find(longest)?.Key==firstFile.Key && again.Find(@"\a")?.Key==first+1 &&
            again.LocalItems==limit && !again.Failed,"shorten another name and retry after a full directory");
        tightLog.VerifyCommitted(default);
        Console.WriteLine($"PASS  {count-before} local drive scale checks, entries {limit}, manifest {encoded.Length}, log {log.FileBytes}");
        Console.WriteLine($"SCALE  image {output.Length}, prefix {measured.Prefix}, four edits {edit.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
    }
}
