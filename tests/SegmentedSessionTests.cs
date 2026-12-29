using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void SegmentedSessionChecks(string root,bool mount)
    {
        string dir=Path.GetFullPath(Path.Combine(root,"segment-tests"));
        string[] paths=Enumerable.Range(1,5)
            .Select(i=>Path.Combine(dir,i==1?"Timeline.dmg":$"Timeline.{i:000}.dmgpart")).ToArray();
        var order=new[]{3,0,4,2,1}.Select(i=>paths[i]).ToArray();
        void Released()
        {
            foreach(var path in paths)
                using(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None)){}
        }
        void TryOpen(string[] inputs,bool recorded=true,CancellationToken token=default)
        {
            using var session=Session.SegmentedImage(inputs,token,recorded);
        }
        Reject<ArgumentException>(()=>TryOpen(paths[..1]),"single part is not a set");
        Reject<ArgumentException>(()=>TryOpen(Enumerable.Repeat(paths[0],65).ToArray()),"no more than 64 files");
        Reject<OperationCanceledException>(()=>TryOpen(paths,true,new(true)),"canceled before opening");
        Reject<InvalidDataException>(()=>TryOpen(order,false),"explicit CLI order");
        Reject<InvalidDataException>(()=>TryOpen(paths[..4]),"missing tail");
        Reject<InvalidDataException>(()=>TryOpen([..paths[..4],Path.Combine(dir,".",Path.GetFileName(paths[0]))]),"aliased path");
        Reject<InvalidDataException>(()=>TryOpen([..paths[..4],Path.Combine(dir,"a.sparsebundle","bands","a.dmg")]),
            "bundle member");
        Released();
        using(var session=Session.SegmentedImage(order,useRecordedOrder:true))
        {
            Array.Fill(order,"invalid");
            Require(session.SegmentFiles.SequenceEqual(paths) && session.Location==paths[0] &&
                session.ImageFileBytes==10841 && session.ImageInfo is {SegmentCount:5} &&
                session.Device==null && !session.Failed && session.ImageCheck==null,"ordered immutable paths and source scope");
            var view=session.Inspect(session.Layout.Single());
            var tree=session.Read(view.Selection.Volumes.Single());
            var files=tree.Root.Descendants().Where(f=>!f.IsFolder).ToArray();
            Require(view.Selection.Checkpoint.Xid==20 && files.Length==11 && files.All(f=>f.Readable) &&
                files.Sum(f=>f.Length)==30659,"latest files before full verification");
            var checkedImage=session.CheckImage();
            Require(checkedImage.LogicalSha256=="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7" &&
                checkedImage.StoredSha256=="ba4673df204a8fda04351d3a0f15609478e660198173a961d0fa65b7f9ef72db" &&
                checkedImage.Segments.Count==5 && checkedImage.StoredCrcVerified && checkedImage.LogicalBytesWithCrc==499712,
                "verified stored and logical scopes");
            for(int i=0;i<paths.Length;i++)
            {
                var part=checkedImage.Segments[i];
                Require(part.Number==i+1 && part.StoredBytes==new FileInfo(paths[i]).Length &&
                    part.StoredSha256==Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(paths[i]))),
                    "component digest "+i);
            }
            Reject<OperationCanceledException>(()=>session.CheckImage(new(true)),"cancel second verification");
            Require(!session.Failed && session.ImageCheck==null,"no stale digest after cancellation");
            Require(session.CheckImage().StoredSha256==checkedImage.StoredSha256,"can verify again");
            Console.WriteLine("PASS  reordered picker, strict CLI order, all five hashes, cancellation and handle release");
            if(mount)
            {
                char letter=TemporaryLetter();
                using(var disk=session.Attach(letter))
                {
                    disk.Check();
                    Reject<InvalidOperationException>(()=>session.CheckImage(),"no image scan when mounted");
                    foreach(var entry in files)
                    {
                        var path=Path.Combine(disk.Root,entry.Path.TrimStart('\\'));
                        Require(Digest(path).Equals(tree.ComputeHash(entry),StringComparison.OrdinalIgnoreCase),
                            "mounted segmented file "+entry.Path);
                    }
                    Require(Directory.GetFiles(disk.Root,"*",SearchOption.AllDirectories).Length==files.Length &&
                        disk.Counters.Errors==0,"same number of files on Windows");
                }
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"segmented image letter released");
                Console.WriteLine("PASS  11 mounted files from a five-part APFS image verified and letter released");
            }
        }
        Released();
    }
}
