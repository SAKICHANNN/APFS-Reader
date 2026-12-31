using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class RevisionWatch(Action<ScanProgress> report):IProgress<ScanProgress>
    {
        public void Report(ScanProgress update)=>report(update);
    }

    static void SaveExistingCopy(ExistingVolume source,string prefix,string flat,string journal,string expected,
        string planned,byte[] payload)
    {
        string saved=prefix+"-saved.apfs",other=prefix+"-unused.apfs";
        ImageResult Save(string destination,string check,CancellationToken cancel=default,RevisionWatch? progress=null)=>
            NativeImages.SaveRevision(flat,journal,destination,check,cancel,progress);
        Reject<IOException>(()=>Save(flat,expected),"cannot replace the input");
        Reject<ArgumentException>(()=>Save(other,new string('0',64)),"empty check");
        Reject<InvalidDataException>(()=>Save(other,new string('B',64)),"wrong retained check");
        Reject<OperationCanceledException>(()=>Save(other,expected,new(true)),"cancel before any work");
        using(var held=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>Save(other,expected),"cannot take a live journal");
        string tail=prefix+"-incomplete.apfswork";
        using(var file=new FileStream(tail,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            file.Write(File.ReadAllBytes(journal));
            file.WriteByte(42);
        }
        Reject<InvalidDataException>(()=>NativeImages.SaveRevision(flat,tail,other,expected),"uncommitted suffix");
        NoRecovery(flat,journal,prefix,source,tail);
        Require(!File.Exists(other) && !File.Exists(saved),"preflight never publishes a file");

        foreach(string phase in new[]{"Writing the edited copy","Rechecking both originals"})
        {
            using var cancel=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>Save(other,expected,cancel.Token,new(update=>
            {
                if(update.Step==phase && (phase.StartsWith("Rechecking",StringComparison.Ordinal) || update.Count>0))
                    cancel.Cancel();
            })),"cancel at "+phase);
            Require(cancel.IsCancellationRequested && !File.Exists(other),"canceled copy has no final name");
        }
        string race=prefix+"-late.apfs";
        Reject<IOException>(()=>Save(race,expected,progress:new(update=>
        {
            if(update.Step!="Rechecking both originals")return;
            using var winner=new FileStream(race,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            winner.Write([4,5,6]);
        })),"late competing destination");
        Require(File.ReadAllBytes(race) is [4,5,6],"later file preserved");

        var result=Save(saved,expected.ToLowerInvariant());
        string Hash()=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(saved)));
        Require(result.Path==saved && result.Sha256==planned && Hash()==planned && result.Bytes==source.Length &&
            result.SourceSha256==source.Digest && result.WorkspaceSha256==expected && result.Generation>0 &&
            result.VolumeId==source.Volume.Uuid,"published receipt and full digest");
        Reject<IOException>(()=>Save(saved,expected),"never replace a previous result");
        Require(Hash()==planned,"successful result intact");
        using var image=Session.Image(saved);
        var view=image.Inspect(image.Layout.Single());
        var tree=image.Read(view.Selection.Volumes.Single());
        Require(image.CheckSpace().Consistent && view.Container.Uuid==result.ContainerId &&
            view.Container.Latest.Xid==5 && view.Container.Checkpoints.Any(x=>x.Xid==4) &&
            tree.Find("Projects/previous")?.ObjectId==18 && Contents(tree,"Projects/draft").SequenceEqual(payload),
            "ordinary reader sees the new checkpoint");
        var prior=image.Inspect(image.Layout.Single(),4);
        var old=image.Read(prior.Selection.Volumes.Single());
        Require(old.Find("empty")?.ObjectId==18 && old.Find("Projects")==null &&
            Contents(old,"hardlink").SequenceEqual(Contents(source.View,"dir/file")),"retained original view");
    }
}
