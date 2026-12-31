using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Optional cross-formatter test. Only a bounded, empty synthetic image
    // from a binary pipe. No input pathname, mount or physical device.
    public static void ExistingFormatted(int mib)
    {
        Require(mib is 4 or 16 && Console.IsInputRedirected && Console.IsOutputRedirected &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline formatter test");
        using var pipe=Console.OpenStandardInput();
        byte[] bytes=new byte[mib<<20];
        pipe.ReadExactly(bytes);
        Require(pipe.ReadByte()==-1,"extra input");
        var seed=new ExistingVolume(bytes);
        Require(seed.Volume.Name=="Independent" && seed.Checkpoint.Xid==1 && seed.DataPages==0 &&
            seed.Volume.FileCount==0 && !seed.View.Root.Descendants().Any(),"expected empty formatter control");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch("formatted-"));
        Require(Path.GetDirectoryName(folder.Folder)==scratch.Folder &&
            !Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"private test directory");
        MountRuntime.Prepare();
        string input=Path.Combine(folder.Folder,"source.apfs");
        WriteSeed(input,bytes);
        WorkspaceCalls.Formatted(folder.Folder,input,CopyHash(input));
        Require(File.ReadAllBytes(input).SequenceEqual(bytes),"input is unchanged");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void Formatted(string root,string input,string original)
        {
            string output=Path.Combine(root,"saved.apfs"),journal=output+".apfswork";
            string replay=Path.Combine(root,"replay.apfs");
            var first=new byte[131089];
            for(int i=0;i<first.Length;i++)first[i]=(byte)((i*73+31)&255);
            var second=first.ToArray();
            "done"u8.CopyTo(second.AsSpan(65534));
            const string draft=@"\draft.bin",final=@"\result.bin";
            string digest,saved;
            using(var owner=new Durable(input,output))
            using(var lab=new Lab(owner.Binding.Source.View,journal,barrier:true,
                identity:owner.Binding.Identity,imageAttributes:true))
            {
                owner.Attach(lab.Tree,lab.File);
                lab.Barrier=owner.Flush;
                var h=lab.New(draft);
                Require(lab.Put(h,first)==0 && lab.Fs.Flush(h.Node,h.Desc,out _)==0 && owner.Xid==2,
                    "first save on a formatted image "+lab.Counters.LastError);
                Require(lab.Put(h,second[65534..65538],65534)==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                    lab.Bytes(h).SequenceEqual(second) && owner.Xid==3,"edit across pages "+lab.Counters.LastError);
                Require(lab.Fs.Rename(h.Node,h.Desc,draft,final,false)==0,"rename current file");
                lab.Close(h);
                Require(lab.Fs.Drain() && lab.Stops==0 && owner.Xid==4,"publish rename "+lab.Counters.LastError);
                digest=lab.Log.Fingerprint!;
                saved=owner.Commit().Sha256;
            }

            void Check(string path,ulong[] versions)
            {
                using var file=new ImageSource(path);
                var box=new Container(file);
                Require(box.Log.IsEmpty && box.Checkpoints.Select(p=>p.Xid).SequenceEqual(versions),"formatter history");
                foreach(var point in box.Checkpoints)
                {
                    var selected=box.Inspect(point);
                    var view=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(view).Consistent,"retained allocation map");
                    if(point.Xid==1)Require(!view.Root.Descendants().Any(),"empty original");
                    else
                    {
                        bool active=path==output && point.Xid<4;
                        Require(view.Root.Descendants().Count()==1 &&
                            Contents(view,active?"draft.bin":"result.bin").SequenceEqual(
                                active && point.Xid==2?first:second),"retained file name and bytes");
                    }
                }
            }

            Check(output,[4,3,2]);
            var result=NativeImages.SaveRevision(input,journal,replay,digest);
            Check(replay,[2,1]);
            Require(result.SourceSha256==original && result.WorkspaceSha256==digest &&
                CopyHash(input)==original && CopyHash(journal)==digest && CopyHash(output)==saved &&
                CopyHash(replay)==result.Sha256,"formatter test receipts");
            Console.WriteLine($"FORMATTED  {Path.GetFileName(root)} {original} {digest} {saved} {result.Sha256}");
        }
    }
}
