using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

// Only the test assembly compiles the import fixture with this handle.
// Normal import tests still forward all calls to the actual pinned guard.
internal sealed record ImportFixtureGuard(FileStream Stream,string PartialPath,Func<long> AvailableBytes):ICommittedJournal
{
    public static implicit operator ImportFixtureGuard(WorkspaceFileGuard guard)=>
        new(guard.Stream,guard.PartialPath,guard.AvailableBytes);
}

internal static partial class Suite
{
    public static void WideImportTests(bool native=false,Action<ISource>? inspect=null)
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline checkout only");
        using var art=new InputPath(Path.GetFullPath("artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine("artifacts","scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var pin=new InputPath(folder);
        LimitCases.WideImport(Path.Combine(folder,"memory"),native,inspect);
    }

    static partial class LimitCases
    {
        // A full final slot in the 64 GiB layout with a non-aligned tail.
        // This test does not start a drive, edit a source or publish an image.
        internal static void WideImport(string path,bool native,Action<ISource>? inspect)
        {
            var watch=Stopwatch.StartNew();
            const long length=11_318_484_975;
            const string expected="ECC89560D816C6D39F784F102E46A57D06195D6B9D46EDE5D8ED0BE946177C59";
            const int full=(int)(length/Page),tail=(int)(length%Page);
            const ulong t=FreshTime;
            var layout=ChunkLayout.For(65536);
            int budget=layout.VolumeWidth-16;
            Require(length+17==(budget-1)*4096L && full==172706 && tail==24559,"wide geometry");
            using var empty=Fresh(layout.MiB,[],(_,_,_)=>throw new Exception("blank source read"));
            layout.ValidateBlank(empty);
            var blank=InspectFresh(empty);
            var header=new byte[4096];
            empty.Read(0,header);
            string identity=Convert.ToHexString(SHA256.HashData(header));
            byte[] pattern=new byte[Page];
            for(int i=0;i<Page;i++)pattern[i]=(byte)((i*37+17)^(i>>7));
            long returned=0;
            int Read(long offset,Span<byte> body)
            {
                Require(offset==returned%length && body.Length==Math.Min(Page,length-offset),"sequential provider");
                pattern.AsSpan(0,body.Length).CopyTo(body);
                BinaryPrimitives.WriteInt64LittleEndian(body,offset);
                returned+=body.Length;
                return body.Length;
            }
            // Independent 4 KiB record count. 56 manifest bytes, 19 name
            // bytes plus 8 ASCII characters, 65 file bytes and 52 per page.
            const long metadata=56+19+8+65+52L*(full+1);
            const long total=4096L*(1+full*17+(tail+36+4071)/4072+(metadata+4071)/4072+1);
            var item=new ChunkItem(16,2,"full.bin",length,Read,t,t,t,t);
            using(var stream=new MemoryLog(path))
            using(var log=new WorkspaceLog(stream,identity,true))
            {
                long capacity=total+(128L<<20)-1;
                int seals=0,replays=0;
                var handle=new ImportFixtureGuard(stream,"",()=>capacity-stream.Length);
                WorkspaceReceipt Run(long size)=>ReopenImportFixture.ImportVerified(blank,identity,log,handle,budget,
                    [item with{Length=size}],()=>seals++,()=>replays++);
                Reject<WorkspaceRefused>(()=>Run(length+18),"one byte beyond the final data page");
                Reject<IOException>(()=>Run(length),"host reservation short by one byte");
                Require(returned==0 && stream.Length==4096 && log.Generation==0 && !log.Faulted,
                    "no data provider or append before both budgets pass");
                capacity++;
                var receipt=Run(length);
                Require(returned==2*length && seals==1 && replays==1 && receipt.Generation==1 &&
                    receipt.Bytes==total && log.FileBytes==total && log.MetadataSize==metadata &&
                    log.Metadata!.AsSpan().StartsWith("APFSMAN2"u8),"two full passes, exact journal and one seal");
                Console.WriteLine($"IMPORT  bytes={length} journal={total} metadata={metadata} seconds={watch.Elapsed.TotalSeconds:F2}");
                var replay=new WorkspaceTree(blank,log,()=>32L<<30);
                replay.Bind(new BlankVolumeAdmission(budget));
                var node=replay.Find(@"\full.bin")!;
                Require(node.Length==length && replay.AdmissionSpace==(budget*4096L,0L),"reopened full drive");
                var output=new byte[1<<20];
                using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for(long at=0;at<length;at+=output.Length)
                {
                    int n=(int)Math.Min(output.Length,length-at);
                    Require(replay.Read(node,at,output.AsSpan(0,n))==n,"replay range");
                    digest.AppendData(output,0,n);
                }
                Require(Convert.ToHexString(digest.GetHashAndReset())==expected,"independent full payload digest");
                Refused(replay,Fsp.FileSystemBase.STATUS_DISK_FULL,()=>replay.Resize(node,length+18),"growth beyond quota");
                if(native)
                {
                    Require(!replay.Failed && !log.Faulted,"quota rejection preserved clean replay");
                    using var seed=ChunkVolume.Create(layout.MiB,new Container(empty).Uuid,blank.Volume.Uuid,
                        blank.Volume.Name,FreshTime+1000);
                    WideNative(seed,blank,identity,replay,handle,receipt,length,expected,watch,inspect);
                }
                Require(ChunkActiveImage.Supports(layout.Length) && NativeVolumes.SizesMiB.Contains(layout.MiB) &&
                    NativeVolumes.MaxFileBytes(layout.MiB)==length+17 &&
                    !NativeVolumes.DiskSizesMiB.Contains(layout.MiB),"import limit and flat-image drive agree");
            }
            Require(new FileInfo(path).Length==0,"journal stayed in memory");
            Console.WriteLine($"PASS  wide import and replay SHA-256 {expected} in {watch.Elapsed.TotalSeconds:F2} s");
        }
    }
}
