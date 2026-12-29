using Apfs.Core;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class SeedMessages:IProgress<string>
    {
        internal List<string> Items {get;}=[];
        public void Report(string text)=>Items.Add(text);
    }

    public static void SparseSeedTests(int mib=4096)
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(root) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local sparse starter tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("SPARSE SEED  "+folder.Folder);
        string target=Path.Combine(folder.Folder,"test.apfs");
        string seed=NativeVolumes.BasePath(target);
        long length=(long)mib<<20;
        (long first,long allowance)=mib switch
        {
            4096=>(4271,32L<<20),
            16384=>(10769,64L<<20),
            65536=>(29528,128L<<20),
            _=>throw new ArgumentOutOfRangeException(nameof(mib))
        };
        Require(FreshImageFile.SeedAllowance(length)==allowance && first*4096<=allowance,
            "profile metadata fits inside the starter prefix");
        if(mib==65536)
        {
            Require(NativeVolumes.SizesMiB.Contains(mib) && ChunkActiveImage.Supports(length) &&
                FreshImageFile.SparseStage(length) && !NativeVolumes.DiskSizesMiB.Contains(mib) &&
                NativeVolumes.MinimumFreeBytes(mib)==81_032_683_520,"full flat stage and journal budget");
            foreach(long delta in new[]{-4096L,4096L})
                Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(target,length+delta,
                    ImageAllocation.SparseStage),"no writable stage at an unqualified capacity");
        }
        Require(new DriveInfo(root[..3]).AvailableFreeSpace>(512L<<20),"blank preflight");
        Reject<ArgumentOutOfRangeException>(()=>FreshImageFile.CreateSeed(seed,length-1),"seed size");
        Reject<InvalidOperationException>(()=>FreshImageFile.CreateSeed(target,length),"reserved suffix only");
        Reject<OperationCanceledException>(()=>NativeImages.CreateSeed(seed,mib,"取消",new(true)),"before creation");
        Require(!Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"no unrequested files");
        var messages=new SeedMessages();
        var image=NativeImages.CreateSeed(seed,mib,"大文件测试",default,new NativeVolumes.SeedProgress(messages));
        var lines=messages.Items;
        Require(lines.Count>=4 && lines.Count<=202 && lines.Distinct().Count()==lines.Count &&
            lines.First()=="正在写入空白底本  ·  0%" && lines.Last()=="正在回读空白底本并核对 SHA-256  ·  100%" &&
            lines[lines.IndexOf("正在写入空白底本  ·  100%")+1]=="正在回读空白底本并核对 SHA-256  ·  0%",
            "bounded ordered seed progress with separate write and readback totals");
        long space=Allocated(seed);
        Require(File.GetAttributes(seed).HasFlag(FileAttributes.SparseFile) && space>0 && space<=allowance &&
            image.Path==seed && image.Files==0 && image.Folders==0 && image.Bytes==length &&
            image.FreeBytes==length-first*4096L,"small footprint with exact logical geometry");
        Reject<IOException>(()=>NativeImages.CreateSeed(seed,mib,"collision",default),"no overwriting a template");
        using(var data=File.OpenRead(seed))
        {
            Require(data.Length==length && Convert.ToHexString(SHA256.HashData(data)).Equals(image.Sha256,
                StringComparison.OrdinalIgnoreCase),"independent digest of all bytes");
            byte[] page=new byte[4096];
            foreach(long at in new[]{first*4096L,allowance-1,allowance,(1L<<31)-1,1L<<31,
                (1L<<32)-1,1L<<33,1L<<34,1L<<35,length-page.Length}.Where(n=>n<=length-page.Length))
            {
                data.Position=at;
                data.ReadExactly(page);
                Require(!page.AsSpan().ContainsAnyExcept((byte)0),"unallocated tail reads zero");
            }
        }
        Require(Directory.GetFileSystemEntries(folder.Folder).SequenceEqual([seed]) && Allocated(seed)==space,
            "no output, journal or expanded seed from inspection");
        Console.WriteLine($"SEED  {space} physical, {length} logical, {image.Sha256}");
        Console.WriteLine($"PASS  {count-before} sparse starter checks");
    }
}
