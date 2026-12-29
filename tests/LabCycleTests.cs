using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleTests(string root)
    {
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-apfs-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("FRESH  "+Path.GetFileName(folder));
        CycleCases.Run(folder);
        Console.WriteLine($"PASS  {count-start} fresh two-checkpoint checks");
    }

    static partial class CycleCases
    {
        const int B=4096;
        static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        static int U16(ReadOnlySpan<byte> p,int at)=>ReadUInt16LittleEndian(p[at..]);
        static int I32(ReadOnlySpan<byte> p,int at)=>ReadInt32LittleEndian(p[at..]);
        static ulong U64(ReadOnlySpan<byte> p,int at)=>ReadUInt64LittleEndian(p[at..]);
        static LabCycleEntry[] Items(int count)
        {
            List<LabCycleEntry> entries=[new(2,"Archive",null),new(16,"收件箱",null),
                new(2,"empty.txt",[]),new(16,"note.txt","checkpoint two\n"u8.ToArray())];
            for(int i=0;i<count;i++)
            {
                int n=i switch {0=>4095,1=>4096,2=>4097,3=>65539,_=>i%919+1};
                var data=new byte[n];
                for(int j=0;j<n;j++)data[j]=(byte)((j*31+i*17+3)%251);
                entries.Add(new(17,$"file-{i:D4}.bin",data));
            }
            return entries.ToArray();
        }

        static void Inspect(byte[] image,LabCycleEntry[] entries,bool published)
        {
            using var memory=new BufferSource(image);
            var box=new Container(memory);
            Require(box.Latest.Xid==(published?2UL:1UL) && box.Checkpoints.Count==(published?2:1),
                "only complete descriptors are selectable");
            foreach(var cp in box.Checkpoints)
            {
                bool current=cp.Xid==2;
                var view=box.Inspect(cp);
                var c=view.Read(view.Volumes.Single());
                var space=view.CheckSpace(c);
                int end=current?checked((int)cp.ObjectMap+1):91;
                Require(cp.Block==(current?4:2) && c.Volume.Xid==cp.Xid && c.Historical==(published && !current) &&
                    c.NeedsAttention==c.Historical && !c.Partial && c.VolumeSpace.Consistent &&
                    c.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
                    space is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                    space.ReportedFreeBytes==image.Length-end*B && space.CountedFreeBytes==space.ReportedFreeBytes,
                    "checkpoint allocation ownership and reported free bytes "+cp.Xid+" "+space);
                var nodes=c.Root.Descendants().ToDictionary(e=>e.ObjectId);
                Require(nodes.Count==(current?entries.Length:0) &&
                    c.Volume.FileCount==(current?(ulong)entries.Count(e=>e.Data!=null):0) &&
                    c.Volume.DirectoryCount==(current?(ulong)entries.Count(e=>e.Data==null):0),"complete directory listing");
                foreach(var (id,e) in nodes)
                {
                    var item=entries[checked((int)id-16)];
                    Require(e.Parent?.ObjectId==item.Parent && e.OriginalName==item.Name && !e.Renamed &&
                        e.IsFolder==(item.Data==null),"unchanged name and parent "+id);
                    if(item.Data is {} bytes)
                        Require(e.Readable && e.Length==bytes.Length && c.ComputeHash(e).Equals(Hash(bytes),StringComparison.OrdinalIgnoreCase),
                            "independent expected file hash "+id);
                }
                c.Verify();
            }
        }

        static void Audit(byte[] image,LabCycleEntry[] entries)
        {
            ReadOnlySpan<byte> Page(int n)=>image.AsSpan(n*B,B);
            var sm=Page(14);
            int blocks=image.Length/B;
            int end=checked((int)U64(Page(4),160)+1);
            var vol=Page(end-3);
            Require(U64(vol,8)==1026 && U64(vol,152)==85 && U64(vol,88)==(ulong)(end-3-91+1) &&
                U64(vol,232)==4 && U64(vol,224)-U64(vol,232)==U64(vol,88),"APSB allocations and shared snapshot root");
            Require(U64(sm,384)==79 && U64(Page(79),64)==80 && U64(sm,336)==2 && U16(sm,344)==1,
                "new chunk map and IP generation");
            var slots=new HashSet<int>{U16(sm,344)};
            int cursor=U16(sm,320),tail=-1;
            while(cursor!=ushort.MaxValue)
            {
                Require(cursor<16 && slots.Add(cursor),"unique inactive IP slot");
                tail=cursor;
                cursor=U16(sm,352+2*cursor);
            }
            Require(slots.Count==16 && tail==U16(sm,322) && tail==0,"complete IP rotation");

            // Decode queues separately from Core's active stream checks.
            HashSet<int> Deferred(int page,int descriptor)
            {
                var q=Page(page);
                var d=Page(14)[descriptor..];
                Blocks.Verify(q,0x80000002,2,U64(d,8));
                int count=I32(q,36);
                int keys=56+U16(q,42);
                Require(U64(q,16)==2 && I32(q,28)==9 && U16(q,32)==7 && U16(q,34)==0 &&
                    U64(q,4080)==(ulong)count && U64(q,4088)==1 && U16(q,44)==16*count &&
                    U16(q,46)==4056-keys-count*24 && U64(d,16)==2,"queue header and free space");
                var set=new HashSet<int>();
                int last=0;
                for(int i=0;i<count;i++)
                {
                    int k=keys+U16(q,56+i*4),v=4056-U16(q,58+i*4);
                    int address=checked((int)U64(q,k+8));
                    int length=checked((int)U64(q,v));
                    Require(U64(q,k)==2 && address>last && length>1 && address<=blocks-length,
                        "ordered deferred range");
                    for(int j=0;j<length;j++)Require(set.Add(address+j),"deferred once");
                    last=address+length-1;
                }
                Require(U64(d,0)==(ulong)set.Count,"deferred block count, not run count");
                return set;
            }
            var pool=Deferred(15,200);
            var main=Deferred(16,240);
            Require(pool.SetEquals([77,78]) && main.SetEquals([83,84,86,87,88,89,90]),"all retired, no live ranges");
            static bool Bit(ReadOnlySpan<byte> bitmap,int bit)=>(bitmap[bit/8]&(1<<(bit%8)))!=0;
            for(int i=0;i<6;i++)
                Require(Bit(Page(62),i)==(pool.Contains(77+i) || i is 2 or 3),"IP ownership");
            for(int i=0;i<blocks;i++)
            {
                bool used=i<83 || i==85 || i>=91 && i<end || main.Contains(i);
                Require(Bit(Page(80),i)==used && Bit(Page(78),i)==(i<91),"old and new allocation maps");
            }
            int at=91;
            foreach(var item in entries)
            {
                if(item.Data is not {Length:>0} bytes)continue;
                int length=(bytes.Length+B-1)/B;
                var extent=image.AsSpan(at*B,length*B);
                Require(extent[..bytes.Length].SequenceEqual(bytes) && !extent[bytes.Length..].ContainsAnyExcept((byte)0),
                    "physical body and zero slack");
                at+=length;
            }
            Require(U64(Page(4),984)==(ulong)(end-at+7) && U64(Page(0),984)==U64(Page(4),984)+1 &&
                U64(Page(0),16)==2 && U64(Page(2),16)==1,"descriptor and block zero are separate");
            for(int n=at;n<end;n++)
                Require(Apfs.Core.Bytes.Valid(Page(n)) && U64(Page(n),16)==2,"checksummed new metadata");
        }

        static void Store(string folder,string name,byte[] bytes,LabCycleEntry[] entries)
        {
            string path=Path.Combine(folder,name);
            using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            string digest=Hash(bytes);
            var paths=new Dictionary<ulong,string>{{2,""}};
            var files=new List<object>();
            foreach(var row in entries)
            {
                string original=paths[row.Parent]+"/"+row.Name;
                paths.Add((ulong)paths.Count+15,original);
                if(row.Data is {} data)files.Add(new{OriginalPath=original,Size=data.Length,SHA256=Hash(data)});
            }
            using(var receipt=new FileStream(path+".json",FileMode.CreateNew,FileAccess.Write,FileShare.None))
                JsonSerializer.Serialize(receipt,new{Image=name,SHA256=digest,Files=files});
            Console.WriteLine(name+"  "+digest);
        }

        internal static void Run(string folder)
        {
            var entries=Items(4);
            var plan=new LabCycle(4,entries);
            foreach(var stage in Enum.GetValues<LabCycleStage>())
                Inspect(plan.Snapshot(stage),entries,stage>=LabCycleStage.Checkpoint);
            var blank=plan.Snapshot(LabCycleStage.Blank);
            var ring=plan.Snapshot(LabCycleStage.Checkpoint);
            var clean=plan.Snapshot(LabCycleStage.Clean);
            Audit(clean,entries);
            Require(blank.AsSpan(0,B).SequenceEqual(ring.AsSpan(0,B)) && ring.AsSpan(B).SequenceEqual(clean.AsSpan(B)),
                "block zero published last");
            foreach(int i in Enumerable.Range(1,90).Except([3,4,13,14,15,16,62,79,80]))
                Require(clean.AsSpan(i*B,B).SequenceEqual(blank.AsSpan(i*B,B)),"preserve old checkpoint bytes");

            // Interrupt after each individual new page, even between pool
            // updates. No data or queue page alone can select the new view.
            var prefix=blank.ToArray();
            int end=checked((int)U64(clean,4*B+160)+1);
            foreach(int page in Enumerable.Range(91,end-91).Concat([79,80,62,13,14,15,16,3]))
            {
                clean.AsSpan(page*B,B).CopyTo(prefix.AsSpan(page*B));
                Inspect(prefix,entries,false);
            }
            Require(prefix.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Map)),"ordered prefix before NX");

            // Failures inside a page are distinct from interruptions between
            // complete pages. A torn primary is not recoverable by this reader.
            var torn=plan.Snapshot(LabCycleStage.Map);
            ring.AsSpan(4*B,128).CopyTo(torn.AsSpan(4*B));
            using(var source=new BufferSource(torn))
            {
                var box=new Container(source);
                var older=box.OpenBest();
                Require(box.Latest.Xid==1 && box.Log.Count("checkpoint.invalid")==1 &&
                    older.Read(older.Volumes.Single()).Root.Children.Count==0,"partial descriptor ignored with warning");
            }
            var badPrimary=ring.ToArray();
            clean.AsSpan(0,64).CopyTo(badPrimary);
            using(var source=new BufferSource(badPrimary))
                Reject<InvalidDataException>(()=>new Container(source),"torn primary fails closed");
            var original=entries[3].Data!;
            original[0]^=0xff;
            Require(plan.Snapshot(LabCycleStage.Clean).AsSpan().SequenceEqual(clean),"frozen input");
            original[0]^=0xff;
            Require(new LabCycle(4,entries).Snapshot(LabCycleStage.Clean).AsSpan().SequenceEqual(clean),
                "reproducible transaction");

            Reject<InvalidDataException>(()=>new LabCycle(64,entries),"unknown geometry");
            Reject<InvalidDataException>(()=>new LabCycle(4,[]),"empty transaction");
            Reject<InvalidDataException>(()=>new LabCycle(4,[new(2,"same",[]),new(2,"SAME",[])]),"alias");
            Reject<InvalidDataException>(()=>new LabCycle(4,[new(2,"Cafe\u0301",[])]),"normalization");
            Reject<InvalidDataException>(()=>new LabCycle(4,[new(2,"a",[]),new(16,"child",[])]),"file parent");
            Reject<InvalidDataException>(()=>new LabCycle(4,[new(2,"full",new byte[(1024-91-16)*B])]),"metadata reserve");
            LabCycleEntry[] noData=[new(2,"dir",null),new(16,"empty",[])];
            var empty=new LabCycle(4,noData).Snapshot(LabCycleStage.Clean);
            Inspect(empty,noData,true);
            Audit(empty,noData);
            var many=Items(640);
            var largePlan=new LabCycle(16,many);
            Inspect(largePlan.Snapshot(LabCycleStage.Map),many,false);
            Inspect(largePlan.Snapshot(LabCycleStage.Checkpoint),many,true);
            var large=largePlan.Snapshot(LabCycleStage.Clean);
            Inspect(large,many,true);
            Audit(large,many);
            Store(folder,"blank.apfs",blank,[]);
            Store(folder,"ring.apfs",ring,entries);
            Store(folder,"cycle.apfs",clean,entries);
            Store(folder,"trees.apfs",large,many);
        }
    }
}
