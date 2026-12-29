using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;

namespace Apfs.Tests;

// Inspect the selected view's raw records without FileTree identity decisions.
// All counterfactual edits affect in-memory copies of pinned test fixtures.
internal static partial class Suite
{
    sealed record EvidenceRow(int Type,ulong Id,byte[] Value,int Page,int KeyAt,int ValAt,int Descriptor,string Name)
    {
        internal ulong Target=>ReadUInt64LittleEndian(Value);
        internal byte[]? Field(int offset,int kind)
        {
            if(Value.Length==offset)return null;
            var xf=Value.AsSpan(offset);
            int count=ReadUInt16LittleEndian(xf),at=4+4*count;
            for(int i=0;i<count;i++)
            {
                int size=ReadUInt16LittleEndian(xf[(6+i*4)..]);
                if(xf[4+i*4]==kind)return xf.Slice(at,size).ToArray();
                at+=(size+7)&~7;
            }
            return null;
        }
        internal string? Primary=>Field(92,4) is byte[] bytes?Encoding.UTF8.GetString(bytes.AsSpan()[..^1]):null;
        internal ulong? Sibling=>Field(18,1) is byte[] bytes?ReadUInt64LittleEndian(bytes):null;
    }

    internal static void LinkEvidenceProbe(string root,bool external)
    {
        foreach(var (path,digest) in new (string,string)[]{
            ("fixtures/case_sensitive.img","8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2"),
            ("fixtures/case_insensitive.img","2E4275103DA21CD40777C16679CE66D55ECC7D7EBCE3A3A5EDD873415860BB34"),
            ("sample/Metadata.apfs","30551A94D9B85029301C85797088D26A024FD929A9C79BAD10F67511D48E59FA"),
            ("sample/DemoTimeline.apfs","F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7"),
            ("sample/Gaps.apfs","57F603B0A1AC3DEC23D166DA63F3C4EAAD789861F55F9660F2DFAA300DE5C45B")})
        {
            if(!external && path.StartsWith("fixtures/",StringComparison.Ordinal))continue;
            using var source=new ImageSource(Path.Combine(root,path));
            if(source.Length!=4194304)throw new InvalidDataException("Unexpected fixture length");
            var bytes=new byte[4194304];
            source.Read(0,bytes);
            if(Convert.ToHexString(SHA256.HashData(bytes))!=digest)throw new InvalidDataException("Unexpected fixture digest");
            InspectLinkFixture(path,bytes);
            Require(Convert.ToHexString(SHA256.HashData(bytes))==digest,"original fixture bytes intact");
        }
    }

