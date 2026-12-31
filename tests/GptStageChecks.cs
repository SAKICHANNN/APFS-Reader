using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void GptStageChecks()
    {
        int before=count;
        string folder=PrivatePartitionFolder();
        string Name(string file)=>Path.Combine(folder,file);
        static string HashOf(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
        const int size=4<<20,pad=1<<20;
        var seed=NativeImages.Create(Name("source.apfs"),4,"磁盘测试");
        using var session=Session.Image(seed.Path);
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        Require(session.CheckSpace().Consistent,"origin allocation");
        var origin=session.WorkspaceIdentity();
        foreach(int sector in new[]{512,4096})
        {
            var layout=NativeDiskLayout.New(sector,size);
            string path=Name($"gpt-{sector}.img");
            var payload=Enumerable.Range(0,8451).Select(i=>(byte)(i*3%251)).ToArray();
            string partition,whole;
            using(var journal=WorkspaceFileGuard.Open(path+".apfswork",true))
            using(var log=new WorkspaceLog(journal.Stream,origin,true))
            {
                var tree=new WorkspaceTree(catalog,log,journal.AvailableBytes);
                using var live=new ActiveImage(path,session,tree,journal,disk:layout);
                Require(live.Disk==layout && live.State.Xid==1 && live.DiskSha256==null && !File.Exists(path),
                    "new GPT stage has independent identifiers and no published name");
                tree.Create(@"\存档",true,0);
                var node=tree.Create(@"\存档\first.bin",false,0);
                tree.Write(node,0,payload);
                live.Flush(false);
                Require(live.State.Xid==2 && live.DiskSha256==null && !File.Exists(path),"GPT checkpoint");
                tree.Rename(node,@"\存档\样本.bin",false);
                tree.Resize(node,8193);
                live.Flush(false);
                Require(live.State.Xid==3 && !File.Exists(path),"rename/truncate checkpoint");
                tree.Write(node,4095,[1,7,17,117]);
                live.Flush(true);
                payload=payload[..8193];
                new byte[]{1,7,17,117}.CopyTo(payload,4095);
                whole=live.DiskSha256!;
                partition=live.State.Sha256;
                Require(whole?.Length==64 && partition!=whole && live.State.Xid==4 && !File.Exists(path),
                    "separate disk and APFS digests before publish");
                live.Commit();
            }
            byte[] disk=File.ReadAllBytes(path);
            Require(disk.Length==size+2*pad && whole==HashOf(disk) && partition==HashOf(disk.AsSpan(pad,size)),
                "published file and partition readback");
            var frame=new GptEnvelope(layout);
            using var stored=new BufferSource(disk);
            frame.Verify(stored);
            var part=DiskLayout.Read(stored).Single();
            Require(part.Id==layout.PartitionId && part.SectorSize==sector && part.Start==pad && part.Length==size,
                "autodetected sector and GPT entry");
            using(var result=Session.Image(path))
            {
                Require(result.Layout.Single()==part,"normal disk image path");
                Reject<ArgumentException>(()=>result.Inspect(part),"equal record from other reader not adopted");
                var actual=result.Inspect(result.Layout.Single());
                var c=result.Read(actual.Selection.Volumes.Single());
                var entry=c.Root.Descendants().Single(f=>!f.IsFolder);
                var data=new byte[entry.Length];
                c.Read(entry,0,data);
                Require(entry.Name=="样本.bin" && data.SequenceEqual(payload) && actual.Container.Latest.Xid==4 &&
                    result.CheckSpace().Consistent,"GPT-mounted filesystem and final data");
            }
            foreach(int offset in new[]{0,448,510,sector+16,sector*2+32,pad-1,pad+size,disk.Length-sector-12,
                disk.Length-sector+8,disk.Length-1})
            {
                disk[offset]^=1;
                if(offset is 0 or 448 or 510 or (pad-1) or (pad+size) || offset==disk.Length-1)
                    Require(DiskLayout.Read(stored).Single()==part,"control: standard GPT CRC does not cover this byte");
                Reject<InvalidDataException>(()=>frame.Verify(stored),"unaltered outside partition "+offset);
                disk[offset]^=1;
            }
            frame.Verify(stored);
            Reject<IOException>(()=>FreshImageFile.CreatePartition(path,layout),"never adopt an existing disk");
            Require(HashOf(File.ReadAllBytes(path))==whole,"collision leaves disk in place");
            Console.WriteLine(JsonSerializer.Serialize(new{File=Path.GetFileName(path),Disk=layout,
                DiskSHA256=whole,PartitionSHA256=partition,FileSHA256=HashOf(payload),Xid=4,FileBytes=payload.Length}));
        }

        var plan=NativeDiskLayout.New(512,size);
        foreach(var wrong in new[]{plan with{SectorBytes=2048},plan with{PartitionBytes=0},
            plan with{PartitionBytes=long.MaxValue},plan with{DiskId=Guid.Empty},
            plan with{PartitionId=plan.DiskId},plan with{PartitionId=Partition.ApfsType}})
            Reject<ArgumentException>(()=>FreshImageFile.CreatePartition(Name("illegal.img"),wrong),"invalid layout");
        Require(!File.Exists(Name("illegal.img")),"invalid plan creates no public file");
        foreach(string bad in new[]{Name("other.apfs"),Name("other.img:alt"),@"\\.\PhysicalDrive0",
            @"\\server\share\disk.img",@"D:\dir\..\disk.img"})
            Reject<IOException>(()=>WorkspaceFileGuard.CheckDiskPath(bad),"path admission without IO");
        string badRange=Name("outside.img");
        using(var stage=FreshImageFile.CreatePartition(badRange,plan))
        {
            var raw=File.ReadAllBytes(seed.Path);
            stage.Append(raw);
            using var checkedImage=stage.Seal();
            Span<byte> header=stackalloc byte[64];
            checkedImage.Read(0,header);
            Require(header[32..36].SequenceEqual("NXSB"u8),"first read begins at partition");
            Reject<InvalidDataException>(()=>stage.Revise(stage.Sha256,stage.Sha256,
                [new ImageBatch([new ImagePage(size/4096,new('A',64),new byte[4096])])]),"no write to first trailer block");
            Reject<InvalidOperationException>(()=>stage.Commit(),"failed revision poisons stage");
        }
        string missing=Name("no-disk-check.img");
        using(var stage=FreshImageFile.CreatePartition(missing,plan))
        {
            stage.Append(File.ReadAllBytes(seed.Path));
            using var checkedImage=stage.Seal();
            checkedImage.Read(0,new byte[4096]);
            Reject<InvalidOperationException>(()=>stage.Commit(),"no publish before full disk digest");
        }
        // Independent corruption injection on the test-owned, still hidden file
        // after both digests were captured. No production escape hatch.
        foreach(int offset in new[]{pad-1,pad+31,pad+size})
        {
            string changed=Name("late-"+offset+".img");
            using var stage=FreshImageFile.CreatePartition(changed,plan);
            stage.Append(File.ReadAllBytes(seed.Path));
            using var checkedImage=stage.Seal();
            checkedImage.Read(0,new byte[4096]);
            Require(stage.FinalDiskDigest().Length==64 && !File.Exists(changed),"digest before test mutation");
            var field=typeof(FreshImageFile).GetField("guard",System.Reflection.BindingFlags.Instance|
                System.Reflection.BindingFlags.NonPublic)!;
            var own=(WorkspaceFileGuard)field.GetValue(stage)!;
            Require(own.IsNewDisk(plan) && own.PartialPath==stage.PartialPath &&
                Path.GetDirectoryName(own.PartialPath)==folder,"only fresh test stage may be changed");
            var file=own.Stream;
            file.Position=offset;
            int prior=file.ReadByte();
            Require(prior>=0,"offset in file");
            file.Position=offset;
            file.WriteByte((byte)(prior^1));
            file.Flush(true);
            Reject<InvalidDataException>(()=>stage.Commit(),"late single-byte change inside or outside partition");
            Reject<InvalidOperationException>(()=>stage.Commit(),"no retry after changed disk");
            Require(!File.Exists(changed),"changed disk withheld");
        }
        foreach(bool duringCommit in new[]{false,true})
        {
            string target=Name($"nested-{duringCommit}.img");
            using var stage=FreshImageFile.CreatePartition(target,plan);
            stage.Append(File.ReadAllBytes(seed.Path));
            using var checkedImage=stage.Seal();
            checkedImage.Read(0,new byte[4096]);
            if(duringCommit)_=stage.FinalDiskDigest();
            int nested=0;
            var progress=new RevisionWatch(update=>
            {
                if(update.Count!=update.Total)return;
                nested++;
                Reject<InvalidOperationException>(()=>stage.Commit(),"no nested publication");
            });
            Reject<InvalidOperationException>(()=>
            {
                if(duringCommit)stage.Commit(default,progress);
                else stage.FinalDiskDigest(default,progress);
            },"reject a caught nested publish");
            Require(nested==1 && !File.Exists(target),"callback cannot publish or restore a faulted stage");
            Reject<InvalidOperationException>(()=>stage.Commit(),"aborted disk cannot retry");
        }
        string collision=Name("late-collision.img");
        using(var stage=FreshImageFile.CreatePartition(collision,plan))
        {
            stage.Append(File.ReadAllBytes(seed.Path));
            using var checkedImage=stage.Seal();
            checkedImage.Read(0,new byte[4096]);
            _=stage.FinalDiskDigest();
            using(var other=new FileStream(collision,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                other.WriteByte(23);
            Reject<IOException>(()=>stage.Commit(),"racing destination creation");
            Require(File.ReadAllBytes(collision) is [23],"other file untouched");
        }
        Require(!File.Exists(missing) && !File.Exists(badRange) && HashOf(File.ReadAllBytes(seed.Path))==seed.Sha256,
            "source and refused outputs");
        Console.WriteLine($"PASS  {count-before} disk staging, GPT, partition boundaries and APFS checkpoint checks");
    }
}
