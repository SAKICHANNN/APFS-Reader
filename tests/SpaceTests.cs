using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    // DemoTimeline has two readable checkpoints. The newer one maps a space
    // manager at block 9, the older one legitimately has none. Only edit RAM.
    internal static void SpaceManagerIdentityTests(byte[] timeline)
    {
        const string code="space.manager.invalid";
        const int manager=9*Bs;
        using var original=new BufferSource(timeline);
        var normal=new Container(original).OpenBest();
        var baseline=normal.Read(normal.Volumes.Single());
        var text=Contents(baseline,"欢迎使用.txt");
        Require(normal.Checkpoint.Xid==20 && !normal.Space.ManagerInvalid && normal.Space.FreeBytes>0 && normal.Space.Plan.Supported &&
            !normal.Log.Partial && !baseline.Partial && baseline.Stats.ReadableFiles==11 && text.Length>0,
            "timeline has a readable current checkpoint and usable space record");
        byte[] Edit(int block,int pos,long value,bool narrow=false,bool seal=true)
        {
            var copy=timeline.ToArray();
            var page=copy.AsSpan(block*Bs,Bs);
            if(narrow)WriteUInt32LittleEndian(page[pos..],(uint)value);
            else WriteInt64LittleEndian(page[pos..],value);
            if(seal)FixtureChecksum(page);
            return copy;
        }
        foreach(var (reason,data) in new[]{
            ("checksum",Edit(9,72,1,seal:false)),("object ID",Edit(9,8,3121)),
            ("type",Edit(9,24,0x40000005,true)),("subtype",Edit(9,28,1,true)),
            ("older transaction",Edit(9,16,19)),("newer transaction",Edit(9,16,21)),("zero transaction",Edit(9,16,0))})
        {
            using var src=new BufferSource(data);
            var owner=new Container(src);
            var view=owner.OpenBest();
            Require(view.Log.Partial && view.Log.Count(code)==1,"space manager identity is not an optional counter: "+reason);
            Require(view.Space.ManagerInvalid && view.Log.Notices.Single(n=>n.Code==code).Detail==view.Space.Detail &&
                view.Space.Detail.Contains("空间管理对象") && view.Space.Detail.Contains("未知"),
                "structured warning explains unknown free space");
            Require(view.Checkpoint==owner.Latest && view.Checkpoint.Xid==20 && !view.Historical &&
                view.Log.Count("checkpoint.fallback")==0 && !owner.Log.Partial,"no silent fallback or container-wide warning");
            var cat=view.Read(view.Volumes.Single());
            Require(cat.Space==view.Space && cat.Space is {FreeBytes:null,Pool:null,Plan.Supported:false,Plan.CanTryWithinBudget:false} &&
                cat.ExplorerFreeBytes==null && cat.SpaceReview==null && cat.Partial && cat.NeedsAttention &&
                cat.Log.Count(code)==1 && !cat.Faulted && cat.Stats.ReadableFiles==11 &&
                Contents(cat,"欢迎使用.txt").SequenceEqual(text),"partial current catalog retains readable files: "+reason);
            Reject<NotSupportedException>(()=>view.CheckSpace(cat),"cannot check an invalid manager");
            Reject<NotSupportedException>(()=>view.CheckSpaceWithinBudget(cat),"cannot bypass an invalid manager");
            Require(cat.SpaceReview==null && !cat.Faulted,"no allocation result fabricated");
            var previous=owner.Inspect(owner.Checkpoints.Single(x=>x.Xid==16));
            Require(previous.Historical && !previous.Space.ManagerInvalid && previous.Space.FreeBytes==null && !previous.Log.Partial &&
                previous.Log.Count(code)==0 && previous.Read(previous.Volumes.Single()).Stats.ReadableFiles==5,
                "a different checkpoint without a manager stays independent");
        }
        foreach(var data in new[]{Edit(2,152,0),Edit(1,40,0x80000008,true),Edit(9,32,8192,true),
            Edit(9,48,999),Edit(9,56,2),Edit(9,72,1024),Edit(9,96,1)})
        {
            using var src=new BufferSource(data);
            int reads=0;
            src.ReadTrace=(offset,_)=>{if(offset==manager)reads++;};
            var view=new Container(src).OpenBest();
            bool mapped=ReadUInt64LittleEndian(data.AsSpan(2*Bs+152))!=0 &&
                ReadUInt32LittleEndian(data.AsSpan(Bs+40))==0x80000005;
            Require(reads==(mapped?1:0) && !view.Space.ManagerInvalid && view.Space.FreeBytes==null && !view.Log.Partial &&
                view.Log.Count(code)==0 && !view.Read(view.Volumes.Single()).Partial,
                "unavailable mapping, optional layout or counters are not identity failures");
        }
        using(var src=new BufferSource(Edit(9,80,0,true)))
        {
            var view=new Container(src).OpenBest();
            Require(!view.Space.ManagerInvalid && !view.Space.Plan.Supported && view.Space.FreeBytes==normal.Space.FreeBytes &&
                !view.Log.Partial,"unsupported allocation table preserves trusted counters");
        }
        using(var src=new BufferSource(timeline))
        {
            var owner=new Container(src);
            var failure=new IOException("模拟设备读取失败");
            src.ReadTrace=(offset,_)=>{if(offset==manager)throw failure;};
            try{owner.OpenBest();throw new Exception("space manager I/O was ignored");}
            catch(IOException ex){Require(ReferenceEquals(ex,failure),"original device error propagated");}
            using var stop=new CancellationTokenSource();
            src.ReadTrace=(offset,_)=>{if(offset==manager)stop.Cancel();};
            Reject<OperationCanceledException>(()=>owner.OpenBest(stop.Token),"manager read cancellation");
            src.ReadTrace=null;
            Require(!owner.OpenBest().Log.Partial,"failed read and cancellation do not leak a warning");
        }
        Console.WriteLine("PASS  space manager identity, restricted current catalog, optional layout, I/O and cancellation");
    }

    static void SpaceCases(string directory)
    {
        var samples=new (string Name,int? Free,int Allocated)[]
        {
            ("case_sensitive",819,98),("case_insensitive",819,98),("case_sensitive_beta",891,15),
            ("case_insensitive_beta",891,15),("corrupt",844,8),("encrypted",803,98),
            ("jhfs_converted",null,99),("jhfs_encrypted",null,101),("large",129990,131080),("snapshot",1472,5813)
        };
        foreach(var (sample,free,used) in samples)
        {
            using var src=new ImageSource(Path.Combine(directory,sample+".img"));
            var owner=new Container(src);
            var checkpoint=owner.OpenBest();
            var v=checkpoint.Volumes.Single();
            var usage=v.Space(owner.BlockSize,owner.Capacity);
            Require(checkpoint.Space.Plan.Supported==free.HasValue,$"allocation plan {sample} {checkpoint.Space.Plan.Unavailable}");
            if(free.HasValue)
            {
                var pool=checkpoint.Space.Pool!;
                Require(pool.Overlaps(pool.Start,pool.Start+1) && pool.Overlaps(pool.MapStart,pool.MapEnd) &&
                    !pool.Overlaps(0,1) && !pool.Overlaps(pool.End,pool.End+1),"reserved pool "+sample);
                if(v.Unsupported==null)
                {
                    var checkedSpace=checkpoint.CheckSpace(checkpoint.Read(v));
                    Console.WriteLine($"SPACE {sample} {checkedSpace}");
                    Require(checkedSpace.Consistent && checkedSpace.CountedFreeBytes==free*4096L &&
                        checkedSpace.MetadataBytes<=pool.Plan.MaximumBytes && checkedSpace.Chunks==pool.Plan.Chunks,
                        "counted allocation "+sample);
                }
            }
            Require(checkpoint.Space.FreeBytes==free*4096L && checkpoint.Space.Checkpoint==checkpoint.Checkpoint.Xid &&
                usage is {Consistent:true,QuotaBytes:null,ReservedBytes:null} && usage.AllocatedBytes==used*4096L &&
                v.Role==0 && v.GroupId==Guid.Empty,"container and volume counters "+sample);
            if(sample=="snapshot")
            {
                var saved=checkpoint.Read(checkpoint.GetSnapshots(v).First());
                Require(saved.ExplorerFreeBytes==null && saved.Space==checkpoint.Space,"snapshot free space scope");
            }
        }
        byte[] fixture=File.ReadAllBytes(Path.Combine(directory,"case_sensitive.img"));
        SpaceFailures(fixture);
        SpaceConflicts(fixture);
        SpaceScale(fixture);
        // Facts for the fixed, externally generated 4 MiB image. Edit only
        // private RAM copies; ordinary data must remain usable in all cases.
        Catalog Changed(int block,int position,long value,bool reseal=true,int length=8)
        {
            var test=(byte[])fixture.Clone();
            var page=test.AsSpan(4096*block,4096);
            if(length==2)WriteUInt16LittleEndian(page[position..],(ushort)value);
            else if(length==4)WriteUInt32LittleEndian(page[position..],(uint)value);
            else WriteInt64LittleEndian(page[position..],value);
            if(reseal)FixtureChecksum(page);
            using var src=new BufferSource(test);
            return Open(src);
        }
        foreach(long block in new long[]{64,77,78})
        {
            var badAttribute=Changed(195,4028,block);
            var holder=badAttribute.Root.Descendants().First(e=>e.ObjectId==30);
            var attr=holder.Attributes.Single(a=>a.Problem=="文件区段指向空间管理保留区。");
            Require(!attr.Readable && holder.Readable && badAttribute.NeedsAttention,"space manager overlap limited to attribute");
            Reject<IOException>(()=>badAttribute.Read(holder,0,new byte[1],attr),"blocked attribute cannot be read");
            var protectedPool=Changed(196,3308,block);
            Require(protectedPool.NeedsAttention && protectedPool.Root.Descendants()
                .Any(entry=>!entry.Readable && entry.Problem=="文件区段指向空间管理保留区。"),
                "file pointing at allocation metadata excluded "+block);
            var entry=protectedPool.Root.Descendants().First(e=>e.ObjectId==17);
            Reject<IOException>(()=>protectedPool.Read(entry,0,new byte[1]),"reserved pool file cannot be read");
        }
        foreach(var altered in new[]{Changed(19,72,820,false),Changed(19,8,1025),Changed(19,16,3),
            Changed(19,24,0x40000005,true,4),Changed(19,28,1,true,4)})
            Require(altered.Space is {ManagerInvalid:true,FreeBytes:null,Plan.Supported:false} &&
                altered.ExplorerFreeBytes==null && altered.Stats.ReadableFiles==20 && altered.Log.Partial &&
                altered.Log.Count("space.manager.invalid")==1,"damaged manager requires a restricted view");
        foreach(var altered in new[]{Changed(19,72,1024),Changed(19,32,8192,true,4),
            Changed(19,48,999),Changed(19,56,2),Changed(19,96,1)})
            Require(altered.Space is {ManagerInvalid:false,FreeBytes:null} && altered.ExplorerFreeBytes==null && altered.Stats.ReadableFiles==20 &&
                !altered.Log.Partial,"bad optional space metadata isolated");
        var quota=Changed(202,80,512);
        Require(quota.VolumeSpace.QuotaBytes==2097152 && quota.ExplorerFreeBytes==null,"quota is distinct from shared free space");
        Require(Changed(202,72,10).VolumeSpace.ReservedBytes==40960,"reserved blocks");
        Require(Changed(202,88,long.MaxValue) is {VolumeSpace.Consistent:false,ExplorerFreeBytes:null},"oversized allocation");
        Require(Changed(202,88,900).ExplorerFreeBytes==null,"inconsistent free and allocated");
        Require(Changed(202,964,64,true,2).Volume.RoleName=="数据" &&
            Changed(202,964,384,true,2).Volume.RoleName=="备份","volume role");
        Console.WriteLine("PASS  shared space, volume allocation, quota, reservation, role and corrupt counter handling");
    }
}
