using System.Buffers.Binary;
using Apfs.Device;
using Guard=Apfs.Reader.WorkspaceFileGuard;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceDestinationTests()
    {
        // Only fabricated x64 response buffers and callbacks. No paths, handles or live inventory.
        int before=count,writes=0;
        const uint Ntfs=0x90064,Descriptor=0x2d1400,Number=0x2d1080,Partition=0x70048,Extents=0x560000;
        const long Serial=0x123456789abcdef,Start=1<<20,Length=8<<20;
        var partId=Guid.NewGuid();
        var selected=new Target(3,1,"synthetic","USB",512,32<<20,Start,Length,Guid.NewGuid(),Guid.NewGuid())
            {HardwareToken=Discovery.Token("fixture","synthetic")};
        Target[] inventory=[selected];
        var source=new Guard.SourceExclusion(selected,()=>inventory);
        static void Int(byte[] b,int at,int v)=>BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at),v);
        static void Long(byte[] b,int at,long v)=>BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(at),v);
        Dictionary<uint,byte[]> Fixtures()
        {
            byte[] ntfs=new byte[96],desc=new byte[40],num=new byte[12],part=new byte[144],ext=new byte[56];
            Long(ntfs,0,Serial);Long(ntfs,8,Length/512-1);Int(ntfs,40,512);
            Int(desc,0,40);Int(desc,4,40);Int(desc,28,17);
            Int(num,0,7);Int(num,4,4);Int(num,8,2);
            Int(part,0,1);Long(part,8,Start);Long(part,16,Length);Int(part,24,2);
            new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").TryWriteBytes(part.AsSpan(32));
            partId.TryWriteBytes(part.AsSpan(48));
            Int(ext,0,2);Int(ext,8,4);Long(ext,16,Start);Long(ext,24,Length/2);
            Int(ext,32,4);Long(ext,40,Start+Length/2);Long(ext,48,Length/2);
            return new(){{Ntfs,ntfs},{Descriptor,desc},{Number,num},{Partition,part},{Extents,ext}};
        }
        var replies=Fixtures();
        byte[] Query(uint code,byte[]? input,int max)
        {
            if(code==Descriptor?input is not {Length:12} || input.Any(b=>b!=0):input!=null)
                throw new Exception("unexpected property query");
            return replies[code].Length<=max?replies[code]:throw new IOException("partial response");
        }
        Guard.Mapping Read()=>Guard.ReadMapping(Serial,Query);
        int Write()=>++writes;
        void Deny(Action<Dictionary<uint,byte[]>> change,string why)
        {
            replies=Fixtures();
            change(replies);
            Reject<IOException>(()=>Guard.AtWriteBoundary(new Guard.DestinationProof(source,Read),Write),why);
        }
        foreach(var key in replies.Keys)
            Deny(f=>f[key]=f[key][..^1],"truncated reply "+key);
        foreach(int bus in new[]{0,1,7,8,9,14,15,16,20,255})
            Deny(f=>Int(f[Descriptor],28,bus),"opaque or virtual storage "+bus);
        Deny(f=>Int(f[Descriptor],4,96),"incomplete storage descriptor");
        Deny(f=>f[Descriptor][10]=1,"removable media");
        Deny(f=>Long(f[Ntfs],0,Serial+1),"volume serial mismatch");
        Deny(f=>Long(f[Ntfs],8,long.MaxValue),"filesystem exceeds partition");
        Deny(f=>Int(f[Ntfs],40,0),"unknown sector size");
        Deny(f=>Int(f[Number],0,0),"not a disk");
        Deny(f=>Int(f[Number],4,-1),"unknown disk number");
        Deny(f=>Int(f[Number],8,1),"partition number disagrees");
        Deny(f=>Int(f[Partition],0,0),"not GPT");
        Deny(f=>f[Partition][32]^=1,"not basic data");
        Deny(f=>Guid.Empty.TryWriteBytes(f[Partition].AsSpan(48)),"missing partition GUID");
        Deny(f=>selected.PartitionId.TryWriteBytes(f[Partition].AsSpan(48)),"duplicate partition GUID");
        Deny(f=>Long(f[Partition],16,long.MaxValue-511),"partition end overflow");
        foreach(int n in new[]{-1,0,1,3,341,int.MaxValue})
            Deny(f=>Int(f[Extents],0,n),"invalid extent count "+n);
        Deny(f=>Int(f[Extents],8,-1),"unknown first extent");
        Deny(f=>Int(f[Extents],32,5),"cross-disk second extent");
        Deny(f=>Int(f[Extents],32,3),"source in subsequent extent");
        Deny(f=>Long(f[Extents],40,Start),"overlap");
        Deny(f=>Long(f[Extents],40,Start+Length/2+512),"gap");
        foreach(long n in new[]{-512L,0,1,Length/2-512,Length/2+512,long.MaxValue-511})
            Deny(f=>Long(f[Extents],48,n),"invalid extent length "+n);
        Deny(f=>{Int(f[Number],4,3);Int(f[Extents],8,3);Int(f[Extents],32,3);},"same disk, different partition");
        replies=Fixtures();
        var proof=new Guard.DestinationProof(source,Read);
        foreach(var invalid in new[]{selected with{Bus="镜像磁盘"},selected with{Bus="虚拟磁盘"},
            selected with{Bus="本地磁盘"},selected with{HardwareToken=null}})
            Reject<IOException>(()=>Guard.AtWriteBoundary(new Guard.DestinationProof(
                new(invalid,()=>[invalid]),Read),Write),"unconfirmed source");
        foreach(Target[] bad in new Target[][]{[],[selected,selected],[selected,selected with{DiskNumber=5}],
            [selected,selected with{DiskNumber=5,DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid()}],
            [selected,selected with{DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid()}],
            [selected with{PartitionId=Guid.NewGuid()}],[selected with{HardwareToken=Discovery.Token("fixture","other")}]})
        {
            inventory=bad;
            Reject<IOException>(()=>Guard.AtWriteBoundary(proof,Write),"source changed after pin");
        }
        inventory=[selected];
        Reject<ArgumentNullException>(()=>Guard.OpenAwayFrom("",true,null!),"log requires source proof");
        Reject<ArgumentNullException>(()=>Guard.OpenAwayFrom("",false,null!),"existing log requires source proof");
        Reject<ArgumentNullException>(()=>Guard.StageImageAwayFrom("",4096,null!),"image requires source proof");
        Reject<ArgumentNullException>(()=>Guard.StageRecoveryAwayFrom("",12288,null!),"recovery requires source proof");
        Reject<IOException>(()=>Guard.AtWriteBoundary(new Guard.DestinationProof(source,
            ()=>Guard.ReadMapping(Serial,(_,_,_)=>throw new IOException("no evidence"))),Write),"query failed");
        Require(writes==0,"no write callback on refused evidence");
        Require(Guard.AtWriteBoundary(proof,Write)==1,"verified independent destination");
        Int(replies[Descriptor],28,11);
        Reject<IOException>(()=>Guard.AtWriteBoundary(proof,Write),"bus changed before rename");
        replies=Fixtures();
        Guid.NewGuid().TryWriteBytes(replies[Partition].AsSpan(48));
        Reject<IOException>(()=>Guard.AtWriteBoundary(proof,Write),"partition replaced before rename");
        replies=Fixtures();
        Int(replies[Number],4,6);Int(replies[Extents],8,6);Int(replies[Extents],32,6);
        Reject<IOException>(()=>Guard.AtWriteBoundary(proof,Write),"destination moved to third disk");
        Require(writes==1,"no rename on changed mapping");
        replies=Fixtures();
        replies[Extents]=replies[Extents][..32];Int(replies[Extents],0,1);Long(replies[Extents],24,Length);
        Require(Guard.AtWriteBoundary(new Guard.DestinationProof(source,Read),Write)==2,"single physical extent");
        Console.WriteLine($"PASS  {count-before} synthetic workspace destination checks");
    }
}
