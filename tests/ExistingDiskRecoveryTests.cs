using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        static (string Review,string Saved) DiskRecovery(string prefix,DiskRevisionResult oracle,string identity)
        {
            string path=prefix+".img",journal=prefix+".apfswork",saved=prefix+"-review.img";
            string other=prefix+"-edits.apfswork",empty=prefix+"-empty.apfswork",broken=prefix+"-tail.apfswork";
            string[] Names()=>System.IO.Directory.GetFiles(Path.GetDirectoryName(path)!).Order().ToArray();
            static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
            NativeDiskRevisionReview Review()=>NativeImages.ReviewDiskRevision(path,journal);
            DiskRevisionResult Save(string id,string? changes=null)=>
                NativeImages.RecoverDiskRevision(path,changes??journal,saved,id);
            using(var file=new FileStream(empty,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            using(var log=new WorkspaceLog(file,identity,true))
                Require(log.Generation==0,"empty disk journal");
            WriteSeed(broken,[..File.ReadAllBytes(journal),42]);
            using(var original=Session.Image(path))
            {
                var view=original.Inspect(original.Layout.Single());
                var tree=original.Read(view.Selection.Volumes.Single());
                Require(original.CheckSpace().Consistent && original.WorkspaceIdentity()==identity,"same test disk");
                using var lab=new Lab(tree,other,identity:identity,imageAttributes:true);
                var h=lab.Open(@"\empty");
                Require(lab.Put(h,[1,2,3])==0,"different committed edit");
                lab.Close(h);
                Require(lab.Fs.Drain() && lab.Stops==0,"second journal closed");
            }
            string[] before=Names();
            Reject<OperationCanceledException>(()=>NativeImages.ReviewDiskRevision(path,journal,new(true)),
                "cancel before preview");
            Reject<InvalidDataException>(()=>NativeImages.ReviewDiskRevision(prefix+"-other.img",journal),
                "same APFS on another disk");
            Reject<InvalidDataException>(()=>NativeImages.ReviewDiskRevision(path,empty),"no committed changes");
            Reject<InvalidDataException>(()=>NativeImages.ReviewDiskRevision(path,broken),"uncommitted tail");
            using(var lockFile=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
                Reject<IOException>(()=>Review(),"busy journal");
            using(var stop=new CancellationTokenSource())
            {
                Reject<OperationCanceledException>(()=>NativeImages.ReviewDiskRevision(path,journal,stop.Token,
                    new RevisionWatch(step=>{if(step.Step=="Rechecking both originals")stop.Cancel();})),
                    "cancel inside review");
                Require(stop.IsCancellationRequested,"review reached final recheck");
            }

            var plan=Review();
            string input=$"APFS Reader disk recovery v1\n{oracle.SourceSha256}\n{oracle.WorkspaceSha256}\n{oracle.PartitionSha256}\n";
            string pin=Hash(Encoding.ASCII.GetBytes(input));
            Require(plan==Review() && plan.FreshnessUnknown && plan.ReviewId==pin &&
                plan.Label==oracle.Label && plan.ContainerId==oracle.ContainerId && plan.VolumeId==oracle.VolumeId &&
                plan.OriginalCheckpoint==4 && plan.PlannedCheckpoint==5 && plan.Generation==oracle.Generation &&
                plan.Files==oracle.Files && plan.Folders==oracle.Folders && plan.DataBytes==oracle.DataBytes &&
                plan.ImageBytes==oracle.Bytes && plan.MinimumFreeBytes==oracle.Bytes+FreshImageFile.ReserveBytes &&
                plan.SectorBytes==oracle.Layout.SectorBytes && plan.PartitionBytes==oracle.Layout.PartitionBytes &&
                plan.SourceSha256==oracle.SourceSha256 && plan.SourcePartitionSha256==oracle.SourcePartitionSha256 &&
                plan.WorkspaceSha256==oracle.WorkspaceSha256 && plan.WorkspaceBytes==new FileInfo(journal).Length &&
                plan.PlannedPartitionSha256==oracle.PartitionSha256,"repeatable review without a destination");
            var alternate=NativeImages.ReviewDiskRevision(path,other);
            Require(alternate.SourceSha256==plan.SourceSha256 && alternate.ReviewId!=pin,"independent edit");
            Reject<InvalidDataException>(()=>Save(pin,other),"another valid log");
            Reject<InvalidDataException>(()=>Save(alternate.ReviewId),"stale approval");
            Reject<InvalidDataException>(()=>Save(plan.WorkspaceSha256),"receipt is not a review");
            Reject<InvalidDataException>(()=>NativeImages.SaveDiskRevision(path,journal,saved,pin),
                "review cannot substitute for a saved check");
            Reject<ArgumentException>(()=>Save(new string('0',64)),"empty approval");
            Reject<IOException>(()=>NativeImages.RecoverDiskRevision(path,journal,path,pin),"in-place recovery");
            Require(Names().SequenceEqual(before),"preview and rejections create no file");
            var result=Save(pin.ToLowerInvariant());
            Reject<IOException>(()=>Save(pin),"retry cannot replace the review copy");
            var bytes=File.ReadAllBytes(saved);
            var reference=File.ReadAllBytes(oracle.Path);
            Require(result==oracle with{Path=saved,Layout=result.Layout,Sha256=result.Sha256} &&
                result.Sha256!=oracle.Sha256 && result.Layout.DiskId!=oracle.Layout.DiskId &&
                result.Layout.PartitionId!=oracle.Layout.PartitionId && Hash(bytes)==result.Sha256 &&
                Hash(reference)==oracle.Sha256 && bytes.AsSpan(Edge,bytes.Length-2*Edge).SequenceEqual(
                    reference.AsSpan(Edge,reference.Length-2*Edge)) && Hash(File.ReadAllBytes(path))==oracle.SourceSha256 &&
                Hash(File.ReadAllBytes(journal))==oracle.WorkspaceSha256,"same reviewed APFS with unique GPT IDs");
            return (pin,result.Sha256);
        }
    }
}
