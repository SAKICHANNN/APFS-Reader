using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void GptWideTests(int mib=4096)
    {
        int before=count;
        using var dir=new InputPath(PrivatePartitionFolder());
        ChunkVolumeCases.WideDisk(dir.Folder,mib);
        Console.WriteLine($"PASS  {count-before} wide GPT checks");
    }

    static partial class ChunkVolumeCases
    {
        internal static void WideDisk(string folder,int mib)
        {
            const int xid=7;
            var (starter,limit,expected)=mib switch
            {
                4096=>(32,172_286,4_297_064_448L),
                16384=>(64,690_248,17_181_966_336L),
                65536=>(128,2_763_302,68_721_573_888L),
                _=>throw new ArgumentOutOfRangeException(nameof(mib))
            };
            long length=(long)mib<<20;
            Require(NativeVolumes.MaxFileBytes(mib)==limit*4096L,"independent single-file bound");
            string seed=NativeVolumes.BasePath(Path.Combine(folder,"starter.img"));
            Require(new DriveInfo(folder[..3]).AvailableFreeSpace>(512L<<20),"starter test space");
            Reject<ArgumentOutOfRangeException>(()=>FreshImageFile.CreateSeed(seed,128L<<30),
                "no unqualified disk starter");
            Reject<InvalidOperationException>(()=>FreshImageFile.CreateSeed(Path.Combine(folder,"starter.bin.base.apfs"),length),
                "no unrelated target");
            Require(!Directory.EnumerateFileSystemEntries(folder).Any(),"no files from invalid requests");
            var image=NativeImages.CreateSeed(seed,mib,"Archive",default);
            Require(image.Bytes==length && File.GetAttributes(seed).HasFlag(FileAttributes.SparseFile) &&
                Allocated(seed) is >0 && Allocated(seed)<=starter*MiB,"sparse blank in the disk namespace");
            Reject<IOException>(()=>NativeImages.CreateSeed(seed,mib,"Collision",default),"existing starter");

            var model=Create(mib);
            try
            {
                for(int step=2;step<=xid;step++)
                {
                    // Retain the original 4 GiB profile. Exercise the largest
                    // file slot in the final 16 and 64 GiB checkpoints.
                    var next=mib==4096?WideNext(model,step):WideNext(model,step,step==xid?limit:step);
                    model.Dispose();
                    model=next;
                }
                string apfs=model.View.Sha256();
                long pages=mib==4096?WidePages(mib,xid):limit;
                long payload=pages*4096-17;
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
                        Require(f.Length==expected && frame.Digest(f,apfs,default)==whole,
                            "whole image and partition digests across the 32-bit boundary");
                        Reject<InvalidDataException>(()=>new GptEnvelope(disk with{DiskId=Guid.NewGuid()}).Verify(f),
                            "disk identity");
                        Reject<OperationCanceledException>(()=>frame.Digest(f,apfs,new(true)),"digest cancellation");
                    }
                    var plan=NativeVolumes.InspectPreviousDisk(path,whole);
                    Require(plan.Disk==disk && plan.Sha256==whole && plan.PartitionSha256==apfs &&
                        plan.MiB==mib && plan.Files==1 && plan.Folders==0 && plan.Xid==xid &&
                        plan.DataBytes==payload && plan.RemainingBytes==NativeVolumes.CapacityBytes(mib)-
                        (pages+1)*4096 && !plan.CanReplayHistory,"verified import size and identity");
                    Reject<NotSupportedException>(()=>NativeVolumes.PreviewContinuation(plan,Path.Combine(folder,"next.img")),
                        "no direct reuse of disk identities");
                    using var opened=ReopenSource.Open(path,plan.Previous.Expected);
                    opened.RequireEditableCopy();
                    var row=ReopenEntries.Extract(opened.Selection,opened.Catalog).Single();
                    var mark=new byte[1];
                    Require(row.Name=="large.bin" && row.Length==payload &&
                        row.Read!(0,mark)==1 && mark[0]==13*xid && row.Read!(payload-1,mark)==1 && mark[0]==9*xid,
                        "worker reopens an offset APFS volume and reads both file markers");
                    foreach(long boundary in new[]{1L<<31,1L<<32,1L<<33})
                    {
                        if(payload<=boundary)continue;
                        var window=new byte[3];
                        int center=xid*(boundary==1L<<31?7:9);
                        Require(row.Read!(boundary-1,window)==3 &&
                            window.SequenceEqual(new byte[]{(byte)(center-1),(byte)center,(byte)(center+1)}),
                            "file content across the "+boundary+" byte boundary");
                    }
                }
                Require(Directory.GetFileSystemEntries(folder).Length==3,"no stage or journal on inspection");
            }
            finally{model.Dispose();}
        }
    }
}