    static void InspectLinkFixture(string path,byte[] bytes)
    {
        using var src=new BufferSource(bytes);
        var c=new Container(src);
        var view=c.OpenBest();
        var h=view.Volumes.Last();
        var cat=view.Read(h);
        var disk=new Blocks(src,c.BlockSize,c.Capacity/c.BlockSize);
        var map=new ObjectMap(disk,h.ObjectMap,h.Xid,new ScanLog(),default,null);
        var records=new List<EvidenceRow>();
        var visited=new HashSet<long>();
        int skipped=0;
        void Walk(ulong oid,int? level)
        {
            var pos=map.Lookup(oid);
            if(!visited.Add(pos.Block))throw new Exception("Repeated fixture node");
            var block=disk.Object(pos.Block,level==null?2u:3u,pos.Xid,oid);
            var node=new TreePage(block,pos.Block,level==null,false,level);
            int start=checked((int)(pos.Block*c.BlockSize));
            for(int i=0;i<node.Count;i++)
            {
                var key=node.Key(i);var value=node.Value(i);
                if(!node.Leaf)
                {
                    try{Walk(value.U64(0),node.Level-1);}
                    catch(InvalidDataException)when(path=="sample/Gaps.apfs"){skipped++;}
                    continue;
                }
                ulong tag=key.U64(0);
                if(!block.AsSpan().Overlaps(key,out int k) || !block.AsSpan().Overlaps(value,out int v))throw new Exception("Unexpected fixture slices");
                int type=(int)(tag>>60);
                string name=type==9?Encoding.UTF8.GetString(key[(h.HashedNames?12:10)..^1]):"";
                int descriptor=start+56+ReadUInt16LittleEndian(block.AsSpan(40))+8*i;
                records.Add(new(type,tag&0xffff_ffff_ffff_fffUL,value.ToArray(),start,start+k,start+v,descriptor,name));
            }
        }
        Walk(h.RootId,null);
        var inodes=records.Where(r=>r.Type==3 && ReadUInt16LittleEndian(r.Value.AsSpan(80))>>12==8).ToDictionary(r=>r.Id);
        var drecs=records.Where(r=>r.Type==9 && inodes.ContainsKey(r.Target)).ToList();
        EvidenceRow FileRow(string name)=>drecs.Single(r=>r.Name==name);
        var copy=new byte[bytes.Length];
        Catalog Change(Action<byte[]> edit,params EvidenceRow[] rows)
        {
            bytes.CopyTo(copy,0);
            edit(copy);
            foreach(int page in rows.Select(r=>r.Page).Distinct())FixtureChecksum(copy.AsSpan(page,c.BlockSize));
            var selection=new Container(new BufferSource(copy)).OpenBest();
            return selection.Read(selection.Volumes.Last());
        }
        Catalog Swap(EvidenceRow a,EvidenceRow b)=>Change(data=>
        {
            WriteUInt64LittleEndian(data.AsSpan(a.ValAt),b.Target);
            WriteUInt64LittleEndian(data.AsSpan(b.ValAt),a.Target);
        },a,b);
        if(path=="sample/Metadata.apfs")
        {
            Require(inodes.Values.All(v=>v.Primary==null) && records.All(r=>r.Type is not (5 or 12)) &&
                !cat.Partial && cat.Find("原片.raw") is {VisibleNames:3,Readable:true,IdentityNotice:null} &&
                cat.Find("观察.txt") is {LinkCountDiffers:true,Readable:true,IdentityNotice:null},
                "missing helpers and differing link counts do not imply damage");
            var noProof=Swap(FileRow("相同内容.raw"),FileRow("原片.raw"));
            Require(!noProof.Partial && noProof.Find("相同内容.raw") is {Readable:true,VisibleNames:3},
                "single-directory swap without witnesses cannot be inferred");
            var only=FileRow("入选.raw");
            var dir=records.Single(row=>row.Type==3 && row.Id==only.Id);
            var vacant=Change(data=>
            {
                WriteUInt64LittleEndian(data.AsSpan(only.KeyAt),10UL<<60|only.Id);
                WriteUInt32LittleEndian(data.AsSpan(dir.ValAt+56),0);
            },only,dir);
            Require(!vacant.Partial && vacant.Find("精选") is {IsFolder:true,Children.Count:0,IdentityNotice:null} &&
                vacant.Find("原片.raw") is {VisibleNames:2,LinkCountDiffers:true,Readable:true},
                "zero directory children and fewer observed file names are not identity contradictions");
            return;
        }
        if(path=="sample/DemoTimeline.apfs")
        {
            var left=FileRow("欢迎使用.txt");var right=FileRow("海岸日记.txt");
            var crossed=Swap(left,right);
            Require(crossed.Partial && crossed.Find(left.Name) is {Readable:true,IdentityNotice:not null} &&
                crossed.Log.Count("link.uncertain")==2 && crossed.Stats.DifferentLinkCounts==0,
                "parent mismatch without primary names remains inconclusive");
            var absent=Change(data=>WriteUInt64LittleEndian(data.AsSpan(left.ValAt),9999999),left);
            Require(absent.Find(left.Name) is {Kind:EntryKind.Missing,Readable:false,IdentityNotice:null} &&
                absent.Log.Count("entry.missing")==1,"missing inode retains its original classification");
            Console.WriteLine("PASS  evidence-poor metadata, different counts and unavailable inodes");
            return;
        }
        if(path=="sample/Gaps.apfs")
        {
            Require(skipped==1 && cat.Detached.Find(30,"C.txt",12)?.Id==102,"control detached hint");
            // Replace the extent of an already-ineligible placeholder with a
            // sibling claim on another object's name in the missing branch.
            var run=records.Single(r=>r.Id==107 && r.Type==8);
            var guarded=Change(data=>
            {
                WriteUInt64LittleEndian(data.AsSpan(run.KeyAt),5UL<<60|107);
                WriteUInt64LittleEndian(data.AsSpan(run.KeyAt+8),700);
                WriteUInt16LittleEndian(data.AsSpan(run.Descriptor+6),16);
                WriteUInt64LittleEndian(data.AsSpan(run.ValAt),30);
                WriteUInt16LittleEndian(data.AsSpan(run.ValAt+8),6);
                "C.txt\0"u8.CopyTo(data.AsSpan(run.ValAt+10));
            },run);
            Require(guarded.Detached.Find(30,"C.txt",12)==null && guarded.Detached.Find(30,"B.txt",12)?.Id==101 &&
                guarded.Find("相片/C.txt")==null && guarded.Find("相片/A.txt")?.Readable==true,
                "detached candidates must not reuse sibling names or infer directory records");
            Console.WriteLine("PASS  conflicting sibling claim excludes only the contested detached name");
            return;
        }
        var file=FileRow("file");var alias=FileRow("hardlink");
        var empty=FileRow("empty");var fork=FileRow("resourcefork");
        var forward=records.Single(r=>r.Type==5 && ReadUInt64LittleEndian(bytes.AsSpan(r.KeyAt+8))==21);
        var back=records.Single(r=>r.Type==12 && r.Id==21);
        var target=inodes[file.Target];
        Require(skipped==0 && inodes.Count==19 && inodes.Values.All(i=>i.Primary!=null) &&
            drecs.Count==20 && drecs.Count(d=>d.Sibling!=null)==2 && file.Sibling==21 && alias.Sibling==22 &&
            file.Target==20 && alias.Target==20 && file.Id==19 && alias.Id==2 &&
            target.Target==19 && target.Primary=="file" && forward.Id==20 && forward.Target==19 &&
            forward.Value.AsSpan(10).SequenceEqual("file\0"u8) && back.Target==20 &&
            (ReadUInt64LittleEndian(disk.Raw(h.Block).AsSpan(40))&2)!=0,
            "native primary, sibling ID, forward link and reverse map");
        Require(!cat.Partial && cat.Root.Descendants().All(e=>e.IdentityNotice==null) &&
            cat.Find("dir/file") is {VisibleNames:2,Readable:true} && cat.Find("dir/resourcefork")?.Resource?.Readable==true,
            "public volume accepts ordinary primary names, resource forks and non-primary parents");

        void Denied(Catalog catalog,string name)
        {
            var entry=catalog.Find(name)!;
            Require(entry is {Kind:EntryKind.Ambiguous,ObjectId:0,Problem:not null,Readable:false,Inode:null,
                Attributes.Count:0,VisibleNames:0,FileNames.Count:0} && catalog.Partial,
                "conflicting path has no borrowed object, names, content or metadata");
            Reject<IOException>(()=>catalog.ComputeHash(entry),"no content through ambiguous path");
        }
        var swapped=Swap(file,empty);
        Denied(swapped,"dir/file");Denied(swapped,"empty");
        var surviving=swapped.Find("hardlink")!;
        Require(swapped.Log.Count("entry.identity")==2 && surviving is {Readable:true,VisibleNames:1,ObjectId:20} &&
            swapped.ComputeHash(surviving)==cat.ComputeHash(cat.Find("dir/file")!) &&
            swapped.Stats is {MultiNameFiles:0,AdditionalNames:0,UnreachableFiles:1,DifferentLinkCounts:1},
            "corroborated foreign sibling target blocks both crossed paths without poisoning another valid path");
        var secondary=Swap(alias,fork);
        Denied(secondary,"hardlink");Denied(secondary,"dir/resourcefork");
        Require(secondary.Find("dir/file") is {Readable:true,VisibleNames:1,ObjectId:20},
            "a displaced secondary link does not affect the primary");
        var sameParent=Swap(alias,empty);
        Denied(sameParent,"hardlink");
        Require(sameParent.Find("empty") is {Readable:true,IdentityNotice:not null},
            "a possible former name in the same directory is not independent corroboration");
        var ordinary=Swap(empty,fork);
        Denied(ordinary,"empty");Denied(ordinary,"dir/resourcefork");
        Require(ordinary.Log.Count("entry.identity")==2 && ordinary.Find("hardlink") is {Readable:true,VisibleNames:2},
            "ordinary reciprocal primary claims do not depend on sibling helpers");

        void Uncertain(Catalog altered)
        {
            Require(altered.Find("dir/file") is {Readable:true,IdentityNotice:not null} &&
                altered.Find("hardlink") is {Readable:true,IdentityNotice:null} &&
                altered.Log.Count("link.uncertain")+altered.Log.Count("link.spelling")!=0 && altered.Log.Count("entry.identity")==0,
                "one opposing auxiliary record is an advisory, not a path replacement");
        }
        Uncertain(Change(data=>WriteUInt64LittleEndian(data.AsSpan(back.ValAt),empty.Target),back));
        Uncertain(Change(data=>WriteUInt64LittleEndian(data.AsSpan(back.ValAt),0),back));
        Uncertain(Change(data=>WriteUInt16LittleEndian(data.AsSpan(forward.ValAt+8),ushort.MaxValue),forward));
        Uncertain(Change(data=>WriteUInt64LittleEndian(data.AsSpan(forward.ValAt),2),forward));
        Uncertain(Change(data=>WriteUInt64LittleEndian(data.AsSpan(target.ValAt),alias.Id),target));
        Uncertain(Change(data=>WriteUInt16LittleEndian(data.AsSpan(file.ValAt+24),7),file));
        var renamed=Change(data=>data[forward.ValAt+10]=(byte)'F',forward);
        Uncertain(renamed);
        Require(!renamed.Partial,"case alone does not make the view partial");
        int primary=target.Value.AsSpan().IndexOf("file\0"u8);
        Require(primary>92,"fixture inode primary name");
        var olderName=Change(data=>data[target.ValAt+primary]=(byte)'F',target);
        Uncertain(olderName);
        Require(!olderName.Partial,"primary spelling alone is not conclusive");
        var repeated=Change(data=>WriteUInt64LittleEndian(data.AsSpan(file.ValAt+26),22),file);
        Require(repeated.Partial && repeated.Find("dir/file") is {Readable:true,IdentityNotice:not null} &&
            repeated.Find("hardlink") is {Readable:true,IdentityNotice:not null},"duplicate sibling ID has no chosen winner");
        var without=Change(data=>data[file.ValAt+22]=2,file);
        Require(!without.Partial && without.Find("dir/file") is {Readable:true,VisibleNames:2,IdentityNotice:null},
            "an unknown extended field does not remove a directory record");
        var alternate=Change(data=>WriteUInt16LittleEndian(data.AsSpan(file.ValAt+20),12),file);
        Require(!alternate.Partial && alternate.Find("dir/file") is {Readable:true,IdentityNotice:null},
            "XF length including descriptors");
        var noMap=Change(data=>
        {
            WriteUInt64LittleEndian(data.AsSpan(back.KeyAt),13UL<<60|back.Id);
            WriteUInt64LittleEndian(data.AsSpan(target.ValAt),alias.Id);
        },back,target);
        Require(!noMap.Partial && noMap.Find("dir/file") is {Readable:true,IdentityNotice:null} &&
            noMap.Find("hardlink") is {Readable:true,IdentityNotice:null},
            "a missing optional map must not turn the next visible sibling into a primary");
        // Exercise a legacy-like combination without claiming to reproduce an
        // actual HFS+ conversion. Remove both kinds of helper and the optional
        // feature bit, and shorten DREC values to their fixed portions.
        var helpers=records.Where(r=>r.Type is 5 or 12).ToArray();
        var legacy=Change(data=>
        {
            int volume=checked((int)(h.Block*c.BlockSize));
            WriteUInt64LittleEndian(data.AsSpan(volume+40),0);
            FixtureChecksum(data.AsSpan(volume,c.BlockSize));
            foreach(var row in new[]{file,alias})WriteUInt16LittleEndian(data.AsSpan(row.Descriptor+6),18);
            foreach(var row in helpers.OrderByDescending(r=>r.Descriptor))
            {
                int count=ReadInt32LittleEndian(data.AsSpan(row.Page+36));
                int table=row.Page+56+ReadUInt16LittleEndian(data.AsSpan(row.Page+40));
                int end=table+8*count;
                data.AsSpan(row.Descriptor+8,end-row.Descriptor-8).CopyTo(data.AsSpan(row.Descriptor));
                WriteInt32LittleEndian(data.AsSpan(row.Page+36),count-1);
            }
            int root=checked((int)(map.Lookup(h.RootId).Block*c.BlockSize));
            int total=root+c.BlockSize-16;
            WriteInt64LittleEndian(data.AsSpan(total),ReadInt64LittleEndian(data.AsSpan(total))-helpers.Length);
            FixtureChecksum(data.AsSpan(root,c.BlockSize));
        },[..helpers,file,alias]);
        Require(!legacy.Partial && legacy.Find("dir/file") is {Readable:true,VisibleNames:2,IdentityNotice:null} &&
            legacy.Find("hardlink") is {Readable:true,VisibleNames:2,IdentityNotice:null},
            "absence of all optional helpers cannot invalidate a second path");
        Console.WriteLine($"PASS  {path} reciprocal identities, retained hard link, resource fork isolation and advisory evidence");
    }
}
