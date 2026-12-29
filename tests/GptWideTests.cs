using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void GptWideTests()
    {
        int before=count;
        using var dir=new InputPath(PrivatePartitionFolder());
        ChunkVolumeCases.WideDisk(dir.Folder);
        Console.WriteLine($"PASS  {count-before} wide GPT checks");
    }

    static partial class ChunkVolumeCases
    {
        internal static void WideDisk(string folder)
        {
            const int mib=4096,xid=7;
            const long length=(long)mib<<20;
            string seed=NativeVolumes.BasePath(Path.Combine(folder,"starter.img"));
            Require(new DriveInfo(folder[..3]).AvailableFreeSpace>(512L<<20),"starter test space");
            Reject<InvalidOperationException>(()=>FreshImageFile.CreateSeed(seed,16L<<30),"no wider disk starter");
            Reject<InvalidOperationException>(()=>FreshImageFile.CreateSeed(Path.Combine(folder,"starter.bin.base.apfs"),length),
                "no unrelated target");
            Require(!Directory.EnumerateFileSystemEntries(folder).Any(),"no files from invalid requests");
            var image=NativeImages.CreateSeed(seed,mib,"Archive",default);
            Require(image.Bytes==length && File.GetAttributes(seed).HasFlag(FileAttributes.SparseFile) &&
                Allocated(seed) is >0 and <=32*MiB,"sparse blank in the disk namespace");
            Reject<IOException>(()=>NativeImages.CreateSeed(seed,mib,"Collision",default),"existing starter");

            var model=Create(mib);
            try
            {
                for(int step=2;step<=xid;step++)
                {
                    var next=WideNext(model,step);
                    model.Dispose();
                    model=next;
                }
                string apfs=model.View.Sha256();
                long payload=WidePages(mib,xid)*4096L-17;
                foreach(int sector in new[]{512,4096})
                {
                    var disk=NativeDiskLayout.New(sector,length);
                    string path=Path.Combine(folder,$"wide-{sector}.img");
                    string whole=ImageFixture(path,model,disk:disk);
                    Console.WriteLine($"GPT  {sector} {whole} {apfs}");
                    Require(whole!=apfs && Allocated(path) is >0 and <=34*MiB,"separate bounded fixture");
                    using(var f=File.OpenRead(path))
                    {
                        var frame=new GptEnvelope(disk);
                        Require(f.Length==4_297_064_448L && frame.Digest(f,apfs,default)==whole,
                            "whole image and partition digests across the 32-bit boundary");
                        Reject<InvalidDataException>(()=>new GptEnvelope(disk with{DiskId=Guid.NewGuid()}).Verify(f),
                            "disk identity");
                        Reject<OperationCanceledException>(()=>frame.Digest(f,apfs,new(true)),"digest cancellation");
                    }
                    var plan=NativeVolumes.InspectPreviousDisk(path,whole);
                    Require(plan.Disk==disk && plan.Sha256==whole && plan.PartitionSha256==apfs &&
                        plan.MiB==mib && plan.Files==1 && plan.Folders==0 && plan.Xid==xid &&
                        plan.DataBytes==payload && plan.RemainingBytes==NativeVolumes.CapacityBytes(mib)-
                        (WidePages(mib,xid)+1L)*4096 && !plan.CanReplayHistory,"verified import size and identity");
                    Reject<NotSupportedException>(()=>NativeVolumes.PreviewContinuation(plan,Path.Combine(folder,"next.img")),
                        "no direct reuse of disk identities");
                    using var opened=ReopenSource.Open(path,plan.Previous.Expected);
                    opened.RequireEditableCopy();
                    var row=ReopenEntries.Extract(opened.Selection,opened.Catalog).Single();
                    var mark=new byte[1];
                    Require(row.Name=="large.bin" && row.Length==payload &&
                        row.Read!(0,mark)==1 && mark[0]==13*xid && row.Read!(payload-1,mark)==1 && mark[0]==9*xid,
                        "worker reopens an offset APFS volume and reads both file markers");
                }
                Require(Directory.GetFileSystemEntries(folder).Length==3,"no stage or journal on inspection");
            }
            finally{model.Dispose();}
        }
    }
}
