using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;
using Stage=Apfs.Reader.FreshImageFile.ExistingStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingDiskSessionTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string root=ExistingScratch("disk-session-");
        foreach(int sector in new[]{512,4096})
            foreach(bool fold in new[]{false,true})
                WorkspaceCalls.LiveDisk(root,sector,fold);
        Console.WriteLine($"PASS  {count-start} durable GPT session checks without a mount");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void LiveDisk(string root,int sector,bool fold)
        {
            string label=(fold?"fold":"exact")+"-"+sector;
            string prefix=Path.Combine(root,label);
            string input=prefix+".img",target=prefix+"-saved.img",journal=prefix+".apfswork";
            var inner=ExistingFixture(fold);
            var original=NativeDiskLayout.New(sector,inner.Length);
            var disk=DiskBytes(original,inner);
            WriteSeed(input,disk);
            static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
            byte[] first=ExistingBody(17,65539),last=first.ToArray();
            new byte[]{17,63,97,213}.CopyTo(last,65534);
            ImageResult result;
            NativeDiskLayout planned;
            string digest;
            using(var host=Session.Image(input))
            {
                var selected=host.Inspect(host.Layout.Single());
                var tree=host.Read(selected.Selection.Volumes.Single());
                Require(host.CheckSpace().Consistent,"disk space review");
                var identity=host.WorkspaceIdentity();
                using var source=new FreshImageFile.CopySource(input,target,session:host);
                Require(source.SeedBytes==disk.Length && source.Binding.SourceDisk==original &&
                    source.Binding.Sha256==Hash(inner) && source.Binding.StoredSha256==Hash(disk) &&
                    source.Binding.Identity==identity && ReferenceEquals(source.Binding.Dispatch,tree),
                    "whole disk identity and bounded APFS view");
                Reject<InvalidDataException>(()=>source.Take(input,target,null),"cannot drop the disk session");
                using var writer=new Durable(input,target,owner:host,prepared:source);
                planned=writer.Disk!;
                Require(planned.Valid && planned.SectorBytes==sector && planned.PartitionBytes==inner.Length &&
                    new[]{planned.PartitionId,planned.DiskId,original.PartitionId,original.DiskId}.Distinct().Count()==4,
                    "distinct GPT identifiers");
                using var lab=new Lab(tree,journal,barrier:true,identity:identity,imageAttributes:true);
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var linked=lab.Open(@"\hardlink");
                var moved=lab.Open(@"\empty");
                var note=lab.New(@"\note");
                Require(lab.Put(linked,[3,2,1],5)==0 && lab.Put(note,first)==0 &&
                    lab.Fs.Rename(moved.Node,moved.Desc,@"\empty",@"\renamed",false)==0,"initial disk edits");
                lab.Close(linked);
                lab.Close(moved);
                Require(lab.Fs.Flush(note.Node,note.Desc,out _)==0 && writer.Xid==5 &&
                    writer.FinalDigest==null && writer.FinalDiskDigest==null &&
                    !File.Exists(target),"first private checkpoint "+lab.Counters.LastError);
                long sent=writer.Transferred;
                Require(sent is >65539 and <(256<<10) && lab.Fs.Flush(null!,null!,out _)==0 &&
                    writer.Transferred==sent && writer.Xid==5,"idle disk flush");
                Require(lab.Put(note,last[65534..65538],65534)==0 &&
                    lab.Fs.Flush(null!,null!,out _)==0 && writer.Xid==6 && writer.Transferred>sent &&
                    writer.Transferred<sent+(128<<10) && lab.Bytes(note).SequenceEqual(last),
                    "cross-window edit in a second checkpoint "+lab.Counters.LastError);
                lab.Close(note);
                sent=writer.Transferred;
                Require(lab.Fs.Drain() && writer.Xid==6 && writer.Transferred==sent+4096 &&
                    !File.Exists(target) && lab.Stops==0,"drain rewrites just the APFS primary");
                digest=writer.FinalDigest!;
                result=writer.Commit();
                Require(result.SourceSha256==Hash(disk) && result.Sha256==writer.FinalDiskDigest &&
                    result.Sha256!=digest && result.Bytes==disk.Length && result.Generation==lab.Tree.Generation &&
                    result.WorkspaceSha256==lab.Log.Fingerprint && result.ContainerId==selected.Container.Uuid &&
                    result.VolumeId==tree.Volume.Uuid && !File.Exists(writer.PartialPath),"confirmed release");
            }
            var saved=File.ReadAllBytes(target);
            Require(Hash(saved)==result.Sha256 && Hash(saved.AsSpan(Edge,inner.Length))==digest &&
                Hash(File.ReadAllBytes(journal))==result.WorkspaceSha256,"disk, partition and log receipts");
            using(var output=new BufferSource(saved))
                Require(GptEnvelope.Inspect(output).Layout==planned,"both GPT regions survived all barriers");
            using(var session=Session.Image(target))
            {
                foreach(ulong xid in new ulong[]{6,5,4})
                {
                    var view=session.Inspect(session.Layout.Single(),xid);
                    var tree=session.Read(view.Selection.Volumes.Single());
                    Require(session.CheckSpace().Consistent && tree.Volume.Uuid==result.VolumeId &&
                        tree.Volume.Xid==xid && (xid==4?tree.Find("note")==null:
                            Contents(tree,"note").SequenceEqual(xid==5?first:last)),"disk checkpoint "+xid);
                    tree.Verify(true);
                }
            }
            if(!fold)DiskFaults(prefix,disk,inner,original);
            Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(disk),"unchanged original disk image");
            Console.WriteLine($"DISK-SESSION  {Path.GetFileName(root)} {label} {Hash(disk)} {Hash(inner)} "+
                $"{result.WorkspaceSha256} {result.Sha256} {digest}");
        }

        static void DiskFaults(string prefix,byte[] disk,byte[] inner,NativeDiskLayout original)
        {
            string input=prefix+".img",unused=prefix+"-unused.img",altered=prefix+"-altered.img";
            Reject<IOException>(()=>new Stage(input,input),"no in-place disk session");
            Reject<IOException>(()=>new Stage(input,prefix+".apfs"),"refuse a flat destination");
            var bad=disk.ToArray();
            bad[Edge-1]^=1;
            WriteSeed(altered,bad);
            Reject<InvalidDataException>(()=>new Stage(altered,unused),"preserve custom alignment bytes");
            Require(!File.Exists(unused),"no destination on refusal");
            using(var host=Session.Image(input))
            {
                var current=host.Inspect(host.Layout.Single());
                host.Read(current.Selection.Volumes.Single());
                Require(host.CheckSpace().Consistent,"checked session");
                _=host.WorkspaceIdentity();
                using var wrong=new ImageSource(prefix+"-saved.img");
                Reject<InvalidDataException>(()=>new ExistingVolume.SourceBinding(wrong,host,default,null),
                    "another disk cannot claim a verified session");
                using var stage=new Stage(input,unused,owner:host);
                var old=host.Inspect(host.Layout.Single(),3);
                host.Read(old.Selection.Volumes.Single());
                Reject<IOException>(()=>stage.Finish(stage.Binding.Source),"switched catalog");
            }
            using(var stage=new Stage(input,unused))
            {
                var next=stage.Binding.Source;
                Reject<InvalidDataException>(()=>stage.Drained(next,default),"no digest before clean comparison");
                stage.Finish(next);
                Reject<InvalidDataException>(()=>stage.Drained(new ExistingVolume(inner),default),
                    "an identical but different view cannot claim the measured digest");
                Reject<OperationCanceledException>(()=>stage.Drained(next,new(true)),"cancel at receipt");
                var proof=stage.Drained(next,default);
                Require(proof.Partition==Convert.ToHexString(SHA256.HashData(inner)) &&
                    proof.Disk==Convert.ToHexString(SHA256.HashData(DiskBytes(stage.Disk!,inner))),
                    "whole planned GPT digest and unchanged partition measured before release");
                Reject<OperationCanceledException>(()=>stage.Commit(next,new(true)),"canceled after drain");
            }
            Require(!File.Exists(unused),"failed stages stay private");
            string copy=prefix+"-idle.img";
            ImageResult result;
            using(var stage=new Stage(input,copy))
            {
                stage.Finish(stage.Binding.Source);
                result=stage.Commit(stage.Binding.Source);
                Require(stage.Transferred==0 && result.Bytes==disk.Length && result.Sha256!=result.SourceSha256 &&
                    stage.Disk!.DiskId!=original.DiskId,"no APFS edits, fresh disk and partition IDs");
                Reject<IOException>(()=>File.OpenRead(copy).Dispose(),"exclusive until the staging owner closes");
            }
            var bytes=File.ReadAllBytes(copy);
            Require(bytes.AsSpan(Edge,inner.Length).SequenceEqual(inner) &&
                result.Sha256==Convert.ToHexString(SHA256.HashData(bytes)),"idle APFS partition matches");
            using(var stage=new Stage(input,unused))
            {
                stage.Finish(stage.Binding.Source);
                WriteSeed(unused,[7,8,9]);
                Reject<IOException>(()=>stage.Commit(stage.Binding.Source),"competing GPT destination");
                Require(File.ReadAllBytes(unused) is [7,8,9],"earlier file wins");
            }
        }
    }
}
