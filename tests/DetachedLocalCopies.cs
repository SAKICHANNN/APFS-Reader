using System.Security.Cryptography;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void DetachedLocalCopies(CreatedLocalDrive created,string previous,string final,long generation,byte[] expected)
    {
        string workspace=created.Workspace,starter=created.Starter.Path;
        string directory=Path.GetDirectoryName(workspace)!;
        string FileAt(string name)=>Path.Combine(directory,name);
        static string Hash(string file)
        {
            using var input=File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(input));
        }
        void Sources()
        {
            Require(Hash(workspace)==final && Hash(starter)==created.Starter.Sha256 &&
                !Directory.EnumerateFiles(directory,"*.apfscheck").Any(),"read-only sources and no minted check");
        }
        PreviewLocalPair(workspace,starter,previous,final,expected);
        EarlierLocalPair(workspace,previous,final,generation);
        Sources();
        string review=FileAt("Review.apfs"),saved=FileAt("Checked.apfs");
        int countBefore=Directory.GetFiles(directory).Length;
        Reject<OperationCanceledException>(()=>NativeImages.SaveLocalCopy(workspace,review,null,new(true)),"copy canceled");
        Reject<InvalidDataException>(()=>NativeImages.SaveLocalCopy(workspace,review,previous),"never downgrade a stale check");
        Reject<ArgumentException>(()=>NativeImages.SaveLocalCopy(workspace,review,""),"missing check must be explicit");
        Reject<IOException>(()=>NativeImages.SaveLocalCopy(workspace,starter,null),"starter is never a destination");
        using(var locked=new FileStream(workspace,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>NativeImages.SaveLocalCopy(workspace,review,null),"busy edits cannot be exported");
        Require(!File.Exists(review) && Directory.GetFiles(directory).Length==countBefore,"no stage on failed input checks");
        Sources();
        void Check(string destination,string? digest)
        {
            var result=NativeImages.SaveLocalCopy(workspace,destination,digest);
            Require(result.Path==destination,"output path");
            Require(result.SourceSha256 is {Length:64} source &&
                Convert.FromHexString(source).AsSpan().SequenceEqual(Convert.FromHexString(created.Starter.Sha256)),
                "source digest bytes");
            Require(result.WorkspaceSha256==final && result.Generation==generation,"exact workspace and step");
            Require(result.DataBytes==expected.Length && result.Files==1 && result.Bytes==16L<<20,"standalone dimensions");
            Require(result.VolumeId!=created.Starter.VolumeId && result.ContainerId!=created.Starter.ContainerId,
                "new standalone identities");
            Require(File.GetAttributes(destination).HasFlag(FileAttributes.SparseFile) &&
                Hash(destination)==result.Sha256,"standalone sparse output and full readback");
            using var session=Session.Image(destination);
            var view=session.Inspect(session.Layout.Single());
            var tree=session.Read(view.Selection.Volumes.Single());
            var bytes=new byte[expected.Length];
            tree.Read(tree.Root.Children.Single(),0,bytes);
            Require(bytes.AsSpan().SequenceEqual(expected),"independent copy contents");
            Sources();
        }
        Check(review,null);
        Check(saved,final);
        string kept=Hash(review);
        Reject<IOException>(()=>NativeImages.SaveLocalCopy(workspace,review,final),"no replacement");
        Require(Hash(review)==kept,"existing copy preserved");
        string interrupted=FileAt("Interrupted.apfswork");
        File.Copy(starter,LocalDrives.StarterPath(interrupted));
        File.Copy(workspace,interrupted);
        using(var tail=new FileStream(interrupted,FileMode.Append))tail.WriteByte(7);
        string hash=Hash(interrupted);
        string blocked=FileAt("Refused.apfs");
        Reject<InvalidDataException>(()=>NativeImages.SaveLocalCopy(interrupted,blocked,null),"refuse incomplete tail");
        Reject<InvalidDataException>(()=>LocalDrives.OpenReadOnly(interrupted,null),"preview refuses tail too");
        Reject<InvalidDataException>(()=>LocalDrives.OpenEarlierReadOnly(interrupted,hash,1),"matching tail digest refused");
        Reject<WorkspaceHistoryUnavailable>(()=>WorkspaceHistory.PreviewLocal(interrupted,hash),"no steps on interrupted log");
        Require(!File.Exists(blocked) && Hash(interrupted)==hash,"no silent truncation");
        string mismatch=FileAt("Mismatch.apfswork");
        File.Copy(starter,LocalDrives.StarterPath(mismatch));
        File.Copy(workspace,mismatch);
        using(var wrong=new FileStream(LocalDrives.StarterPath(mismatch),FileMode.Open,FileAccess.Write))
        {
            wrong.Position=wrong.Length-1;
            wrong.WriteByte(5);
        }
        Reject<InvalidDataException>(()=>NativeImages.SaveLocalCopy(mismatch,blocked,null),"wrong starter stays blocked");
        Reject<InvalidDataException>(()=>LocalDrives.OpenReadOnly(mismatch,null),"preview refuses wrong starter");
        Reject<InvalidDataException>(()=>LocalDrives.OpenEarlierReadOnly(mismatch,final,1),"no earlier view with changed starter");
        Require(!File.Exists(blocked),"no copy for a mismatched source");
        Sources();
        string ordinary=FileAt("Ordinary.apfswork");
        var baseImage=NativeImages.Create(LocalDrives.StarterPath(ordinary),16);
        using(var session=Session.Image(baseImage.Path))
        {
            var layout=session.Inspect(session.Layout.Single());
            session.Read(layout.Selection.Volumes.Single());
            session.CheckSpace();
            string identity=session.WorkspaceIdentity();
            string digest=WorkspaceFileGuard.PublishEmptyJournal(ordinary,identity,()=>{},default,null);
            Reject<InvalidDataException>(()=>NativeImages.SaveLocalCopy(ordinary,blocked,digest),
                "a valid general workspace is not a local drive");
            Require(!File.Exists(blocked) && Hash(ordinary)==digest && Hash(baseImage.Path)==baseImage.Sha256,
                "reject the other layout before publication");
        }
        Console.WriteLine("PASS  offline local copies, prior checks, source identity, locked inputs and interrupted journals");
    }
}
