using Apfs.Core;
using Apfs.Mount;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static int ExistingExit(bool fold)
    {
        try
        {
            MountRuntime.Prepare();
            return CycleCases.ExistingChild(fold);
        }
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }

    static partial class CycleCases
    {
        internal static int ExistingChild(bool fold)
        {
            LocalRunner();
            string project=Environment.CurrentDirectory;
            Require(new DriveInfo(project[..3]).AvailableFreeSpace>256L<<20,"existing image test headroom");
            using var art=new InputPath(Path.Combine(project,"artifacts"));
            using var scratch=new InputPath(Path.Combine(art.Folder,"scratch"));
            string name="existing-exit-"+Guid.NewGuid().ToString("N");
            string folder=Path.Combine(scratch.Folder,name);
            if(!CreateCycleDirectory(folder,0))throw new IOException("New test folder required.");
            using var pin=new InputPath(folder);
            WorkspaceCalls.ExitOpen(folder,fold);
            return InterruptedExit;
        }
    }

    static partial class WorkspaceCalls
    {
        // Both handles and the Windows file context remain live until
        // process teardown. The last committed edit has no APFS flush yet.
        static (Durable Writer,Lab Lab,FileContext Item)? openExisting;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void ExitOpen(string folder,bool fold)
        {
            Require(openExisting==null,"single-use interruption");
            string input=Path.Combine(folder,"source.apfs"),output=Path.Combine(folder,"never.apfs");
            WriteSeed(input,ExistingFixture(fold));
            var writer=new Durable(input,output);
            Lab? lab=null;
            try
            {
                lab=new Lab(writer.Binding.Source.View,Path.Combine(folder,"edits.apfswork"),barrier:true,
                    identity:writer.Binding.Identity,imageAttributes:true);
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                var item=lab.Open(@"\hardlink");
                for(int i=5;i<=26;i++)
                {
                    var body=ExistingBody(i,8193);
                    Require(lab.Put(item,body)==0 && lab.Fs.Flush(item.Node,item.Desc,out _)==0 &&
                        writer.Xid==(ulong)i && writer.Generation==lab.Tree.Generation &&
                        lab.Bytes(item).SequenceEqual(body),"checked Windows checkpoint");
                }
                Require(lab.Put(item,[7,61,122,250],4094)==0 && lab.Tree.Generation==writer.Generation+1 &&
                    lab.Stops==0 && !File.Exists(output) && Path.GetDirectoryName(writer.PartialPath)==folder,
                    "one more journal commit without a native checkpoint");
                string digest=lab.Log.Fingerprint??throw new InvalidDataException("Missing log digest.");
                lab.Log.VerifyCommitted(default,digest);
                Console.WriteLine($"EXISTING-EXIT  {Path.GetFileName(folder)} {Path.GetFileName(writer.PartialPath)} "+
                    $"{writer.Xid} {writer.Generation} {lab.Tree.Generation} {digest}");
                Console.Out.Flush();
                openExisting=(writer,lab,item);
            }
            finally
            {
                if(openExisting==null)
                {
                    lab?.Dispose();
                    writer.Dispose();
                }
            }
        }
    }
}
