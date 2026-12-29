using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Explicit mount test only. SpaceBudgetImage pins the demo and generates
    // both bundles in a fresh project scratch directory. No path or letter input.
    public static void SpaceBudgetMountTests()
    {
        using var pair=JsonDocument.Parse(SpaceBudgetImage());
        foreach(bool over in new[]{false,true})
        {
            string name=over?"over":"sparse";
            string path=pair.RootElement.GetProperty(name).GetString()!;
            using var session=Session.Image(path);
            const long capacity=24_000_000_000_000L,free=23_997_592_899_584L;
            Require(session is {Device:null,ImageCheck:null,Mount:null,
                SparseInfo:{Directory:true,LogicalBytes:capacity,StoredBytes:8007982,SuppliedBands:10}},
                "only the generated 24 TB budget bundle");
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view.Selection.Volumes.Single());
            var files=cat.Root.Descendants().Where(e=>e.Readable).ToArray();
            var csv=cat.Find("旅行手记/行程表.csv")!;
            const string digest="34f684cfb9d660dc0cbeb91db4869d484adbfdc3be88945f4ac6901b97869a58";
            Require(cat is {Capacity:capacity,ExplorerFreeBytes:free,SpaceReview:null,NeedsAttention:false,
                    Space.Plan:{Supported:false,CanTryWithinBudget:true,Chunks:178814}} &&
                files.Length==11 && files.Sum(e=>e.Length)==30659 && csv is {ObjectId:42,Length:89,Readable:true} &&
                cat.ComputeHash(csv)==digest,"bounded demo files and original 64-bit space counters");
            Reject<NotSupportedException>(()=>session.CheckSpace(),"dense estimate still blocks default review");
            if(over)
            {
                try
                {
                    session.CheckSpaceWithinBudget();
                    throw new Exception("Over-budget maps unexpectedly accepted.");
                }
                catch(SpaceBudgetExceededException ex)
                {
                    Require(ex.MetadataBytes==5902336 && ex.RequiredBytes==538456064 &&
                        cat.SpaceReview==null,"stop before chunk maps without publishing a partial policy");
                }
            }
            else
            {
                var result=session.CheckSpaceWithinBudget();
                Require(ReferenceEquals(cat.SpaceReview,result) &&
                    result is {Complete:true,Consistent:true,Maps:18,MetadataBytes:5976064,Chunks:178814,
                        CountedFreeBytes:free,ReportedFreeBytes:free,ComparedStreams:9,BlockedStreams:0},
                    "full allocation decision before attaching");
            }
            var decision=cat.SpaceReview;
            Require(!session.Failed && !cat.NeedsAttention && cat.ExplorerFreeBytes==free &&
                files.All(e=>e.Readable),"neither outcome invents a file conflict");
            char letter=TemporaryLetter();
            using(var drive=session.Attach(letter))
            {
                drive.Check(); // includes Windows FILE_READ_ONLY_VOLUME and the owned serial
                Require(drive.Ready && drive.Letter==letter && !DriveLetters.Free(letter),"own temporary letter");
                var info=new DriveInfo(drive.Root);
                Require(info.TotalSize==capacity && info.TotalFreeSpace==free && info.AvailableFreeSpace==free,
                    $"64-bit Windows space for {name}: {info.TotalSize}/{info.TotalFreeSpace}/{info.AvailableFreeSpace}");
                Reject<InvalidOperationException>(()=>session.CheckSpace(),"no default policy changes during mount");
                Reject<InvalidOperationException>(()=>session.CheckSpaceWithinBudget(),"no trial policy changes during mount");
                // Probe only the letter still held by this test. Never mutate a mounted file.
                drive.Check();
                Reject<IOException>(()=>DriveMount.Start(cat,letter).Dispose(),"occupied temporary letter");
                drive.Check();
                Require(session.Mount==drive && drive.Ready && ReferenceEquals(cat.SpaceReview,decision),
                    "failed competing attach and policy requests preserve the original mount");
                foreach(var file in files)
                {
                    using var handle=drive.Current.OpenSelectedFile(file);
                    Require(WinIdentity(handle,out var id) && id.Volume==drive.Current.Serial &&
                        id.Identity==file.ObjectId && ((FileAttributes)id.Flags).HasFlag(FileAttributes.ReadOnly) &&
                        RandomAccess.GetLength(handle)==file.Length,"mounted file identity, length and read-only attribute");
                    using var stream=new FileStream(handle,FileAccess.Read);
                    if(file==csv)
                    {
                        var prefix="\uFEFF日期,地点,备注"u8;
                        byte[] actual=new byte[prefix.Length];
                        stream.ReadExactly(actual);
                        Require(prefix.SequenceEqual(actual),"mounted CSV prefix");
                        stream.Position=0;
                    }
                    string hash=Convert.ToHexStringLower(SHA256.HashData(stream));
                    Require(hash==(file==csv?digest:cat.ComputeHash(file)),"verified mounted file "+file.Path);
                }
                drive.Check();
                Require(drive.Counters.Errors==0 && drive.Counters.DeniedDataRequests==0 &&
                    session.ImageCheck==null && !session.Failed,"all demo files verified without an image scan");
            }
            Require(SpinWait.SpinUntil(()=>session.Mount==null && DriveLetters.Free(letter),5000),
                "release only the test's temporary letter");
            Require(!session.Failed && ReferenceEquals(cat.SpaceReview,decision) && cat.ComputeHash(csv)==digest,
                "unmount preserves readable catalog and original allocation outcome");
            Console.WriteLine($"PASS  {name} 24 TB budget trial, read-only capacity and free space, 11 file digests, letter released");
        }
    }
}
