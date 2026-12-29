using Apfs.Reader.Images;
using System.Security.Cryptography;
using System.Text;
using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabAuditTests(string root)
    {
        const string pin="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        var source=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        Require(Convert.ToHexString(SHA256.HashData(source))==pin,"audit fixed mother");
        var edits=new LabEdits(LabPublish.ReadCatalog(source));
        byte[] Export()=>LabPublish.Rewrite(source,edits.Records,edits.Contents,edits.NextObjectId);
        new RawCheckpoint(source,Export()).Check();
        ulong parent=edits.CreateDirectory(2,"卷宗");
        var file=edits.CreateFile(parent,"保存",[1,2,3]);
        edits.Write(20,new byte[4097]);
        edits.Rename(18,parent,"é");
        edits.Delete(25);
        var small=Export();
        new RawCheckpoint(source,small).Check();

        void Malformed(int offset,string reason)
        {
            var records=edits.Records;
            var inode=records.Single(r=>ReadUInt64LittleEndian(r.Key)==(3UL<<60|file));
            inode.Value[offset]=255;
            Reject<InvalidDataException>(()=>LabPublish.Rewrite(source,records,edits.Contents,edits.NextObjectId),reason);
        }
        Malformed(60,"invalid protection class");
        Malformed(72,"owner changed");
        Malformed(76,"group changed");
        Malformed(80,"unsupported permissions");
        Malformed(82,"nonzero pad1");
        Malformed(97,"reserved name xflags");
        Malformed(101,"reserved stream xflags");
        Malformed(111,"nonzero name padding");

        // The first data block must not be free. The bitmap itself carries
        // no object checksum. Check the independently reconstructed ownership.
        var damaged=small.ToArray();
        damaged[80*4096+205/8]^=(byte)(1<<(205%8));
        Reject<InvalidDataException>(()=>new RawCheckpoint(source,damaged).Check(),"live bit cleared");
        damaged=small.ToArray();
        damaged[82*4096]^=1;
        Reject<InvalidDataException>(()=>new RawCheckpoint(source,damaged).Check(),"retained XID 3 bitmap changed");
        // Keep key ordering, oldest XID, counts and checksum valid. Change
        // only the second run's retirement generation from 3 to 2.
        damaged=small.ToArray();
        var queue=damaged.AsSpan(26*4096,4096);
        Require(ReadUInt64LittleEndian(queue[648..])==3,"second main queue generation");
        WriteUInt64LittleEndian(queue[648..],2);
        ulong sum=0,weighted=0;
        for(int i=8;i<4096;i+=4)
        {
            sum+=ReadUInt32LittleEndian(queue[i..]);
            weighted+=sum;
        }
        WriteUInt32LittleEndian(queue,uint.MaxValue-(uint)((sum+weighted)%uint.MaxValue));
        WriteUInt32LittleEndian(queue[4..],(uint)(weighted%uint.MaxValue));
        try{new RawCheckpoint(source,damaged).Check();throw new Exception("stale retirement accepted");}
        catch(InvalidDataException error){Require(error.Message.EndsWith("retirement generation",StringComparison.Ordinal),
            "queue corruption detected semantically");}
        edits.Write(20,[]);
        for(int i=0;i<420;i++)edits.CreateFile(parent,new string('照',150)+i.ToString("D4"),[(byte)i]);
        new RawCheckpoint(source,Export()).Check(split:true);
        Require(Convert.ToHexString(SHA256.HashData(source))==pin,"audit retained input");
        Console.WriteLine("PASS  independent raw checkpoint, multilevel trees, physical references, queues and IP rotation");
    }

    // Independent of Core, ImageTree.Decode, the publisher's allocation tables
    // and its checksum implementation. Only for the pinned x4 -> x5 layout.
    // Apple File System Reference, 2020-06-22, pp. 27–32, 40–61, 74–80,
    // 102–114, 123–134, 159–163. Queue rotation also uses fixture evidence.
    sealed class RawCheckpoint(byte[] source,byte[] image)
    {
        const int B=4096;
        const ulong Mask=(1UL<<60)-1;
        readonly HashSet<int> owners=[];
        readonly HashSet<int> deferred=[];
        readonly HashSet<int> metadata=[];
        int retiredNow;
        readonly Dictionary<ulong,int> map=[];
        readonly record struct Pair(byte[] K,byte[] V)
        {
            internal ulong Id=>Q(K)&Mask;
            internal int Type=>(int)(Q(K)>>60);
        }
        static void Need(bool ok,string reason)
        {
            if(!ok)throw new InvalidDataException("APFS raw audit: "+reason);
        }
        static ushort H(byte[] p,int o)=>ReadUInt16LittleEndian(p.AsSpan(o));
        static uint D(byte[] p,int o)=>ReadUInt32LittleEndian(p.AsSpan(o));
        static ulong Q(byte[] p,int o=0)=>ReadUInt64LittleEndian(p.AsSpan(o));
        static int Addr(ulong address)=>checked((int)address);
        byte[] Page(int i)=>image.AsSpan(i*B,B).ToArray();
        static bool Used(byte[] bytes,int n)=>(bytes[n/8]&(1<<(n%8)))!=0;
        byte[] Object(int index,ulong id,uint type,uint subtype=0)
        {
            var p=Page(index);
            Need(metadata.Add(index) && Q(p,8)==id && Q(p,16)==5 && D(p,24)==type && D(p,28)==subtype,
                $"object {index} identity");
            // Fletcher residual after streaming the checksum words LAST.
            ulong a=0,b=0;
            for(int i=8;i<B+8;i+=4)
            {
                a=(a+D(p,i%B))%uint.MaxValue;
                b=(b+a)%uint.MaxValue;
            }
            Need(a==0 && b==0,$"object {index} checksum");
            if(index>=205)Need(owners.Add(index),"metadata overlap");
            return p;
        }

        // Every nonleaf separator must be the first key in its own subtree.
        // Packed output leaves exactly one shared free interval, no fragments.
        List<Pair> Tree(int root,uint subtype)
        {
            bool fixedKeys=subtype is 9 or 11;
            bool queue=subtype==9;
            uint storage=subtype==14?0:queue?0x80000000u:0x40000000u;
            var rows=new List<Pair>();
            int visited=0;
            byte[] Walk(int block,ulong oid,int level,bool top)
            {
                visited++;
                var p=Object(block,oid,storage+(top?2u:3u),subtype);
                bool leaf=level==0;
                int end=top?4056:B,slots=checked((int)D(p,36)),start=56+H(p,42),stride=fixedKeys?4:8;
                Need(level>=0 && H(p,34)==level && H(p,32)==(top?1:0)+(leaf?2:0)+(fixedKeys?4:0) &&
                    slots>0 && H(p,40)==0 && slots*stride<=H(p,42) && D(p,48)==65535 && D(p,52)==65535,
                    "B-tree header");
                int key=0,val=0;
                byte[] first=[];
                for(int i=0;i<slots;i++)
                {
                    int pos=56+stride*i;
                    int ks=fixedKeys?16:H(p,pos+2);
                    int off=H(p,pos+(fixedKeys?2:4));
                    int vs=fixedKeys?queue && off==65535?0:leaf && !queue?16:8:H(p,pos+6);
                    val+=vs;
                    Need(ks>0 && H(p,pos)==key && (vs==0?queue && leaf:off==val) && start+key+ks<=end-val,
                        "B-tree entry bounds");
                    var k=p.AsSpan(start+key,ks).ToArray();
                    var v=p.AsSpan(end-val,vs).ToArray();
                    if(i==0)first=k;
                    key+=ks;
                    if(leaf)rows.Add(new(k,v));
                    else
                    {
                        Need(vs==8,"child pointer width");
                        ulong child=Q(v);
                        int target=subtype==14?map[child]:Addr(child);
                        Need(k.SequenceEqual(Walk(target,child,level-1,false)),"separator mismatch");
                    }
                }
                Need(H(p,44)==key && H(p,46)==end-val-start-key,"B-tree shared free space");
                return first;
            }
            var header=Page(root);
            ulong expected=subtype switch{9=>root==25?1027UL:1029UL,14=>1028UL,_=>(ulong)root};
            Walk(root,expected,H(header,34),true);
            uint flags=subtype switch{9=>14,11=>18,14=>66,_=>82};
            Need(D(header,4056)==flags && D(header,4060)==B && D(header,4064)==(fixedKeys?16:0) &&
                D(header,4068)==(queue?8:fixedKeys?16:0) && D(header,4072)>=rows.Max(r=>r.K.Length) &&
                D(header,4076)>=rows.Max(r=>r.V.Length) && Q(header,4080)==(ulong)rows.Count &&
                Q(header,4088)==(ulong)visited,"B-tree footer");
            for(int i=1;i<rows.Count;i++)
                Need(Compare(rows[i-1],rows[i])<0,"B-tree key order");
            return rows;
        }

        static int Compare(Pair a,Pair b)
        {
            if(a.Id!=b.Id)return a.Id.CompareTo(b.Id);
            if(a.Type!=b.Type)return a.Type.CompareTo(b.Type);
            return a.Type switch
            {
                4=>a.K.AsSpan(10).SequenceCompareTo(b.K.AsSpan(10)),
                9=>(D(a.K,8)>>10).CompareTo(D(b.K,8)>>10),
                _=>Q(a.K,8).CompareTo(Q(b.K,8))
            };
        }

        void ReadQueue(byte[] manager,int block,bool pool)
        {
            var rows=Tree(block,9);
            int pos=pool?200:240;
            var held=pool?new HashSet<int>():deferred;
            var old=source.AsSpan((pool?21:22)*B,B).ToArray();
            var prior=new Dictionary<int,ulong>();
            for(int n=0;n<D(old,36);n++)
            {
                int key=56+H(old,42)+H(old,56+4*n),off=H(old,58+4*n);
                int count=off==65535?1:Addr(Q(old,4056-off)),first=Addr(Q(old,key+8));
                for(int i=first;i<first+count;i++)prior.Add(i,Q(old,key));
            }
            if(pool)
                Need(prior.Remove(79,out var oldCib) && oldCib==3 && prior.Remove(80,out var oldMap) && oldMap==3,
                    "oldest IP pair available for the new CIB and bitmap");
            foreach(var r in rows)
            {
                int count=r.V.Length==0?1:Addr(Q(r.V));
                Need(Q(r.K) is >=2 and <=5 && count>0 && count<=1024,"free queue run");
                int address=Addr(Q(r.K,8));
                for(int i=address;i<address+count;i++)
                {
                    Need(held.Add(i) && (pool?i is >=77 and <83:i is >=83 and <205),"queue overlap");
                    ulong xid=prior.Remove(i,out var earlier)?earlier:5;
                    Need(Q(r.K)==xid,"retirement generation");
                    if(!pool && xid==5)retiredNow++;
                    if(!pool)Need(owners.Add(i),"live block in deferred queue");
                }
            }
            Need(prior.Count==0 && Q(manager,pos)==(ulong)held.Count && Q(manager,pos+8)==Q(Page(block),8) &&
                Q(manager,pos+16)==Q(rows[0].K) && H(manager,pos+24)==1,"queue summary");
            if(pool)Need(held.SetEquals([77,78,81,82]) && Q(rows[0].K)==4 && Q(rows[^1].K)==5,
                "private CIBs of XIDs 3 and 4 still deferred");
        }

        void SpaceManager()
        {
            var sm=Object(23,1024,0x80000005);
            Object(24,1025,0x80000011);
            ReadQueue(sm,25,true);
            ReadQueue(sm,26,false);
            Need(D(sm,32)==B && Q(sm,48)==1024 && Q(sm,56)==1 && D(sm,64)==1 &&
                Q(sm,checked((int)D(sm,80)))==79,"spaceman CIB address table");
            var cib=Object(79,79,0x40000007);
            Need(D(cib,32)==0 && D(cib,36)==1 && Q(cib,40)==5 && Q(cib,48)==0 &&
                D(cib,56)==1024 && D(cib,60)==1024-owners.Count && Q(sm,72)==D(cib,60) &&
                Q(cib,64)==80,"CIB totals");
            var bitmap=Page(80);
            for(int i=0;i<B*8;i++)Need(Used(bitmap,i)==owners.Contains(i),"main bitmap bit "+i);

            // One 6-block IP, 16 bitmap slots. The free list spans all but
            // slot 4. XID 4 used slot 3, now last in rotation, not overwritten.
            int active=H(sm,checked((int)D(sm,328))),links=checked((int)D(sm,332));
            Need(active==4 && Q(sm,checked((int)D(sm,324)))==5 && Q(sm,152)==6 &&
                D(sm,160)==1 && D(sm,164)==16 && Q(sm,168)==61 && Q(sm,176)==77 &&
                H(sm,links+active*2)==65535,"IP header");
            var free=new HashSet<int>();
            int slot=H(sm,320),tail=0;
            while(slot!=65535)
            {
                Need(slot<16 && slot!=active && free.Add(slot),"IP bitmap free chain");
                tail=slot;
                slot=H(sm,links+slot*2);
            }
            Need(free.Count==15 && H(sm,322)==tail && tail==3 && H(sm,320)==5,"IP bitmap rotation");
            var ip=Page(61+active);
            Need(ip[0]==63 && !ip.AsSpan(1).ContainsAnyExcept((byte)0),"IP bitmap");
        }

        Dictionary<ulong,int> ObjectMap(int block,bool container)
        {
            var header=Object(block,(ulong)block,0x4000000b);
            Need(D(header,32)==(container?1:0) && D(header,36)==0 && D(header,40)==0x40000002,"OMAP flags");
            var rows=Tree(Addr(Q(header,48)),11);
            var locations=new Dictionary<ulong,int>();
            foreach(var r in rows)
            {
                int page=Addr(Q(r.V,8));
                Need(Q(r.K,8)==5 && D(r.V,0)==0 && D(r.V,4)==B && page is >=205 and <1024 &&
                    locations.TryAdd(Q(r.K),page),"OMAP record");
            }
            return locations;
        }

        static void CheckName(byte[] key)
        {
            Need((D(key,8)&1023)==key.Length-12 && key[^1]==0,"name length");
            string name=new UTF8Encoding(false,true).GetString(key,12,key.Length-13);
            // Bytewise Castagnoli recurrence over UTF-32LE. Keep low 22 bits
            // without a final complement, then compare to the on-disk prefix.
            uint crc=uint.MaxValue;
            foreach(byte value in Encoding.UTF32.GetBytes(name.Normalize(NormalizationForm.FormD)))
            {
                crc^=value;
                for(int i=0;i<8;i++)crc=(crc>>1)^((crc&1)==0?0:0x82f63b78u);
            }
            Need((crc&0x3fffff)==D(key,8)>>10,"directory hash");
        }

        void Catalog(byte[] volume,List<Pair> rows,List<Pair> references)
        {
            var inodes=rows.Where(r=>r.Type==3).ToDictionary(r=>r.Id,r=>r.V);
            var links=rows.Where(r=>r.Type==9).ToLookup(r=>Q(r.V));
            var children=rows.Where(r=>r.Type==9).ToLookup(r=>r.Id);
            foreach(var d in rows.Where(r=>r.Type==9))
            {
                CheckName(d.K);
                Need((H(d.V,16)&15)==(H(inodes[Q(d.V)],80)>>12),"drec type");
            }
            var streams=rows.Where(r=>r.Type==6).ToDictionary(r=>r.Id,r=>D(r.V,0));
            var xattrs=rows.Where(r=>r.Type==4 && (H(r.V,0)&1)!=0).ToDictionary(r=>Q(r.V,4));
            var extents=rows.Where(r=>r.Type==8).ToDictionary(r=>r.Id);
            var physical=references.ToDictionary(r=>r.Id);
            foreach(var (id,r) in extents)
            {
                ulong start=Q(r.V,8),bytes=Q(r.V);
                ulong owner=id;
                if(xattrs.TryGetValue(id,out var attr))
                {
                    owner=attr.Id;
                    // This mother also contains one non-resource xattr whose
                    // flags (0x11) aren't defined by the 2020 reference. Its
                    // physical owner is the stream ID, as recorded at page 94.
                    // Pin that exact record, never generalize or rewrite it.
                    if(id==35)
                    {
                        Need(owner==34 && H(attr.V,0)==0x11 && start==97 &&
                            physical[start].V.AsSpan().SequenceEqual(source.AsSpan(94*B+3976,20)),
                            "pinned external xattr owner");
                        owner=35;
                    }
                    Need(Q(attr.V,20)==bytes,"external attribute size");
                }
                else Need(streams[id]==1,"stream reference count");
                Need(Q(r.K,8)==0 && bytes>0 && bytes%B==0 && Q(r.V,16)==0 &&
                    physical.ContainsKey(start),"file extent");
                var p=physical[start];
                Need(p.Type==2 && Q(p.V)==(1UL<<60|bytes/B) && Q(p.V,8)==owner && D(p.V,16)==1,
                    $"physical extent, owner or reference count of stream {id}");
                physical.Remove(start);
                for(int i=Addr(start);i<Addr(start+bytes/B);i++)
                    Need(i is >=83 and <1024 && owners.Add(i),"duplicate physical run");
            }
            Need(physical.Count==0 && xattrs.Keys.All(extents.ContainsKey),"unowned physical extents");
            var counts=new int[16];
            foreach(var (id,v) in inodes)
            {
                int mode=H(v,80)>>12;
                if(id>3)counts[mode]++;
                Need(D(v,56)==(mode==4?children[id].Count():links[id].Count()) &&
                    id<Q(volume,176),"inode count or ID");
                if(id<66 && id is not (18 or 20))continue;
                int start=96+4*H(v,92);
                var name=v.AsSpan(start,H(v,98)).ToArray();
                Need(Q(v,8)==id && v[96]==4 && v[97]==2 && H(v,94)==v.Length-start &&
                    links[id].Any(l=>l.Id==Q(v) && l.K.AsSpan(12).SequenceEqual(name)) &&
                    D(v,72)==99 && D(v,76)==99 && D(v,60)==0 && H(v,82)==0,"primary name or header");
                Need(Q(v,24)<=Q(volume,256) && Q(v,32)<=Q(volume,256) && D(v,64)>0,"inode time or generation");
                if(extents.TryGetValue(id,out var extent))
                    Need(mode==8 && H(v,92)==2 && H(v,100)==0x2008 && H(v,102)==40 &&
                        Q(v,v.Length-40)>0 && Q(v,v.Length-32)==Q(extent.V) &&
                        (Q(v,v.Length-40)+4095)/4096==Q(extent.V)/4096,"data stream accounting");
                else Need(H(v,92)==1 && !streams.ContainsKey(id),"orphan data stream");
            }
            Need(Q(volume,184)==(ulong)counts[8] && Q(volume,192)==(ulong)counts[4] &&
                Q(volume,200)==(ulong)counts[10] && Q(volume,208)==(ulong)(counts.Sum()-counts[8]-counts[4]-counts[10]),
                "volume object counters");
        }

        internal void Check(bool split=false)
        {
            for(int i=0;i<205;i++)
                if(i is not (0 or 1 or 2 or 23 or 24 or 25 or 26 or 65 or 79 or 80))
                    Need(Page(i).AsSpan().SequenceEqual(source.AsSpan(i*B,B)),"overwritten historical block "+i);
            owners.UnionWith(Enumerable.Range(0,83)); // primary, checkpoint rings, IP maps and pool
            owners.Add(88); // unchanged snapshot tree
            var nx=Object(2,1,0x80000001);
            var clean=Object(0,1,0x80000001);
            Need(Q(clean,984)==Q(nx,984)+1 && clean.AsSpan(8,976).SequenceEqual(nx.AsSpan(8,976)) &&
                clean.AsSpan(992).SequenceEqual(nx.AsSpan(992)) && Q(nx,96)==6 &&
                D(nx,136)==0 && D(nx,140)==2 && D(nx,128)==2 &&
                D(nx,144)==14 && D(nx,148)==4 && D(nx,132)==18,"descriptor ring or clean copy");
            var cpm=Object(1,1,0x4000000c);
            Need(D(cpm,32)==1 && D(cpm,36)==4,"checkpoint map");
            for(int i=0;i<4;i++)
            {
                int offset=40+40*i;
                var p=Page(23+i);
                Need(Q(cpm,offset)==Q(p,24) && D(cpm,offset+8)==B && Q(cpm,offset+16)==0 &&
                    Q(cpm,offset+24)==Q(p,8) && Q(cpm,offset+32)==(ulong)(23+i),"ephemeral mapping");
            }
            var volumes=ObjectMap(Addr(Q(nx,160)),true);
            Need(volumes.Count==1 && volumes.ContainsKey(1026),"volume map");
            var volume=Object(volumes[1026],1026,13);
            Need(Q(volume,992)==5 && Q(volume,360)==5 && Q(volume,64)>Q(volume,352) &&
                Q(volume,352)>Q(volume,256) && Q(volume,408)==4,"modified-by history");
            foreach(var p in ObjectMap(Addr(Q(volume,128)),false))map.Add(p.Key,p.Value);
            var catalog=Tree(map[Q(volume,136)],14);
            Need(map.Keys.All(id=>id<Q(nx,88)) && map.Values.All(metadata.Contains) &&
                map.Count==(int)Q(Page(map[1028]),4088),"unmapped or stale virtual node");
            var references=Tree(Addr(Q(volume,144)),15);
            if(split)Need(map.Count>111 && H(Page(map[1028]),34)>1 && references.Count>111,
                "test must split all three trees");
            Catalog(volume,catalog,references);
            int live=owners.Count-83-3;
            SpaceManager();
            Need(Q(volume,88)==(ulong)live && Q(volume,232)==9UL+(ulong)(retiredNow-3) &&
                Q(volume,224)==98UL+(ulong)owners.Count(i=>i>=205)-3,"allocation totals");
            Console.WriteLine($"AUDIT  {catalog.Count} records, {map.Count} catalog pages, {references.Count} runs, "+
                $"{live} volume blocks, {deferred.Count} deferred, {1024-owners.Count} free");
        }
    }
}
