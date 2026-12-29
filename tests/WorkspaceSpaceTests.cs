using Apfs.Core;
using Apfs.Mount;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class LimitCases
    {
        static void ReportedSpace(string dir,Catalog source)
        {
            using var file=new MemoryLog(Path.Combine(dir,"space"));
            using var log=new WorkspaceLog(file,Pin,true);
            const long unit=4096,reserved=(146L<<20)+unit;
            long available=long.MaxValue;
            var tree=new WorkspaceTree(source,log,()=>available);
            var fs=new WorkspaceFileSystem(tree,55,new MountCounters(),msg=>throw new Exception(msg));
            long Read()
            {
                Require(fs.GetVolumeInfo(out var report)==0 &&
                    report.FreeSize==(ulong)tree.ReportedFreeBytes && report.FreeSize%unit==0 &&
                    report.TotalSize==report.FreeSize+(ulong)log.FileBytes,"drive and manager agree on new data space");
                return checked((long)report.FreeSize);
            }
            long entire=Read();
            Require(entire>16L<<30 && entire<20L<<30 && entire%Page==0,"bounded by the shared manifest");
            var empty=tree.Find(@"\empty")!;
            tree.CanDelete(empty);
            Require(Read()==entire,"a deletion probe consumes no reported space");
            empty.DeletePending=true;
            Require(Read()<entire,"reserve a pending source deletion");
            empty.DeletePending=false;
            Require(Read()==entire,"canceling a deletion restores estimated space");
            tree.Write(empty,0,[7]);
            Require(Read()<=entire-Page,"a local block uses a table entry");
            tree.Resize(empty,0);
            for(long raw=0;raw<=53;raw++)
            {
                available=reserved+raw*unit;
                long bytes=Read();
                // Independent reference. Find the largest whole allocation
                // unit whose actual append plan fits in this much storage.
                int length=0;
                var model=WorkspaceData.Original(0);
                while(model.WriteCost(0,length+(int)unit).Bytes<=raw*unit)length+=(int)unit;
                Require(bytes==length && bytes<=tree.FreeBytes,"exact aligned payload at journal page "+raw);
                available+=unit-1;
                Require(Read()==bytes,"partial journal pages cannot increase data space");
            }
            foreach(long broken in new[]{long.MinValue,-1L,0L,reserved-1,reserved,reserved+unit})
            {
                available=broken;
                Require(Read()==0,"none available or too small for a full allocation unit");
            }
            const int size=8*Page;
            available=reserved+8L*17*unit;
            Require(Read()==size,"advertised contiguous payload");
            Refused(tree,STATUS_DISK_FULL,()=>tree.Write(empty,0,new byte[size+1]),"one byte beyond available log");
            tree.Write(empty,0,new byte[size]);
            Require(empty.Length==size,"the advertised payload is writable");
            available=reserved+unit;
            Require(Read()==0,"other processes can consume remaining space");
            tree.Resize(empty,0);
            Require(tree.Replay(source).Find(empty.Path)?.Length==0,"zero reported space does not prevent truncation");
            log.VerifyCommitted();
            Console.WriteLine("PASS  Windows workspace capacity, 54 journal boundaries, metadata and truncated writes");
        }
    }
}
