using Apfs.Mount;
using Apfs.Reader;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void NewDriveSpaceTests()
    {
        int before=count;
        const int block=4096;
        const ulong first=WorkspaceTree.FirstNew;
        var time=(ulong)DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc();

        // Independently ask the live admission policy for the first size
        // which accepts this manifest. No disk image or mount is needed.
        void Check(long[] lengths,int folders=0)
        {
            int entries=lengths.Length+folders;
            var names=new WorkspaceName[entries];
            var data=new WorkspaceContent[entries];
            for(int i=0;i<entries;i++)
            {
                bool folder=i>=lengths.Length;
                ulong key=first+(uint)i;
                names[i]=new(key,1,"Item"+i,folder,false);
                data[i]=new(key,folder?WorkspaceTree.Directory:WorkspaceTree.Normal,time,time,time,time,
                    folder?null:new WorkspaceData(lengths[i],0,[]));
            }
            var manifest=new WorkspaceManifest(first+(uint)entries,names,data);
            int? expected=null;
            foreach(int size in NativeVolumes.SizesMiB)
            {
                var policy=new BlankVolumeAdmission((int)(NativeVolumes.CapacityBytes(size)/block));
                try
                {
                    long free=policy.Check(manifest);
                    long used=block*(entries+lengths.Sum(n=>(n+block-1)/block));
                    Require(free==policy.CapacityBytes-used,"files and folders are charged separately");
                    expected=size;
                    break;
                }
                catch(WorkspaceRefused e) when(e.Status==STATUS_DISK_FULL){}
            }
            Require(expected==NativeVolumes.MinimumImageMiB(lengths,folders),"suggest the first admitted size");
        }

        Check([]);
        foreach(int mib in NativeVolumes.SizesMiB)
        {
            long max=NativeVolumes.MaxFileBytes(mib);
            Require(max==NativeVolumes.CapacityBytes(mib)-block && max%block==0 &&
                NativeVolumes.MinimumImageMiB([max])==mib && NativeVolumes.MinimumImageMiB([max+1])!=mib,
                "one file fills a drive exactly at its advertised limit");
            Console.WriteLine($"SPACE  {mib} MiB  fileBytes={max}  localBytes={NativeVolumes.MinimumFreeBytes(mib)}");
            foreach(long delta in new long[]{-1,0,1})
            {
                Check([max+delta]);
                Check([max-3*block+delta,1],1);
                Check([max-4*block+delta,0,block],1);
            }
        }
        Check(new long[1536]);
        Check(new long[1536],1);
        Check([],1536);
        var random=new Random(1293);
        for(int i=0;i<96;i++)
            Check(Enumerable.Range(0,i%19).Select(_=>random.NextInt64(400_000_000)).ToArray(),i%7);
        Require(NativeVolumes.MinimumImageMiB([0],int.MaxValue)==null &&
            NativeVolumes.MinimumImageMiB(Enumerable.Repeat(long.MaxValue,1536).ToArray())==null,
            "oversized counts and lengths cannot wrap into the smallest drive");
        Reject<ArgumentOutOfRangeException>(()=>NativeVolumes.MinimumImageMiB([], -1),"negative folders");
        Reject<ArgumentOutOfRangeException>(()=>NativeVolumes.MinimumImageMiB([long.MaxValue,-1]),"negative length");
        Reject<ArgumentException>(()=>NativeVolumes.MaxFileBytes(65536),"offline-only layout");
        Console.WriteLine($"PASS  {count-before} new drive space checks");
    }
}
