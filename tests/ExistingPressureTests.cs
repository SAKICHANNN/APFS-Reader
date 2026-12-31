using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingPressureTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string folder=ExistingScratch("pressure-");
        var built=new VolumeTransaction(4,[new(2,"empty",[])]);
        WorkspaceCalls.Pressure(Path.Combine(folder,"new"),built.Snapshot(PublicationStage.Clean));
        WorkspaceCalls.Pressure(Path.Combine(folder,"first"),ExistingFixture(false));
        WorkspaceCalls.Pressure(Path.Combine(folder,"second"),ExistingFixture(true));
        Console.WriteLine($"PASS  {count-start} existing-volume pressure checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void Pressure(string prefix,byte[] original)
        {
            string input=prefix+"-input.apfs",output=prefix+"-output.apfs";
            WriteSeed(input,original);
            using(var session=new Durable(input,output))
            using(var lab=new Lab(session.Binding.Source.View,prefix+".apfswork",barrier:true,
                identity:session.Binding.Identity,imageAttributes:true))
            {
                session.Attach(lab.Tree,lab.File);
                lab.Barrier=session.Flush;
                var h=lab.Open(@"\empty");
                int Room()=>checked((int)lab.Tree.AdmissionSpace!.Value.RemainingBytes);
                var rooms=new List<int>{Room()};
                ulong xid=session.Xid;
                void Flush()
                {
                    int status=lab.Fs.Flush(h.Node,h.Desc,out _);
                    Require(status==0 && session.Xid==++xid && lab.Stops==0,"flush "+Path.GetFileName(prefix)+
                        " after "+string.Join(",",rooms)+" status "+status.ToString("X8")+" "+lab.Counters.LastError);
                    rooms.Add(Room());
                }

                var payload=ExistingBody(72,Room());
                long before=lab.File.Length;
                Require(payload.Length>2<<20 && lab.Put(h,[1],(ulong)payload.Length)==STATUS_DISK_FULL &&
                    lab.File.Length==before && lab.Tree.Generation==0,"refuse one byte beyond allowance");
                Require(lab.Put(h,payload)==0 && Room()==0,"exactly fill the allowance");
                Flush();
                Require(lab.Bytes(h).SequenceEqual(payload),"all acknowledged data returned");
                before=lab.File.Length;
                int status=lab.Put(h,[99],4096);
                if(status==STATUS_DISK_FULL)
                    Require(lab.File.Length==before && lab.Bytes(h).SequenceEqual(payload),"clean small edit refusal");
                else
                {
                    Require(status==0,"retryable overwrite");
                    Flush();
                }
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,0,false,out _)==0,"truncate after fill");
                Flush();
                Require(Room()<payload.Length/4,"retained data is not immediately free");
                for(int i=0;i<3;i++)
                {
                    ulong stamp=(ulong)DateTime.UtcNow.AddSeconds(i+1).ToFileTimeUtc();
                    Require(lab.Fs.SetBasicInfo(h.Node,h.Desc,uint.MaxValue,0,0,stamp,stamp,out _)==0,
                        "metadata-only version while history retires");
                    Flush();
                }
                Require(Room()>payload.Length*9/10 && lab.Put(h,[1,2,3])==0,"space returns after retirement");
                lab.Close(h);
                Require(lab.Fs.Drain() && session.Xid==xid+1,"drain last edit");
                _=session.Commit();
                Console.WriteLine($"PRESSURE  {Path.GetFileName(prefix)} {string.Join(",",rooms)}");
            }
            using var file=new ImageSource(output);
            var model=ExistingVolume.BorrowFlat(file,default);
            Require(Contents(model.View,"empty") is [1,2,3] && File.ReadAllBytes(input).SequenceEqual(original),
                "verified result and unchanged original after pressure");
        }
    }
}
