using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingSpaceTests()
    {
        const int B=4096;
        int start=count;
        CheckRetainedOwnership();
        foreach(var (blocks,limit) in new (int,int)[]{(1024,1),(4544,1),(4545,3),(9088,3),(9089,3),
            (13632,3),(13633,4),(131072,29),(131073,29),(261121,58),(262143,58),(262144,116),
            (263552,116),(263553,117),(524288,231),(1048575,462),(1048576,512),(4194304,512)})
            Require(ExistingVolume.QueueLimits(blocks)==(1,limit),"main queue size boundary");
        Require(ExistingVolume.QueueLimits(375*32768)==(1,512) &&
            ExistingVolume.QueueLimits(375*32768+1)==(3,512),"internal queue size boundary");
        foreach(bool fold in new[]{false,true})
        {
            var bytes=ExistingFixture(fold);
            var inventory=new ExistingVolume(bytes);
            Require(inventory.ReservedPages==83 && inventory.FreePages==819 && inventory.DeferredPages==21 &&
                inventory.PreviousXid==3 && inventory.ExpiringDescriptors.SequenceEqual(new[]{4,2}),
                "both retained views accounted for");
            for(int i=-1;i<=1024;i++)Require(inventory.Available(i)==(i>=205 && i<1024),"only verified free blocks");

            void Change(int block,int offset,ulong value,int width,string reason)
            {
                var data=bytes.ToArray();
                var p=data.AsSpan(B*block,B);
                if(width==2)WriteUInt16LittleEndian(p[offset..],(ushort)value);
                else if(width==4)WriteUInt32LittleEndian(p[offset..],(uint)value);
                else WriteUInt64LittleEndian(p[offset..],value);
                FixtureChecksum(p);
                Reject<InvalidDataException>(()=>new ExistingVolume(data),reason);
            }
            Change(19,2536+4*2,4,2,"pool free slot cycle");
            Change(19,322,1,2,"pool free tail mismatch");
            Change(19,2536+3*2,1,2,"active slot has a successor");
            Change(19,2520,3,8,"incorrect pool version");
            Change(19,344,1,8,"allocation zone in use");
            Change(19,208,1029,8,"queue identity collision");
            Change(19,200,2,8,"pool queue count mismatch");
            Change(19,224,3,2,"wrong pool queue limit");
            Change(19,264,58,2,"main queue limit from larger image");
            Change(15,264,2,2,"wrong limit in predecessor");
            Change(20,40,7,8,"pending reaper");
            Change(7,104,1029,8,"reaper alias");
            Change(7,112,21,8,"overlapping ephemeral mappings");
            Change(7,124,10,4,"unknown ephemeral subtype");
            Change(21,640,77,8,"pool queue contains current chunk index");
            Change(21,632,3,8,"predecessor pool retirement has wrong generation");
            Change(22,640+112,202,8,"active metadata in deferred queue");
            Change(22,632+112,3,8,"prior main ownership lost");
            Change(22,632+80,2,8,"unrelated deferred run relabeled");
            Change(17,640,81,8,"predecessor alone has conflicting pool claims");
            Change(15,320,2,2,"predecessor alone has an invalid free slot list");
            Change(16,64,0,4,"predecessor reaper invalid");
            Change(77,40,3,8,"stale bitmap record");

            foreach(int block in new[]{63,64,78,82})
            {
                var bad=bytes.ToArray();
                // One deferred bit disappears, one unrelated bit appears.
                // Keep the population count equal in both cases.
                if(block<70)bad[B*block]^=0x41;
                else
                {
                    bad[B*block+10]^=0x08;
                    bad[B*block+31]^=1;
                }
                Reject<InvalidDataException>(()=>new ExistingVolume(bad),"wrong bit with correct population");
            }
            foreach(int block in new[]{78,82})
            {
                var bad=bytes.ToArray();
                bad[B*block+4095]|=128;
                Reject<InvalidDataException>(()=>new ExistingVolume(bad),"unaccounted tail bit");
            }
            var reordered=bytes.ToArray();
            var map=reordered.AsSpan(7*B,B);
            var first=map[40..80].ToArray();
            map[80..120].CopyTo(map[40..80]);
            first.CopyTo(map[80..120]);
            FixtureChecksum(map);
            Require(new ExistingVolume(reordered).FreePages==819,"mapping row order is not a physical address");
        }

        VolumeEntry[] Entries(int i)=>[new(2,"one",new byte[B*i+1]),new(2,"two",[1,2,3])];
        var writer=new VolumeTransaction(4,Entries(2));
        var blank=new ExistingVolume(writer.Snapshot(PublicationStage.Blank));
        Require(blank.PreviousXid==null && blank.DeferredPages==0 && blank.FreePages==933,"first checkpoint");
        for(int i=2;i<=20;i++)
        {
            if(i>2)writer=writer.Advance(Entries(i));
            var frame=new ExistingVolume(writer.Snapshot(PublicationStage.Clean));
            int candidates=Enumerable.Range(0,frame.BlockCount).Count(frame.Available);
            Require(frame.PreviousXid==(ulong)i-1 && frame.FreePages+frame.DeferredPages+
                frame.ReservedPages+frame.Metadata.Length+frame.DataPages==frame.BlockCount,
                "rolling single chunk accounting");
            Require(candidates>0 && (i<4?candidates==frame.FreePages:candidates<frame.FreePages),
                "exclude deferred pages still visible to the predecessor");
        }
        Console.WriteLine($"PASS  {count-start} two-generation space accounting checks");
    }
}
