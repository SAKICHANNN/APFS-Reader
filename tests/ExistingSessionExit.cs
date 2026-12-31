using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static int ExistingExit(bool fold,string? draft=null,int sector=0)
    {
        try
        {
            MountRuntime.Prepare();
            return CycleCases.ExistingChild(fold,draft,sector);
        }
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }

    static partial class CycleCases
    {
        internal static int ExistingChild(bool fold,string? draft,int sector)
        {
            LocalRunner();
            string project=Environment.CurrentDirectory;
            Require(new DriveInfo(project[..3]).AvailableFreeSpace>256L<<20,"existing image test headroom");
            using var art=new InputPath(Path.Combine(project,"artifacts"));
            using var scratch=new InputPath(Path.Combine(art.Folder,"scratch"));
            Require(sector is 0 or 512 or 4096,"supported interruption layout");
            string name=(sector==0?"existing-exit-":"disk-exit-")+Guid.NewGuid().ToString("N");
            string folder=Path.Combine(scratch.Folder,name);
            if(!CreateCycleDirectory(folder,0))throw new IOException("New test folder required.");
            using var pin=new InputPath(folder);
            WorkspaceCalls.ExitOpen(folder,fold,draft,sector);
            return InterruptedExit;
        }
    }

    static partial class WorkspaceCalls
    {
        // Both handles and the Windows file context remain live until
        // process teardown. The last journal edits have no APFS flush yet.
        static (Durable Writer,Lab Lab,FileContext Item)? openExisting;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void ExitOpen(string folder,bool fold,string? draft,int sector)
        {
            Require(openExisting==null,"single-use interruption");
            string ext=sector==0?".apfs":".img";
            string input=Path.Combine(folder,"source"+ext),output=Path.Combine(folder,"never"+ext);
            byte[] seed=ExistingFixture(fold);
            WriteSeed(input,sector==0?seed:DiskBytes(NativeDiskLayout.New(sector,seed.Length),seed));
            var writer=new Durable(input,output);
            Lab? lab=null;
            try
            {
                lab=new Lab(writer.Binding.Source.View,Path.Combine(folder,"edits.apfswork"),barrier:true,
                    identity:writer.Binding.Identity,imageAttributes:true);
                writer.Attach(lab.Tree,lab.File);
                lab.Barrier=writer.Flush;
                const string temp=@"\editor.tmp";
                const uint hints=WorkspaceTree.Hidden|WindowsFileHints.Temporary|WindowsFileHints.NotIndexed;
                Require(draft is null or "pending" or "replacement","interruption case");
                var item=draft==null?lab.Open(@"\hardlink"):lab.New(temp,hints,draft=="pending"?OnClose:0);
                for(int i=5;i<=26;i++)
                {
                    var body=ExistingBody(i,draft==null?8193:65539);
                    Require(lab.Put(item,body)==0 && lab.Fs.Flush(item.Node,item.Desc,out _)==0 &&
                        writer.Xid==(ulong)i && writer.Generation==lab.Tree.Generation &&
                        lab.Bytes(item).SequenceEqual(body),"checked Windows checkpoint");
                }
                Require(lab.Put(item,[7,61,122,250],draft==null?4094UL:65534UL)==0,"final cross-page write");
                if(draft=="pending")
                    Require(((WorkspaceTree.Node)item.Node).DeletePending,"delete awaits cleanup");
                if(draft=="replacement")
                {
                    const uint keep=WindowsFileHints.NotIndexed;
                    Require(lab.Fs.SetBasicInfo(item.Node,item.Desc,keep,0,0,0,0,out _)==0 &&
                        lab.Fs.Rename(item.Node,item.Desc,temp,@"\empty",true)==0 &&
                        lab.Fs.SetBasicInfo(item.Node,item.Desc,keep|WorkspaceTree.ReadOnly,0,0,0,0,out _)==0,
                        "rename over original before the last flush");
                }
                Require(lab.Tree.Generation==writer.Generation+(draft=="replacement"?4:1) &&
                    lab.Stops==0 && !File.Exists(output) && Path.GetDirectoryName(writer.PartialPath)==folder,
                    "journal leads the native checkpoint");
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
