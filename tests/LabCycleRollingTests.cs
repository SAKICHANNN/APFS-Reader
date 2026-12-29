using Apfs.Core;
using Apfs.Mount;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleRollingTests(string root)
    {
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-apfs-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("FRESH  "+Path.GetFileName(folder));
        CycleCases.Roll(folder);
        Console.WriteLine($"PASS  {count-start} rolling APFS transaction checks");
    }

    static partial class CycleCases
    {
        static ulong TimeAt(int xid)=>1770000000123457700UL+(ulong)(xid-1)*1000000000;
        static LabCycleEntry[] Version(int xid)
        {
            if(xid==1)return [];
            var payload=new byte[4097+xid];
            for(int i=0;i<payload.Length;i++)payload[i]=(byte)((i*41+xid)%251);
            List<LabCycleEntry> rows=[new(2,"Archive",null),new(16,"edited.bin",payload),
                new(16,"unchanged.txt","same payload\n"u8.ToArray()),new(2,"Inbox",null),
                new(xid%2==0?16UL:19UL,$"move-{xid:D2}.txt","moved, not rewritten\n"u8.ToArray())];
            for(int i=3;i<=xid;i++)rows.Add(new(19,$"revision-{i:D2}.txt",Encoding.UTF8.GetBytes($"revision {i}\n")));
            return rows.ToArray();
        }

        static void CheckVersions(byte[] image,int earliest,int latest)
        {
            using var source=new BufferSource(image);
            var container=new Container(source);
            Require(container.Checkpoints.Select(cp=>(int)cp.Xid).SequenceEqual(Enumerable.Range(earliest,latest-earliest+1).Reverse()),
                "exact checkpoint window");
            foreach(var cp in container.Checkpoints)
            {
                int g=(int)cp.Xid;
                var selection=container.Inspect(cp);
                var c=selection.Read(selection.Volumes.Single());
                var review=selection.CheckSpace(c);
                var rows=Version(g);
                var entries=c.Root.Descendants().ToDictionary(e=>e.ObjectId);
                Require(cp.Block==2+2*((g-1)%4) && !c.Partial && c.Historical==(g!=latest) &&
                    c.Volume.Xid==cp.Xid && c.VolumeSpace.Consistent && entries.Count==rows.Length &&
                    review is {Complete:true,Consistent:true} && c.Allocations is {Complete:true,Conflicts:0,Unchecked:0},
                    "retained view and allocation "+g);
                Require(c.Root.Inode!.Created.Word==TimeAt(1) && c.Root.Inode.Modified.Word==TimeAt(Math.Min(2,g)),
                    "root creation and first membership change");
                for(int i=0;i<rows.Length;i++)
                {
                    var entry=entries[(ulong)i+16];
                    var record=rows[i];
                    ulong created=TimeAt(Math.Max(2,i-2));
                    var inode=entry.Inode!;
                    Require(entry.OriginalName==record.Name && entry.Parent!.ObjectId==record.Parent && !entry.Renamed &&
                        entry.IsFolder==(record.Data==null) && inode.Created.Word==created && inode.Accessed.Word==created &&
                        inode.Modified.Word==(i is 0 or 1 or 3?TimeAt(g):created) &&
                        inode.Changed.Word==(i is 0 or 1 or 3 or 4?TimeAt(g):created),
                        $"revision {g}, object {i+16}, parent, name and four times");
                    if(record.Data is {} data)
                        Require(entry.Length==data.Length && c.ComputeHash(entry).Equals(Hash(data),StringComparison.OrdinalIgnoreCase),
                            $"revision {g}, object {i+16}, bytes");
                }
                c.Verify();
            }
        }

        // Read the active pointers from the *previous* image. The two
        // retained views may not even have one live byte changed. Check
        // separately from the planner's address formulas and free queues.
        static HashSet<int> Protected(byte[] previous)
        {
            using var source=new BufferSource(previous);
            var result=new HashSet<int>{85};
            foreach(var cp in new Container(source).Checkpoints.Take(2))
            {
                int descriptor=checked((int)cp.Block);
                result.Add(descriptor);
                result.Add(descriptor-1);
                var mapping=previous.AsSpan((descriptor-1)*B,B);
                for(int k=0;k<4;k++)result.Add(checked((int)U64(mapping,72+k*40)));
                int sm=checked((int)U64(mapping,112));
                var manager=previous.AsSpan(sm*B,B);
                int cib=checked((int)U64(manager,I32(manager,80)));
                result.Add(cib);
                result.Add(checked((int)U64(previous,cib*B+64)));
                result.Add(checked((int)U64(manager,168))+U16(manager,I32(manager,328)));
                int volume=checked((int)cp.ObjectMap)-2;
                int allocated=checked((int)U64(previous,volume*B+88));
                int start=volume-allocated+(cp.Xid==1?0:1);
                for(int i=start;i<=cp.ObjectMap;i++)result.Add(i);
            }
            return result;
        }

        static void Interrupted(LabCycle plan,byte[] current)
        {
            var torn=plan.Snapshot(LabCycleStage.Map);
            int offset=checked((int)(U64(current,112)+(ulong)I32(current,136)+1)*B);
            current.AsSpan(offset,128).CopyTo(torn.AsSpan(offset));
            using(var source=new BufferSource(torn))
            {
                var box=new Container(source);
                var prior=box.OpenBest();
                var c=prior.Read(prior.Volumes.Single());
                Require(box.Latest.Xid==(ulong)plan.Generation-1 && box.Log.Count("checkpoint.invalid")==1 &&
                    prior.CheckSpace(c).Consistent && Contents(c,@"\Archive\edited.bin")
                        .SequenceEqual(Version(plan.Generation-1)[1].Data!),"warning and prior data after torn ring publication");
            }
            var header=plan.Snapshot(LabCycleStage.Checkpoint);
            current.AsSpan(0,64).CopyTo(header);
            using var bad=new BufferSource(header);
            Reject<InvalidDataException>(()=>new Container(bad),"refuse torn primary after ring switch");
        }

        internal static void Roll(string folder)
        {
            var plan=new LabCycle(4,Version(2));
            for(int g=3;g<=18;g++)
            {
                var previous=plan.Snapshot(LabCycleStage.Clean);
                var live=Protected(previous);
                plan=plan.Advance(Version(g));
                int oldest=Math.Max(1,g-2);
                Require(plan.Generation==g && plan.Snapshot(LabCycleStage.Blank).AsSpan().SequenceEqual(previous),
                    "same immutable predecessor");
                foreach(var stage in Enum.GetValues<LabCycleStage>())
                {
                    var image=plan.Snapshot(stage);
                    Require(live.All(n=>image.AsSpan(n*B,B).SequenceEqual(previous.AsSpan(n*B,B))),
                        "no overwrite of either retained checkpoint");
                    CheckVersions(image,stage==LabCycleStage.Blank?Math.Max(1,g-3):oldest,
                        stage<LabCycleStage.Checkpoint?g-1:g);
                    Require(U64(image,16)==(stage==LabCycleStage.Clean?(ulong)g:(ulong)g-1),"primary ordering");
                }
                var current=plan.Snapshot(LabCycleStage.Clean);
                Interrupted(plan,current);
                string? name=g switch {3=>"third",5=>"fifth",14=>"fourteen",17=>"seventeen",18=>"eighteen",_=>null};
                if(name!=null)Store(folder,name+".apfs",current,Version(g));
            }
            var before=plan.Snapshot(LabCycleStage.Clean);
            Reject<InvalidDataException>(()=>plan.Advance(Version(17)),"unsupported removal");
            var change=Version(19);
            change[1]=change[1] with{Data=null};
            Reject<InvalidDataException>(()=>plan.Advance(change),"type change");
            change[1]=change[1] with{Data=new byte[4<<20]};
            Reject<InvalidDataException>(()=>plan.Advance(change),"append space exhausted");
            Require(plan.Snapshot(LabCycleStage.Clean).AsSpan().SequenceEqual(before),"refusal retains prior publication");
            CheckVersions(before,16,18);
        }
    }
}
