using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static int CheckpointExit()
    {
        try{return CycleCases.ExitWithOpenCheckpoint();}
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }

    static partial class CycleCases
    {
        // Keep the private handle rooted until process teardown. Neither
        // FinishChunks nor CommitChunks nor stage disposal runs on success.
        static FreshImageFile? stoppedStage;

        internal static int ExitWithOpenCheckpoint()
        {
            LocalRunner();
            var project=Environment.CurrentDirectory;
            Require(stoppedStage==null && new DriveInfo(project[..3]).AvailableFreeSpace>(2L<<30)+(192L<<20),
                "space for an isolated checkpoint test");
            using var art=new InputPath(Path.Combine(project,"artifacts"));
            using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
            string name="fresh-apfs-"+Guid.NewGuid().ToString("N");
            string folder=Path.Combine(scratch.Folder,name);
            if(!CreateCycleDirectory(folder,0))throw new IOException("New test folder required.");
            using var pin=new InputPath(folder);
            string path=Path.Combine(folder,"never.apfs");
            var previous=ChunkVolumeCases.Create(192);
            FreshImageFile? stage=null;
            try
            {
                var primary=previous.View.Page(0);
                stage=FreshImageFile.StartChunks(path,previous,out var current);
                for(int xid=2;xid<=11;xid++)
                {
                    var next=ChunkVolumeCases.Next(previous,xid);
                    try
                    {
                        current.Dispose();
                        current=stage.ReviseChunks(previous,next);
                        stage.InspectChunks(next,current);
                    }
                    catch{next.Dispose();throw;}
                    previous.Dispose();
                    previous=next;
                }
                var actual=new Container(current);
                var raw=new byte[4096];
                current.Read(0,raw);
                Require(actual.Latest.Xid==11 && actual.Log.IsEmpty && raw.AsSpan().SequenceEqual(primary) &&
                    !File.Exists(path) && Path.GetDirectoryName(stage.PartialPath)==folder,
                    "checked opening header and unpublished checkpoint");
                using var expected=previous.View.Overlay(new Dictionary<int,byte[]>{{0,primary}});
                string digest=expected.Sha256();
                Console.WriteLine($"OPEN  {name}  {Path.GetFileName(stage.PartialPath)}  {digest}");
                Console.Out.Flush();
                stoppedStage=stage;
                return InterruptedExit;
            }
            finally
            {
                previous.Dispose();
                if(stoppedStage==null)stage?.Dispose();
            }
        }
    }
}
