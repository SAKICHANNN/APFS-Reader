using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void SparseOutputTests()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"checkout-local exports");
        using var art=new InputPath(Path.GetFullPath("artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        const int mib=1<<20;
        int before=count;
        string Image(string name)=>Path.Combine(folder.Folder,name+".apfs");
        string source=Image("blank"),target=Image("saved");
        string changes=Path.Combine(folder.Folder,"changes.apfswork");
        static string Digest(string path)
        {
            using var file=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        static Catalog OpenImage(Session s)
        {
            var view=s.Inspect(s.Layout.Single());
            var tree=s.Read(view.Selection.Volumes.Single());
            Require(s.CheckSpace() is {Complete:true,Consistent:true} &&
                tree.Allocations is {Complete:true,Unchecked:0,Conflicts:0} && !tree.NeedsAttention,
                "independent catalog and allocation check");
            return tree;
        }

        Require(new DriveInfo(source[..3]).AvailableFreeSpace>512L*mib,"space for retained inputs");
        Reject<OperationCanceledException>(()=>NativeImages.CreateSparse(source,64,cancel:new(true)),"cancel before opening");
        using(var recipe=Fresh(64,[],(_,_,_)=>throw new Exception("empty source")))
        {
            var plan=new SparseExport(recipe);
            Require(plan.Prefix==4L*mib && plan.Length==64L*mib,"round up the planned region");
            Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(target,plan.Length,
                ImageAllocation.SparseExport),"export missing recipe");
            Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(target,16L*mib,
                ImageAllocation.SparseExport,plan),"mismatched recipe");
            Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(target,plan.Length,
                ImageAllocation.SparseStage,plan),"no stage promotion");
            Require(!Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"no file for invalid request");
            using var file=FreshImageFile.CreateSparse(target,recipe);
            file.Append(new byte[plan.Prefix]);
            Reject<IOException>(()=>file.Append([1]),"refuse nonzero bytes beyond the prefix");
            Reject<InvalidOperationException>(()=>file.Commit(),"failed image cannot publish");
            Require(!File.Exists(target) && File.Exists(file.PartialPath),"retain failed stage");
        }

        var original=NativeImages.CreateSparse(source,64,"Studio");
        Require(original.Bytes==64L*mib && original.Sha256==Digest(source) &&
            File.GetAttributes(source).HasFlag(FileAttributes.SparseFile) && Allocated(source) is >0 and <=4L*mib,
            "sparse blank and independent full-file readback");
        Reject<IOException>(()=>NativeImages.CreateSparse(source,64),"no replacement");
        var body=new byte[9*mib+8221];
        var random=new Random(378);
        random.NextBytes(body.AsSpan(0,65540));
        random.NextBytes(body.AsSpan(4*mib-4,8));
        random.NextBytes(body.AsSpan(body.Length-19));
        using(var session=Session.Image(source))
        {
            var catalog=OpenImage(session);
            using var guard=WorkspaceFileGuard.Open(changes,true);
            using var log=new WorkspaceLog(guard.Stream,session.WorkspaceIdentity(),true);
            var tree=new WorkspaceTree(catalog,log,guard.AvailableBytes);
            tree.Create(@"\Files",true,0);
            var file=tree.Create(@"\Files\Sample.bin",false,0);
            tree.Write(file,0,body.AsSpan(0,65540));
            tree.Write(file,4*mib-4,body.AsSpan(4*mib-4,8));
            tree.Write(file,body.Length-19,body.AsSpan(body.Length-19));
            log.VerifyCommitted();
            Reject<IOException>(()=>NativeImages.SaveSparse(source,changes,target,192),"exclusive workspace");
        }

        string expected=Digest(changes);
        Reject<InvalidDataException>(()=>NativeImages.SaveSparse(source,changes,target,192,new string('0',64)),
            "wrong workspace receipt");
        Reject<IOException>(()=>NativeImages.SaveSparse(source,changes,source,192,expected),"no overwrite of source");
        using(var cancel=new CancellationTokenSource())
        {
            int partials=Directory.GetFiles(folder.Folder,"*.partial").Length;
            Reject<OperationCanceledException>(()=>NativeImages.SaveSparse(source,changes,target,192,expected,cancel.Token,
                new OnLocalProgress(step=>
                {
                    if(step.Step=="回读新镜像并核对 SHA-256" && step.Count>=16L*mib)cancel.Cancel();
                })),"cancel during final read");
            Require(!File.Exists(target) && Directory.GetFiles(folder.Folder,"*.partial").Length==partials+1,
                "no publication after cancellation");
        }
        var output=NativeImages.SaveSparse(source,changes,target,192,expected);
        long allocated=Allocated(target);
        Require(output.Files==1 && output.Folders==1 && output.DataBytes==body.Length && output.Bytes==192L*mib,
            "full logical size and file counts");
        Require(output.Sha256==Digest(target) && output.WorkspaceSha256==expected,"workspace and output receipts");
        Require(output.SourceSha256!=null && Convert.FromHexString(output.SourceSha256)
            .AsSpan().SequenceEqual(Convert.FromHexString(original.Sha256)),"identical input hash bytes");
        Require(output.VolumeId!=original.VolumeId && output.ContainerId!=original.ContainerId,"independent IDs");
        Require(File.GetAttributes(target).HasFlag(FileAttributes.SparseFile) && allocated is >0 and <=12L*mib,
            "allocation within the rounded live prefix");
        using(var session=Session.Image(target))
        {
            var tree=OpenImage(session);
            var entry=tree.Root.Children.Single().Children.Single();
            Require(entry.Name=="Sample.bin" && entry.Length==body.Length,"reopened file name and length");
            var actual=new byte[body.Length];
            Array.Fill(actual,(byte)0x53);
            tree.Read(entry,0,actual);
            Require(actual.AsSpan().SequenceEqual(body),"all bytes, interior zeroes and last page");
        }
        string other=Image("concurrent");
        bool competing=false;
        Reject<IOException>(()=>NativeImages.SaveSparse(source,changes,other,64,expected,progress:new OnLocalProgress(step=>
        {
            if(competing || step.Step!="回读新镜像并核对 SHA-256" || step.Count!=step.Total)return;
            Require(!File.Exists(other),"staged export has no final name");
            using var winner=new FileStream(other,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            winner.Write("independent copy"u8);
            competing=true;
        })),"non-replacing final rename");
        Require(competing && File.ReadAllBytes(other).AsSpan().SequenceEqual("independent copy"u8),
            "concurrent file survived unchanged");
        Require(Digest(source)==original.Sha256 && Digest(changes)==expected,"originals unchanged");
        // Sizing must run inside the existing receipt and publication
        // checks. A smaller profile should create one output, even after
        // refusing the same data at an explicitly requested 4 MiB.
        string small=Image("automatic");
        int files=Directory.GetFiles(folder.Folder).Length;
        Reject<InvalidDataException>(()=>NativeImages.Save(source,changes,small,4,expected),"fixed size too small");
        Reject<InvalidDataException>(()=>NativeImages.SaveFitted(source,changes,small,true,new string('0',64)),
            "automatic sizing requires the same receipt checks");
        Reject<OperationCanceledException>(()=>NativeImages.SaveFitted(source,changes,small,cancel:new(true)),
            "cancel before sizing");
        Require(Directory.GetFiles(folder.Folder).Length==files,"no probing files for failed planning");
        var compact=NativeImages.SaveFitted(source,changes,small,true,expected);
        Require(Directory.GetFiles(folder.Folder).Length==files+1 && compact.Bytes==16L*mib &&
            compact.Sha256==Digest(small) && compact.WorkspaceSha256==expected && compact.DataBytes==body.Length &&
            File.GetAttributes(small).HasFlag(FileAttributes.SparseFile),"smallest sparse profile and trusted inputs");
        using(var session=Session.Image(small))
        {
            var tree=OpenImage(session);
            var actual=new byte[body.Length];
            tree.Read(tree.Root.Children.Single().Children.Single(),0,actual);
            Require(actual.AsSpan().SequenceEqual(body),"automatic sparse export payload");
        }
        Reject<IOException>(()=>NativeImages.SaveFitted(source,changes,small),"cannot replace an earlier export");
        string dense=Image("automatic-dense");
        var ordinary=NativeImages.SaveFitted(source,changes,dense,expectedWorkspace:expected);
        Require(ordinary.Bytes==compact.Bytes && ordinary.Sha256==Digest(dense) &&
            !File.GetAttributes(dense).HasFlag(FileAttributes.SparseFile),"same profile for dense export");
        Require(Digest(source)==original.Sha256 && Digest(changes)==expected &&
            Digest(small)==compact.Sha256,"fitted exports leave all inputs intact");
        Console.WriteLine($"SPARSE  logical={output.Bytes} data={body.Length} allocated={allocated}");
        Console.WriteLine($"PASS  {count-before} sparse output checks");
    }
}
