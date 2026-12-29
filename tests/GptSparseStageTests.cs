using System.Security.Cryptography;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // The real writable file path with no mount, driver or device. Keep a
    // separate space budget from the larger multi-image fault matrix.
    public static void GptSparseStageTests()
    {
        int before=count;
        string root=PrivatePartitionFolder();
        const int capacity=192;
        Require(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace>768L*MiB,
            "space for two complete images and a margin");
        using var blank=ChunkVolumeCases.Create(capacity);
        using var second=ChunkVolumeCases.Next(blank,2);
        using var latest=ChunkVolumeCases.Next(second,3);
        foreach(int sector in new[]{512,4096})
        {
            var disk=NativeDiskLayout.New(sector,capacity*MiB);
            var frame=new GptEnvelope(disk);
            string Name(string prefix)=>Path.Combine(root,$"{prefix}-{sector}.img");
            string path=Name("sparse");
            WorkspaceFileGuard.PreviewDisk(path,disk);
            Require(!File.Exists(path),"preflight creates no disk");
            string partition,whole;
            using(var stage=FreshImageFile.StartChunks(path,blank,out var first,disk:disk))
            {
                using(first)Require(first.Length==disk.PartitionBytes,"partition-relative blank");
                using(var current=stage.ReviseChunks(blank,second))
                    Require(current.Length==disk.PartitionBytes,"partition-relative revision");
                using var last=stage.ReviseChunks(second,latest);
                partition=stage.FinishChunks(latest,last);
                whole=stage.FinalDiskDigest();
                Require(!File.Exists(path) && partition==latest.View.Sha256() && partition!=whole,
                    "unpublished disk with an exact logical partition");
                stage.CommitChunks(latest,partition);
            }

            long allocated=Allocated(path);
            Require(File.GetAttributes(path).HasFlag(FileAttributes.SparseFile) &&
                new FileInfo(path).Length==disk.DiskBytes && allocated>=2L*MiB && allocated<64L*MiB,
                "only populated windows and GPT padding require host storage");
            using(var stored=File.OpenRead(path))
            {
                Require(Convert.ToHexString(SHA256.HashData(stored))==whole,"complete disk hash");
                var pad=new byte[NativeDiskLayout.Padding];
                stored.Position=0;
                stored.ReadExactly(pad);
                Require(frame.Leading.SequenceEqual(pad),"unaltered primary GPT");
                stored.Position=disk.PartitionStart+disk.PartitionBytes;
                stored.ReadExactly(pad);
                Require(frame.Trailing.SequenceEqual(pad),"unaltered backup GPT");
            }
            using(var source=Session.Image(path))
            {
                var part=source.Layout.Single();
                var view=source.Inspect(part);
                var tree=source.Read(view.Selection.Volumes.Single());
                var entry=tree.Root.Descendants().Single(e=>e.ObjectId==18);
                var data=new byte[17];
                tree.Read(entry,0,data);
                var space=source.CheckSpace();
                Require(part.Id==disk.PartitionId && part.SectorSize==sector && part.Start==disk.PartitionStart &&
                    tree.Volume.Xid==3 && !tree.Partial && !tree.Faulted && space.Complete && space.Consistent &&
                    entry.OriginalName=="改名.raw" && entry.Parent?.OriginalName=="目录" && entry.Length==17 &&
                    data.SequenceEqual(Enumerable.Range(0,17).Select(i=>(byte)((i*37+3)%251))),
                    "latest APFS checkpoint, allocation, renamed path and shortened content");
            }
            Console.WriteLine($"GPT  {sector} {whole} {partition} allocated {allocated}");

            using(var used=WorkspaceFileGuard.StageDisk(Name("used"),disk))
            {
                frame.Initialize(used);
                used.Stream.Position=0;
                Reject<InvalidDataException>(()=>frame.Initialize(used),"initialization cannot be repeated");
            }
            using(var dirty=WorkspaceFileGuard.StageDisk(Name("dirty"),disk))
            {
                long at=disk.PartitionStart+disk.PartitionBytes-1;
                dirty.Stream.Position=at;
                dirty.Stream.WriteByte(42);
                dirty.Stream.Flush(true);
                dirty.Stream.Position=0;
                Reject<IOException>(()=>frame.Initialize(dirty),"nonempty sparse file refused");
                dirty.Stream.Position=at;
                Require(dirty.Stream.ReadByte()==42,"refused data untouched");
                dirty.Stream.Position=0;
                Require(dirty.Stream.ReadByte()==0,"refusal precedes GPT write");
            }
            Require(!File.Exists(Name("used")) && !File.Exists(Name("dirty")),"no publication on refusal");
        }
        Console.WriteLine($"PASS  {count-before} sparse GPT staging checks");
    }
}
