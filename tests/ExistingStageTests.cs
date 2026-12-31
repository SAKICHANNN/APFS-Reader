using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.FreshImageFile.ExistingStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    static string ExistingScratch(string prefix)
    {
        string scratch=Path.GetFullPath(Path.Combine("artifacts","scratch"));
        Require((File.GetAttributes(scratch)&FileAttributes.ReparsePoint)==0,"ordinary scratch directory");
        return Directory.CreateDirectory(Path.Combine(scratch,prefix+Guid.NewGuid().ToString("N"))).FullName;
    }

    static void WriteSeed(string path,byte[] bytes)
    {
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(bytes);
        stream.Flush(true);
    }

    public static void ExistingStageTests()
    {
        int start=count;
        string root=ExistingScratch("stage-");
        foreach(bool fold in new[]{false,true})
        {
            string profile=fold?"folded":"sensitive";
            string PathFor(string suffix)=>Path.Combine(root,profile+"-"+suffix+".apfs");
            string input=PathFor("input"),output=PathFor("saved"),unused=PathFor("unused");
            var seed=ExistingFixture(fold);
            string digest=Convert.ToHexString(SHA256.HashData(seed));
            static void CheckCompressed(byte[] data)
            {
                using var source=new BufferSource(data);
                var view=Open(source);
                var entry=view.Find("dir/compressed-lzfse-fork");
                Require(entry!=null && view.ComputeHash(entry)==
                    "5f46d97f947137dcf974fc19914c547acd18fcdb25124c846c1100f8b3fbca5f",
                    "decoded stored control");
            }
            WriteSeed(input,seed);
            CheckCompressed(File.ReadAllBytes(input));
            Reject<IOException>(()=>new Stage(input,input),"cannot use original as target");
            Reject<OperationCanceledException>(()=>new Stage(input,unused,new(true)),"preflight cancellation");
            static void Busy(string path)
            {
                Reject<IOException>(()=>
                {
                    using var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);
                },"no other writer");
            }

            ExistingVolume Advance(Stage session,int n)
            {
                Busy(input);
                Busy(session.PartialPath);
                var current=session.Binding.Source;
                Require(session.Binding.Sha256==digest && session.Transferred==0,"seed verified");
                long bytes=0;
                for(int i=5;i<=n;i++)
                {
                    var draft=new Publication(new(current,20,ExistingBody(i,ExistingLength(i)),
                        ExistingStamp+(ulong)i*1000));
                    bytes+=Enum.GetValues<PublicationStage>().Where(s=>s!=PublicationStage.Clean)
                        .Sum(s=>draft.Pages(s).Length)*4096L;
                    session.Advance(draft);
                    current=draft.Verified;
                    Require(session.Transferred==bytes && bytes<i*seed.Length/8,"only plan pages");
                }
                session.Inspect(current);
                return current;
            }

            string partial;
            using var prepared=new FreshImageFile.CopySource(input,unused);
            Busy(input);
            Require(prepared.SeedBytes==seed.Length && prepared.Binding.Sha256==digest &&
                !File.Exists(unused),"verified source lease before opening target");
            Reject<InvalidDataException>(()=>prepared.Take(input,output,null),"reject another target");
            Reject<InvalidDataException>(()=>prepared.Take(output,unused,null),"reject another input");
            using(var abandoned=new Stage(input,unused,prepared:prepared))
            {
                Reject<InvalidOperationException>(()=>prepared.Take(input,unused,null),"one handoff only");
                prepared.Dispose();
                Busy(input);
                _=Advance(abandoned,9);
                partial=abandoned.PartialPath;
            }
            var bytes=File.ReadAllBytes(partial);
            Require(!File.Exists(unused) && bytes.AsSpan(0,4096).SequenceEqual(seed.AsSpan(0,4096)),
                "no clean primary or final name after abandonment");
            CheckCompressed(bytes);
            PublishedHistory(bytes,9,new(){{8,ExistingBody(8,1)},{9,ExistingBody(9,4095)}},["hardlink","dir/file"]);

            ImageResult result;
            using(var changed=new Stage(input,output))
            {
                var latest=Advance(changed,15);
                long before=changed.Transferred;
                changed.Finish(latest);
                Require(changed.Transferred==before+4096 && !File.Exists(output),"drain writes only block zero");
                Busy(changed.PartialPath);
                Busy(input);
                result=changed.Commit(latest);
                Require(result.Sha256==latest.Digest && result.SourceSha256==digest &&
                    result.WorkspaceSha256==null && result.Generation==null &&
                    result.VolumeId==latest.Volume.Uuid && result.Path==output &&
                    !File.Exists(changed.PartialPath),"checked publication");
                Reject<InvalidOperationException>(()=>changed.Commit(latest),"single publication");
            }
            using(var saved=new ImageSource(output))
            {
                var next=ExistingVolume.BorrowFlat(saved,default);
                var compressed=next.View.Find("dir/compressed-lzfse-fork");
                Require(next.Checkpoint.Xid==15 && next.Digest==result.Sha256 && compressed!=null &&
                    next.View.ComputeHash(compressed)=="5f46d97f947137dcf974fc19914c547acd18fcdb25124c846c1100f8b3fbca5f",
                    "closed file and original compressed data");
            }
            Reject<IOException>(()=>new Stage(input,output),"cannot replace previous success");
            Console.WriteLine($"STAGE  {Path.GetFileName(root)} {profile} {Path.GetFileName(partial)} "+
                $"{Convert.ToHexString(SHA256.HashData(bytes))} {result.Sha256}");

            if(!fold)
            {
                using(var early=new Stage(input,unused))
                {
                    var model=Advance(early,5);
                    Reject<InvalidDataException>(()=>early.Commit(model),"no commit without drain");
                    Reject<InvalidOperationException>(()=>early.Finish(model),"no retry after failed commit");
                }
                using(var cancel=new Stage(input,unused))
                {
                    var model=Advance(cancel,5);
                    cancel.Finish(model);
                    Reject<OperationCanceledException>(()=>cancel.Commit(model,new(true)),"cancel after drain");
                    Reject<InvalidOperationException>(()=>cancel.Commit(model),"canceled attempt stays private");
                }
                Require(!File.Exists(unused),"no early or canceled publication");
                using(var unchanged=new Stage(input,PathFor("copy")))
                {
                    var model=unchanged.Binding.Source;
                    unchanged.Finish(model);
                    Require(unchanged.Transferred==0 && unchanged.Commit(model).Sha256==digest,"exact no-op copy");
                }
                using(var late=new Stage(input,unused))
                {
                    var model=Advance(late,5);
                    late.Finish(model);
                    WriteSeed(unused,[4,5,6]);
                    Reject<IOException>(()=>late.Commit(model),"competing name");
                }
                Require(File.ReadAllBytes(unused) is [4,5,6],"preserve competing file");
            }
            Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(seed),"original bytes intact");
        }
        Console.WriteLine($"PASS  {count-start} stored existing-volume checks");
    }
}
