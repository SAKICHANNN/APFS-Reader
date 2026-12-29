using System.Runtime.CompilerServices;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalWideTests(string root)
    {
        MountRuntime.Prepare();
        LimitCases.LocalWide(root);
    }

    static partial class LimitCases
    {
        const long WideSize=32L<<30;
        const int WidePages=(int)(WideSize/BlankVolumeAdmission.Page);
        static BlankVolumeAdmission LocalPolicy()=>new(WidePages,standalone:true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void LocalWide(string root)
        {
            int before=count;
            using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
            var source=InspectFresh(image);
            string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","local-wide-"+Guid.NewGuid().ToString("N"))).FullName;
            Reject<ArgumentOutOfRangeException>(()=>new BlankVolumeAdmission(WidePages+1,true),"no unbounded profile");
            FirstEdit(source,Path.Combine(dir,"first-edit"));
            WideAllocation(source,Path.Combine(dir,"allocation"));
            WidePagesAcrossVersions(source,Path.Combine(dir,"versions"));
            WideNamesAndData(source,Path.Combine(dir,"exact"));
            Require(Directory.GetFiles(dir).All(f=>new FileInfo(f).Length==0),"all records stayed in memory");
            Console.WriteLine($"PASS  32 GiB local quota and mixed directory, {count-before} checks");
        }

        static void FirstEdit(Catalog source,string path)
        {
            const long starter=4L<<20,header=4096;
            long minimum=LocalDrives.MinimumFreeBytes;
            Require(minimum==(166L<<20)+21*header,"wide minimum includes empty file and first data record");
            long afterStarter=minimum-starter;
            LocalDrives.RequireFirstWrite(afterStarter,needsHeader:true);
            LocalDrives.RequireFirstWrite(afterStarter-header,needsHeader:false);
            Reject<IOException>(()=>LocalDrives.RequireFirstWrite(afterStarter-1,true),"short before header");
            Reject<IOException>(()=>LocalDrives.RequireFirstWrite(afterStarter-header-1,false),"short before publication");

            using var log=new WorkspaceLog(new MemoryLog(path),Pin,true);
            // Decrease the host quota after each real append. A fixed
            // callback here would conceal the separate cost of creation.
            long available=afterStarter;
            var tree=new WorkspaceTree(source,log,()=>available-log.FileBytes);
            tree.Bind(LocalPolicy());
            var fs=new WorkspaceFileSystem(tree,75,new MountCounters(),e=>throw new Exception(e));
            Reject<ArgumentOutOfRangeException>(()=>LocalDrives.EstimateSpace(-1),"negative host space");
            foreach(long host in new long[]{0,minimum-1,minimum,minimum+4095,minimum+4096,1L<<30,
                16L<<30,WideSize,(34L<<30)+minimum,long.MaxValue})
            {
                available=host-starter;
                var forecast=LocalDrives.EstimateSpace(host);
                Require(forecast.HostFreeBytes==host && forecast.CanCreate==(host>=minimum),
                    "check selected host availability");
                Require(fs.GetVolumeInfo(out var volume)==0 && forecast.InitialFreeBytes==
                    (forecast.CanCreate?(long)volume.FreeSize:0),"estimate matches the empty drive");
                if(host==WideSize)Require(forecast.InitialFreeBytes<host,"framing and snapshot reduce usable space");
                if(host==long.MaxValue)Require(forecast.InitialFreeBytes==WideSize,"logical drive limit");
            }
            available=afterStarter;
            var file=tree.Create(@"\first",false,0,Page);
            var block=new byte[Page];
            new Random(902).NextBytes(block);
            Require(log.FileBytes==3*header && tree.ReportedFreeBytes==Page,"exact room for a framed block");
            var pick=LocalDrives.EstimateCopy([("first",Page)]);
            Require(pick.MinimumHostBytes==starter+log.FileBytes+WorkspaceTree.SnapshotReserve(wide:true)+
                header+17*header && pick.HasRoom(LocalDrives.EstimateSpace(available+starter)),
                "selected file floor matches the running journal");
            available--;
            long prior=tree.Generation,bytes=log.FileBytes;
            Reject<WorkspaceRefused>(()=>tree.Write(file,0,block),"first block one byte short");
            Require(file.Length==0 && tree.Generation==prior && log.FileBytes==bytes && !tree.Failed &&
                tree.ReportedFreeBytes<Page,"declined write left the initial file intact");
            available++;
            tree.Write(file,0,block);
            log.VerifyCommitted();
            var cold=new WorkspaceTree(source,log,()=>available-log.FileBytes);
            cold.Bind(LocalPolicy());
            byte[] check=new byte[Page];
            Require(cold.Read(cold.Find(@"\first")!,0,check)==Page && check.AsSpan().SequenceEqual(block) &&
                cold.ReportedFreeBytes==0,"minimum permits a complete, readable first write");
        }

        static void WideAllocation(Catalog source,string path)
        {
            using var log=new WorkspaceLog(new MemoryLog(path),Pin,true);
            long free=64L<<30;
            var tree=new WorkspaceTree(source,log,()=>free);
            long prior=tree.FreeBytes;
            tree.Bind(LocalPolicy());
            Require(tree.FreeBytes==prior-(16L<<20) && tree.ReportedFreeBytes>WideSize,
                "extra snapshot reserve before first write");
            var fs=new WorkspaceFileSystem(tree,72,new MountCounters(),e=>throw new Exception(e));
            const ulong limit=(ulong)WideSize-4096;
            Require(fs.GetVolumeInfo(out var start)==0 && start.FreeSize==WideSize && start.TotalSize==WideSize,
                "wide volume information");
            Require(fs.Create(@"\too-large",0,3,0,[],limit+1,out _,out _,out _,out _)==STATUS_DISK_FULL &&
                tree.Generation==0 && tree.Find(@"\too-large")==null,"refuse oversized create before commit");
            Require(fs.Create(@"\copy",0,3,0,[],limit,out var node,out var desc,out var info,out _)==0 &&
                info.FileSize==0 && info.AllocationSize==limit,"largest allocation including name");
            var file=tree.Find(@"\copy")!;
            tree.Write(file,0,[9,8,7]);
            long version=tree.Generation,bytes=tree.StoredBytes;
            var plan=WorkspaceTree.AllocationCost(limit,true);
            Require(plan.Blocks==524288 && plan.Bytes==WideSize+2L*1024*1024*1024-4096,
                "exact framed bytes for the final partial page");
            free-=tree.FreeBytes-plan.Bytes+1;
            Require(fs.Overwrite(node,desc,0,true,limit,out _)==STATUS_DISK_FULL &&
                fs.Overwrite(node,desc,0,true,limit+1,out _)==STATUS_DISK_FULL &&
                tree.Generation==version && tree.StoredBytes==bytes && !tree.Failed,
                "one byte short for framing or over logical capacity must not overwrite");
            Span<byte> seen=stackalloc byte[3];
            Require(tree.Read(file,0,seen)==3 && seen.SequenceEqual(new byte[]{9,8,7}),"old file retained");
            free++;
            Require(fs.Overwrite(node,desc,0,true,limit,out var empty)==0 && empty.FileSize==0 &&
                empty.AllocationSize==limit,"exact journal room");
            Require(fs.SetFileSize(node,desc,0,true,out _)==0 &&
                fs.SetFileSize(node,desc,limit,true,out var grown)==0 && grown.AllocationSize==limit &&
                fs.SetFileSize(node,desc,limit+1,true,out _)==STATUS_DISK_FULL,
                "grow allocation and refuse extra page");
            Require(fs.SetFileSize(node,desc,limit,false,out var full)==0 && full.FileSize==limit &&
                fs.GetVolumeInfo(out var end)==0 && end.FreeSize==0,"exact end of file");
            fs.Cleanup(node,desc,@"\copy",0);
            fs.Close(node,desc);
            log.VerifyCommitted();
            var restored=new WorkspaceTree(source,log,()=>free);
            restored.Bind(LocalPolicy());
            Require(restored.Find(@"\copy")!.Length==(long)limit && restored.AdmissionSpace!.Value.RemainingBytes==0,
                "sparse logical limit after replay");
        }

        static void WidePagesAcrossVersions(Catalog source,string path)
        {
            using var log=new WorkspaceLog(new MemoryLog(path),Pin,true);
            var input=new SortedDictionary<long,WorkspaceChunk>();
            for(int i=0;i<WorkspaceData.MaxBlocks;i++)input.Add(i,log.Append([5]));
            const long boundary=16L<<30;
            var original=new WorkspaceData(boundary,0,input);
            ulong t=WorkspaceTree.Now;
            var item=new WorkspaceContent(First,WorkspaceTree.Archive,t,t,t,t,original);
            log.Commit(new WorkspaceManifest(First+1,[new(First,1,"video",false,false)],[item]).Encode());
            Require(log.Metadata!.AsSpan().StartsWith("APFSMAN2"u8),"initial legacy table");
            var tree=new WorkspaceTree(source,log,()=>64L<<30);
            tree.Bind(LocalPolicy());
            tree.Write(tree.Find(@"\video")!,boundary,[6,7,8]);
            Require(WorkspaceManifest.IsWide(log.Metadata!),"first v3 page");
            log.VerifyCommitted();
            var reopen=new WorkspaceTree(source,log,()=>64L<<30);
            Reject<InvalidDataException>(()=>new WorkspaceFileSystem(reopen,48,new MountCounters(),_=>{}),
                "cannot attach wide journal as ordinary drive");
            Reject<InvalidDataException>(()=>reopen.Bind(new BlankVolumeAdmission(WidePages/2,standalone:true)),
                "cannot downgrade profile");
            reopen.Bind(LocalPolicy());
            var file=reopen.Find(@"\video")!;
            byte[] result=new byte[4];
            Require(reopen.Read(file,boundary-1,result)==4 && result.AsSpan().SequenceEqual(new byte[]{0,6,7,8}),
                "read across the legacy boundary");
            reopen.Write(file,boundary+2,[9]);
            Require(reopen.Read(file,boundary,result)==3 && result[2]==9,"overwrite after cold start");
            reopen.Resize(file,boundary-4096);
            log.VerifyCommitted();
            var smaller=new WorkspaceTree(source,log,()=>64L<<30);
            smaller.Bind(new BlankVolumeAdmission(WidePages/2,true));
            Require(log.Metadata!.AsSpan().StartsWith("APFSMAN2"u8) &&
                smaller.Read(smaller.Find(@"\video")!,0,result)==4 && result[0]==5,"back to v2 after truncate");
        }

        static void WideNamesAndData(Catalog source,string path)
        {
            using var log=new WorkspaceLog(new MemoryLog(path),Pin,true);
            var start=new WorkspaceTree(source,log,()=>64L<<30);
            const int n=32768,spare=50;
            string stem=new('图',212);
            ulong t=WorkspaceTree.Now;
            var names=Enumerable.Range(0,n).Select(i=>new WorkspaceName(First+(ulong)i,1,
                stem+i.ToString("D6"),false,false)).ToArray();
            var files=names.Select(r=>new WorkspaceContent(r.Key,WorkspaceTree.Archive,t,t,t,t,
                WorkspaceData.Original(0))).Append(start.Root.Info).ToArray();
            int space=WorkspaceManifest.WideLimit-WorkspaceManifest.Envelope-WorkspaceManifest.ContentBytes-
                n*(WorkspaceManifest.SizeOf(names[0])+WorkspaceManifest.FileSize(0))-spare;
            int extra=space%WorkspaceManifest.BlockBytes;
            names[1]=names[1] with{Name=names[1].Name+new string('界',extra/3)+new string('a',extra%3)};
            var pages=new SortedDictionary<long,WorkspaceChunk>();
            for(int i=0;i<space/WorkspaceManifest.BlockBytes;i++)pages.Add(i,log.Append([5]));
            files[0]=files[0] with{Data=new WorkspaceData(pages.Count*(long)Page,0,pages)};
            var encoded=new WorkspaceManifest(First+n,names,files).Encode();
            Require(encoded.Length==WorkspaceManifest.WideLimit-spare,"50 bytes left in wide manifest");
            log.Commit(encoded);
            var tree=new WorkspaceTree(source,log,()=>64L<<30);
            tree.Bind(LocalPolicy());
            var fs=new WorkspaceFileSystem(tree,74,new MountCounters(),e=>throw new Exception(e));
            var target=tree.Find("\\"+names[0].Name)!;
            Require(fs.GetVolumeInfo(out var info)==0 && info.TotalSize==WideSize && info.FreeSize==0 &&
                tree.AdmissionSpace!.Value.RemainingBytes>0,"manifest bound before logical limit");
            var selection=names.Select((name,i)=>(name.Name,i==0?target.Length:0L)).ToArray();
            var measured=LocalDrives.EstimateCopy(selection);
            Require(measured.FitsDrive && measured.DriveBytes==WideSize-tree.AdmissionSpace!.Value.RemainingBytes,
                "selection matches the logical budget of all 32768 files");
            selection[0].Item2++;
            Require(LocalDrives.EstimateCopy(selection).Limit==LocalCopyLimit.Metadata,
                "the next dense row would cost 52 bytes with 50 left");
            CheckCallback(tree,target.Path,(ulong)target.Length,STATUS_DISK_FULL);
            selection[0].Name="short";
            Require(LocalDrives.EstimateCopy(selection).FitsDrive,"shortening a name makes room");
            tree.Write(target,0,[7]);
            tree.Rename(target,@"\short",false);
            tree.Write(target,target.Length,[6]);
            log.VerifyCommitted();
            var again=new WorkspaceTree(source,log,()=>64L<<30);
            again.Bind(LocalPolicy());
            var saved=again.Find(@"\short")!;
            byte[] data=new byte[1];
            Require(again.Read(saved,0,data)==1 && data[0]==7 &&
                again.Read(saved,saved.Length-1,data)==1 && data[0]==6 &&
                again.LocalItems==n && !again.Failed,"reuse a row, release metadata, then append and reopen");
        }
    }
}
