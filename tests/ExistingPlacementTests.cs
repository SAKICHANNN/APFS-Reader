using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Move the internal pool (including all bitmap slots) beyond the eight
    // initial objects. The intervening main-device blocks must remain usable.
    public static void ExistingPlacement()
    {
        int start=count;
        CheckFormatterVector();
        var g=ChunkLayout.For(192);
        using var blank=GeneratedBase(g);
        // A new volume may have zero unmount and edit times. An older
        // clock must not give a revision a date before its formatter.
        foreach(int at in new[]{304,352})
        {
            var header=blank.Page(g.Volume);
            WriteUInt64LittleEndian(header.AsSpan(64),0);
            WriteUInt64LittleEndian(header.AsSpan(256),0);
            WriteUInt64LittleEndian(header.AsSpan(at),ExistingStamp+7);
            FixtureChecksum(header);
            using var ahead=blank.Overlay(new Dictionary<int,byte[]>{{g.Volume,header}});
            var future=ExistingVolume.InspectGenerated(ahead);
            Reject<InvalidDataException>(()=>Revision.Create(future,[new(2,"file",[])],ExistingStamp),
                "formatter or modifier newer than proposed save");
            var next=new Revision.Publication(Revision.Create(future,[new(2,"file",[])],ExistingStamp+8));
            Require(next.Verified.View.Find("file")!=null,"time advanced past volume history");
        }

        int map=g.First+2,delta=map-g.PoolMap,end=g.Catalog+delta,manager=g.DataStart+1;
        var moved=new Dictionary<int,byte[]>();
        for(int at=g.PoolMap;at<g.Catalog;at++)
        {
            moved.Add(at+delta,blank.Page(at));
            moved.Add(at,new byte[4096]);
        }
        int index=g.Cib(1,0)+delta,bitmap=g.Bitmap(1,0)+delta;
        var sm=blank.Page(manager);
        WriteUInt64LittleEndian(sm.AsSpan(168),(ulong)map);
        WriteUInt64LittleEndian(sm.AsSpan(176),(ulong)(g.Pool+delta));
        WriteUInt64LittleEndian(sm.AsSpan((int)ReadUInt32LittleEndian(sm.AsSpan(80))),(ulong)index);
        FixtureChecksum(sm);
        moved.Add(manager,sm);
        WriteUInt64LittleEndian(moved[index].AsSpan(8),(ulong)index);
        WriteUInt64LittleEndian(moved[index].AsSpan(64),(ulong)bitmap);
        FixtureChecksum(moved[index]);
        static void Toggle(byte[] bits,int at)=>bits[at/8]^=(byte)(1<<(at%8));
        for(int at=g.PoolMap;at<g.Catalog;at++)
        {
            Toggle(moved[bitmap],at);
            Toggle(moved[bitmap],at+delta);
        }

        void RejectChange(int block,Action<byte[]> change,string reason)
        {
            var altered=moved[block].ToArray();
            change(altered);
            if(block!=bitmap)FixtureChecksum(altered);
            using var bad=blank.Overlay(new Dictionary<int,byte[]>(moved){[block]=altered});
            Reject<InvalidDataException>(()=>ExistingVolume.InspectGenerated(bad),reason);
        }
        foreach(int at in new[]{map,map+15,map+16,end-1})
            RejectChange(bitmap,b=>{Toggle(b,at);Toggle(b,map-1);},"free pool bit and occupied gap");
        RejectChange(index,b=>WriteUInt64LittleEndian(b.AsSpan(64),(ulong)(map-1)),"bitmap outside pool");
        RejectChange(manager,b=>WriteUInt64LittleEndian(b.AsSpan(168),(ulong)(g.PoolMap-1)),"overlapping ring");

        using var image=blank.Overlay(moved);
        var seed=ExistingVolume.InspectGenerated(image);
        Require(seed.FreePages==g.InitialFree && seed.ReservedPages==g.PoolMap,"independent pool placement");
        for(int i=0;i<=end;i++)
            Require(seed.Available(i)==(i>=g.PoolMap && i<g.Catalog || i>=g.First && i<map || i==end),
                "ordinary allocation intervals");
        static byte[] Body(int xid)=>ExistingBody(xid,(40+xid%3)*4096+19);
        var view=seed;
        for(int x=2;x<=20;x++)
        {
            ulong stamp=ExistingStamp+1000*(ulong)x;
            var change=new Revision.Publication(x==2?Revision.Create(view,[new(2,"sample.bin",Body(x))],stamp):
                new Revision(view,16,Body(x),stamp));
            int[] data=change.Pages(PublicationStage.Payload);
            if(x==2)Require(data.Contains(map-1) && data.Contains(end),"payload split around the pool");
            foreach(int at in data.Concat(change.Pages(PublicationStage.Objects)))
                Require((at<map || at>=end) && view.Available(at),"write in free ordinary block");
            using var opened=change.ViewAt(PublicationStage.Clean);
            var box=new Container(opened);
            Require(box.Log.IsEmpty && box.Latest.Xid==(ulong)x && box.Checkpoints.Count==Math.Min(x,3),
                "placement after descriptor wrap");
            foreach(var point in box.Checkpoints)
            {
                var selected=box.Inspect(point);
                var catalog=selected.Read(selected.Volumes.Single());
                Require(selected.CheckSpace(catalog).Consistent,"independent allocation review");
                Require(point.Xid==1?catalog.Find("sample.bin")==null:
                    Contents(catalog,"sample.bin").SequenceEqual(Body((int)point.Xid)),"retained payload");
            }
            view=change.Verified;
        }
        Require(seed.View.Find("sample.bin")==null && blank.RangeCount==0,"initial views unchanged");
        Console.WriteLine($"PASS  {count-start} independent internal pool placement checks");
    }
}
