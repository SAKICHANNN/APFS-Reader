using Apfs.Core;
using Apfs.Mount;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleIdentityTests(string root)
    {
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-apfs-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("FRESH  "+Path.GetFileName(folder));
        CycleCases.Identities(folder);
        Console.WriteLine($"PASS  {count-start} stable file ID checks");
    }

    static partial class CycleCases
    {
        const ulong Mask=(1UL<<60)-1;
        static LabCycleRevision Item(ulong id,ulong parent,string name,byte[]? bytes,int generation=2)
        {
            ulong created=TimeAt(1)+id;
            ulong modified=TimeAt(generation)+id;
            return new(id,parent,name,bytes,created,modified,modified+17,created+29);
        }

        // Read the on-disk leaf order through the actual index pointers.
        // No use of FreshCatalog, ImageTree.Decode or the writer's ID maps.
        static List<(byte[] Key,byte[] Value)> Leaves(byte[] image,ulong root,int kind,ulong xid,
            Dictionary<ulong,ulong>? map=null)
        {
            var result=new List<(byte[],byte[])>();
            var seen=new HashSet<ulong>();
            void Walk(ulong oid,bool top,int depth)
            {
                Require(depth<12 && seen.Add(oid),"unique tree child");
                int page=checked((int)(map==null?oid:map[oid]));
                var b=image.AsSpan(page*B,B);
                Require(Apfs.Core.Bytes.Valid(b) && U64(b,8)==oid && U64(b,16)==xid && I32(b,28)==kind &&
                    ((U16(b,32)&1)!=0)==top,"tree page identity");
                bool leaf=U16(b,34)==0;
                int table=56+U16(b,40),keys=table+U16(b,42),end=B-(top?40:0);
                for(int i=0;i<I32(b,36);i++)
                {
                    int p=table+i*(kind==11?4:8);
                    int k=keys+U16(b,p),v=end-U16(b,p+(kind==11?2:4));
                    var key=b.Slice(k,kind==11?16:U16(b,p+2)).ToArray();
                    if(leaf)result.Add((key,b.Slice(v,kind==11?16:U16(b,p+6)).ToArray()));
                    else
                    {
                        int next=result.Count;
                        Walk(U64(b,v),false,depth+1);
                        Require(result[next].Item1.AsSpan().SequenceEqual(key),"physical separator order");
                    }
                }
            }
            Walk(root,true,0);
            Require(map==null || seen.SetEquals(map.Keys),"all virtual IDs reached once");
            return result;
        }

        static void Raw(byte[] bytes,VolumeHeader volume,LabCycleRevision[] expected,ulong next)
        {
            var v=bytes.AsSpan(checked((int)volume.Block)*B,B);
            Require(U64(v,176)==next && U64(v,184)==(ulong)expected.Count(r=>r.Data!=null) &&
                U64(v,192)==(ulong)expected.Count(r=>r.Data==null) &&
                U64(v,224)-U64(v,232)==U64(v,88),"on-disk high water and totals");
            var omap=bytes.AsSpan(checked((int)volume.ObjectMap)*B,B);
            var mappings=Leaves(bytes,U64(omap,48),11,volume.Xid);
            Require(mappings.All(r=>U64(r.Key,8)==volume.Xid),"one generation per OMAP");
            var map=mappings.ToDictionary(r=>U64(r.Key,0),r=>U64(r.Value,8));
            var catalog=Leaves(bytes,volume.RootId,14,volume.Xid,map);
            var refs=Leaves(bytes,U64(v,144),15,volume.Xid);
            var rows=expected.ToDictionary(r=>r.Id);
            var inodes=new HashSet<ulong>();
            var names=new HashSet<ulong>();
            var streams=new HashSet<ulong>();
            var extents=new Dictionary<ulong,(ulong Address,ulong Count)>();
            (ulong Id,int Kind,int Hash) prior=default;
            foreach(var (key,value) in catalog)
            {
                ulong tag=U64(key,0),id=tag&Mask;
                int type=(int)(tag>>60);
                int hash=type==9?(int)((uint)I32(key,8)>>10):0;
                Require(prior.CompareTo((id,type,hash))<0,"ascending ID, record type, then drec hash");
                prior=(id,type,hash);
                switch(type)
                {
                    case 3:
                        Require(inodes.Add(id) && U64(value,8)==id,"inode and private ID");
                        if(id>=16)
                        {
                            var row=rows[id];
                            int links=row.Data==null?expected.Count(r=>r.Parent==id):1;
                            Require(U64(value,0)==row.Parent && I32(value,56)==links,"inode parent and reference count");
                        }
                        break;
                    case 9:
                        ulong child=U64(value,0);
                        Require(names.Add(child),"unique drec target");
                        if(child>=16)
                        {
                            var row=rows[child];
                            Require(row.Parent==id && key[^1]==0 && Encoding.UTF8.GetString(key,12,key.Length-13)==row.Name &&
                                U16(value,16)==(row.Data==null?4:8),"drec parent, name and target type");
                        }
                        break;
                    case 6:
                        Require(streams.Add(id) && I32(value,0)==1,"one data stream reference");
                        break;
                    case 8:
                        Require(U64(key,8)==0 && U64(value,0)%B==0 && U64(value,16)==0,"plain extent");
                        extents.Add(id,(U64(value,8),U64(value,0)/B));
                        break;
                    default:throw new Exception("unexpected record type");
                }
            }
            var nonempty=rows.Values.Where(r=>r.Data is {Length:>0}).OrderBy(r=>r.Id).ToArray();
            Require(inodes.SetEquals(rows.Keys.Concat([2UL,3UL])) && names.SetEquals(inodes) &&
                streams.SetEquals(nonempty.Select(x=>x.Id)) && streams.SetEquals(extents.Keys) &&
                refs.Count==nonempty.Length,"exact set of visible, special and stream identifiers");
            ulong end=0;
            for(int i=0;i<refs.Count;i++)
            {
                var (key,value)=refs[i];
                var item=nonempty[i];
                var body=item.Data!;
                var (address,pages)=extents[item.Id];
                Require(address>=end && pages==(ulong)((body.Length+B-1)/B) && U64(key,0)==((2UL<<60)|address) &&
                    U64(value,0)==((1UL<<60)|pages) && U64(value,8)==item.Id && I32(value,16)==1 &&
                    bytes.AsSpan(checked((int)address)*B,body.Length).SequenceEqual(body),"extent order, owner and body");
                end=address+pages;
            }
        }

        static void Observe(byte[] image,LabCycleRevision[][] revisions,int last)
        {
            using var source=new BufferSource(image);
            var box=new Container(source);
            Require(box.Latest.Xid==(ulong)last && box.Checkpoints.Count==Math.Min(last,3),"retained checkpoints");
            foreach(var cp in box.Checkpoints)
            {
                var view=box.Inspect(cp);
                var catalog=view.Read(view.Volumes.Single());
                var rows=revisions[cp.Xid-1];
                var visible=catalog.Root.Descendants().ToDictionary(n=>n.ObjectId);
                Require(!catalog.Partial && catalog.Historical==(cp.Xid!=(ulong)last) &&
                    view.CheckSpace(catalog).Consistent && catalog.VolumeSpace.Consistent &&
                    visible.Count==rows.Length && catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0},
                    "retained catalog and allocation");
                foreach(var row in rows)
                {
                    var e=visible[row.Id];
                    var inode=e.Inode!;
                    Require(e.OriginalName==row.Name && !e.Renamed && e.Parent!.ObjectId==row.Parent &&
                        e.IsFolder==(row.Data==null) && inode.Created.Word==row.Created && inode.Modified.Word==row.Modified &&
                        inode.Changed.Word==row.Changed && inode.Accessed.Word==row.Accessed,"stable names, IDs and dates");
                    if(row.Data is {} body)
                        Require(e.Readable && e.Length==body.Length && catalog.ComputeHash(e).Equals(Hash(body),StringComparison.OrdinalIgnoreCase),
                            "revision payload");
                }
                ulong next=revisions.Take((int)cp.Xid).SelectMany(r=>r).Select(r=>r.Id+1).DefaultIfEmpty(16UL).Max();
                Raw(image,catalog.Volume,rows,next);
                catalog.Verify();
            }
        }

        static void Evidence(string folder,string name,byte[] image,LabCycleRevision[] rows)
        {
            var lookup=rows.ToDictionary(x=>x.Id);
            string Original(LabCycleRevision item)
                =>(item.Parent==2?"":Original(lookup[item.Parent]))+"/"+item.Name;
            var files=rows.Where(r=>r.Data!=null).OrderBy(r=>r.Id)
                .Select(r=>new{OriginalPath=Original(r),Size=r.Data!.Length,SHA256=Hash(r.Data)}).ToArray();
            string path=Path.Combine(folder,name);
            using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                stream.Write(image);
                stream.Flush(true);
            }
            var digest=Hash(image);
            using(var receipt=new FileStream(path+".json",FileMode.CreateNew,FileAccess.Write,FileShare.None))
                JsonSerializer.Serialize(receipt,new{Image=name,SHA256=digest,Files=files});
            Console.WriteLine(name+"  "+digest);
        }

        internal static void Identities(string folder)
        {
            var carried=Item(21,16,"keep.bin",[1,2,3]);
            LabCycleRevision[][] history=[
                [],
                [Item(16,2,"box",null),Item(17,16,"draft.bin",[4]),Item(18,2,"remove.bin",[2]),
                 Item(19,2,"vacant",null),Item(20,16,"replace.bin",[3]),carried],
                [Item(23,16,"replace.bin",[7,0,9],3),Item(16,2,"Archive",null,3),
                 carried with{Parent=24,Changed=TimeAt(3)},Item(24,2,"Later",null,3),
                 Item(17,16,"draft.bin",Enumerable.Repeat((byte)0xab,8197).ToArray(),3),Item(25,2,"empty",[],3)],
                [Item(16,2,"Archive",null,4),Item(17,16,"draft.bin",[],4),
                 Item(23,16,"replace.bin",[7,0,9],3),carried with{Changed=TimeAt(4)}],
                [],
                [Item(27,26,"draft.bin","reborn"u8.ToArray(),6),Item(26,2,"box",null,6)],
                [Item(27,26,"draft.bin","edited"u8.ToArray(),7),Item(26,2,"box",null,6)]
            ];
            string[] labels=["","created","replaced","truncated","deleted","rebuilt","edited"];
            var cycle=LabCycle.Start(4,history[1]);
            Require(cycle.PreviousSha256==LabCycle.BlankSha256(4),"canonical 4 MiB source");
            var original=cycle.Snapshot(LabCycleStage.Blank);
            var images=new List<byte[]>{original};
            for(int g=2;g<=history.Length;g++)
            {
                var rows=history[g-1];
                var reverse=rows.Reverse().ToArray();
                var twin=g==2?LabCycle.Start(4,reverse):cycle.Next(reverse);
                if(g>2)cycle=cycle.Next(rows);
                var image=ReplayPlan(cycle,images[^1]);
                Require(image.AsSpan().SequenceEqual(twin.Snapshot(LabCycleStage.Clean)) &&
                    cycle.NextObjectId==history.Take(g).SelectMany(r=>r).Max(r=>r.Id)+1,
                    "permutation invariant and monotonic ID cursor");
                Observe(image,history,g);
                images.Add(image);
            }
            // Check every retained and archived historical state, including
            // checkpoints that have since rotated out of the descriptor ring.
            for(int i=0;i<images.Count;i++)Observe(images[i],history,i+1);

            string unchanged=cycle.FinalSha256;
            Reject<InvalidDataException>(()=>cycle.Next([history[1][1]]),"resurrect a deleted ID");
            Reject<InvalidDataException>(()=>cycle.Next([Item(22,2,"skip",[])]),"reuse skipped ID");
            Reject<InvalidDataException>(()=>cycle.Next([Item(26,2,"file",[])]),"change folder to file");
            Reject<InvalidDataException>(()=>cycle.Next([Item(27,2,"folder",null)]),"change file to folder");
            Reject<InvalidDataException>(()=>cycle.Next([Item(27,26,"dangling",[])]),"dangling reference");
            Reject<InvalidDataException>(()=>cycle.Next([Item(26,28,"a",null),Item(28,26,"b",null)]),"parent cycle");
            Reject<InvalidDataException>(()=>cycle.Next([Item(28,2,"a",[]),Item(28,2,"b",[])]),"duplicate ID");
            Reject<InvalidDataException>(()=>cycle.Next([Item(28,2,"a",[]) with{Accessed=0}]),"zero timestamp");
            Reject<InvalidDataException>(()=>cycle.Next([Item(28,2,"A",[]),Item(29,2,"a",[])]),"case collision");
            Reject<InvalidDataException>(()=>cycle.Advance(Version(3)),"no switch back to positional IDs");
            Reject<InvalidDataException>(()=>LabCycle.BlankSha256(64),"unsupported blank profile");
            Require(Hash(cycle.Snapshot(LabCycleStage.Clean))==unchanged,"failed edits preserved the commit");
            var legacy=new LabCycle(4,[new(2,"old",[])]);
            var adopted=legacy.Next([Item(16,2,"new",[43])]);
            Require(adopted.NextObjectId==17 && adopted.PreviousSha256==legacy.FinalSha256,"legacy to explicit hand-off");

            // Sparse IDs above 32 bits, separate OMAP and reference leaves.
            const ulong parent=1UL<<35;
            var many=Enumerable.Range(0,640).Select(i=>Item((1UL<<33)+(ulong)(3*i),parent,$"row-{i:D4}",[(byte)i]))
                .Append(Item(parent,2,"large",null)).ToArray();
            var volume=LabCycle.Start(16,many);
            Require(volume.PreviousSha256==LabCycle.BlankSha256(16) && volume.NextObjectId==parent+1,
                "canonical 16 MiB source and wide high-water mark");
            var expected=many.Select(r=>r with{Data=r.Data?.ToArray()}).ToArray();
            many[0].Data![0]^=0xff;
            many[1]=many[0];
            Observe(volume.Snapshot(LabCycleStage.Clean),[[],expected],2);
            var clear=LabCycle.Start(4,[]);
            Observe(clear.Snapshot(LabCycleStage.Clean),[[],[]],2);
            Require(new LabCycle(4,Items(4)).FinalSha256=="6D0E92DC213B82882F505CFDB734F1E22E57200DC1075C11648A8B6993236B0B" &&
                new LabCycle(16,Items(640)).FinalSha256=="F3E147D3F73399F25637E13B447C9F3D88F22400166484C93494BAF11BB3539A",
                "legacy 4/16 MiB image digests");
            var rolling=new LabCycle(4,Version(2));
            for(int g=3;g<=18;g++)rolling=rolling.Advance(Version(g));
            Require(rolling.FinalSha256=="BDC821F9EF758CE88D97A7C785AC44FD75A88F31F9A0C13F898A058A0E351379",
                "legacy rolling digest");
            for(int i=1;i<history.Length;i++)Evidence(folder,labels[i]+".apfs",images[i],history[i]);
        }
    }
}
