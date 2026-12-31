using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    // This closed journal has no receipt from a clean disconnect. The
    // independent checked save exists only as an oracle for this test.
    static void ReviewAbandoned(string image,string journal,string replacement,string partial,
        string destination,ImageResult oracle)
    {
        string folder=Path.GetDirectoryName(image)!;
        static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        string[] Names()=>Directory.GetFileSystemEntries(folder).Order().ToArray();
        string source=Hash(image),workspace=Hash(journal),unfinished=Hash(partial);
        string other=Hash(replacement);
        string damaged=Path.Combine(folder,"altered-block.apfswork");
        var content=File.ReadAllBytes(journal);
        const int body=4096+16+36;
        Require(content.AsSpan(4096,8).SequenceEqual("BLOCK001"u8) &&
            content.AsSpan(body,3).SequenceEqual(new byte[]{7,8,9}),"known active journal record");
        content[body+1]^=1;
        using(var file=new FileStream(damaged,FileMode.CreateNew,FileAccess.Write,FileShare.None))file.Write(content);
        string[] before=Names();
        NativeRevisionReview Review(CancellationToken cancel=default,RevisionWatch? progress=null)=>
            NativeImages.ReviewRevision(image,journal,cancel,progress);
        ImageResult Recover(string id,string? log=null,CancellationToken cancel=default)=>
            NativeImages.RecoverRevision(image,log??journal,destination,id,cancel);

        Reject<OperationCanceledException>(()=>Review(new(true)),"cancel before review");
        Reject<IOException>(()=>NativeImages.ReviewRevision(partial,journal),"never adopt an unfinished image");
        Reject<InvalidDataException>(()=>NativeImages.ReviewRevision(oracle.Path,journal),"different base revision");
        Reject<InvalidDataException>(()=>NativeImages.ReviewRevision(image,damaged),"altered active record");
        Require(content.AsSpan().SequenceEqual(File.ReadAllBytes(damaged)),"corrupt copy preserved");
        using(var locked=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>Review(),"busy recovery journal");
        foreach(string step in new[]{"Checking planned copy bytes","Rechecking both originals"})
        {
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>Review(stop.Token,new(p=>
            {
                if(p.Step==step)stop.Cancel();
            })),"cancel review at "+step);
            Require(stop.IsCancellationRequested,"review reached "+step);
        }

        var plan=Review();
        string value="APFS Reader recovery v1\n"+source+"\n"+workspace+"\n"+oracle.Sha256+"\n";
        string id=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
        Require(plan.FreshnessUnknown && plan.OriginalCheckpoint==4 && plan.PlannedCheckpoint==5 &&
            plan.SourceSha256==source && plan.WorkspaceSha256==workspace && plan.PlannedSha256==oracle.Sha256 &&
            plan.WorkspaceBytes==new FileInfo(journal).Length && plan.Generation==oracle.Generation &&
            plan.ContainerId==oracle.ContainerId && plan.VolumeId==oracle.VolumeId && plan.Label==oracle.Label &&
            plan.Files==oracle.Files && plan.Folders==oracle.Folders && plan.DataBytes==oracle.DataBytes &&
            plan.ImageBytes==oracle.Bytes && plan.MinimumFreeBytes==oracle.Bytes+FreshImageFile.ReserveBytes &&
            plan.ReviewId==id && Review()==plan,"stable unverified recovery details");

        var different=NativeImages.ReviewRevision(image,replacement);
        Require(different.ReviewId!=id && different.SourceSha256==source && other!=workspace,"different valid log");
        Reject<ArgumentException>(()=>Recover(new string('0',64)),"empty review identifier");
        Reject<InvalidDataException>(()=>Recover(id,replacement),"valid log changed since review");
        Reject<InvalidDataException>(()=>Recover(different.ReviewId),"review is bound to the selected inputs");
        Reject<InvalidDataException>(()=>Recover(workspace),"a workspace digest is not a review");
        Reject<InvalidDataException>(()=>NativeImages.SaveRevision(image,journal,destination,id),
            "a recovery review is not a retained digest");
        Reject<ArgumentException>(()=>NativeImages.SaveRevision(image,journal,destination,null!),
            "the checked route still requires a digest");
        Reject<OperationCanceledException>(()=>Recover(id,cancel:new(true)),"cancel before recovery");
        Reject<IOException>(()=>NativeImages.RecoverRevision(image,journal,image,id),"cannot replace original");
        Require(Names().SequenceEqual(before),"review and stale approvals create no stage");

        var saved=Recover(id.ToLowerInvariant());
        Require(saved==oracle with{Path=destination} && Hash(destination)==plan.PlannedSha256 &&
            File.ReadAllBytes(destination).AsSpan().SequenceEqual(File.ReadAllBytes(oracle.Path)),
            "review recovery exactly matches checked replay");
        Reject<IOException>(()=>Recover(id),"no overwrite on retry");
        Require(Hash(image)==source && Hash(journal)==workspace && Hash(partial)==unfinished &&
            Hash(replacement)==other && Hash(destination)==oracle.Sha256,"all originals and result preserved");
        Console.WriteLine($"RECOVERY  {Path.GetFileName(folder)} {plan.ReviewId} {plan.PlannedSha256}");
    }

    static void NoRecovery(string original,string journal,string prefix,ExistingVolume source,string tail)
    {
        string empty=prefix+"-empty.apfswork",damaged=prefix+"-damaged.apfswork";
        using(var file=new FileStream(empty,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        using(var initial=new WorkspaceLog(file,source.WorkspaceId(),true))
            Require(initial.Generation==0,"blank journal");
        var bytes=File.ReadAllBytes(journal);
        bytes[0]^=1;
        using(var file=new FileStream(damaged,FileMode.CreateNew,FileAccess.Write,FileShare.None))file.Write(bytes);
        foreach(var log in new[]{empty,damaged,tail})
        {
            var observed=File.ReadAllBytes(log);
            Reject<InvalidDataException>(()=>NativeImages.ReviewRevision(original,log),"unrecoverable journal");
            Require(File.ReadAllBytes(log).AsSpan().SequenceEqual(observed),"refusal leaves every byte in place");
        }
    }
}
