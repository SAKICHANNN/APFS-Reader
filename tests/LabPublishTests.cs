using Apfs.Reader.Images;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabPublishTests(string root)
    {
        const int block=4096;
        const ulong mask=(1UL<<60)-1;
        const string pin="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
        static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
        var source=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        Require(Hash(source)==pin,"publish fixture identity");
        using var parent=new BufferSource(source);
        var original=Open(parent);
        var entries=original.Root.Descendants().ToArray();
        var oldFile=Contents(original,"dir/file");

        static ulong Id(ImageTreeRecord r)=>ReadUInt64LittleEndian(r.Key)&mask;
        static int Kind(ImageTreeRecord r)=>(int)(ReadUInt64LittleEndian(r.Key)>>60);
        static byte[] Inode(List<ImageTreeRecord> rows,ulong id)=>rows.Single(r=>Kind(r)==3 && Id(r)==id).Value;
        static byte[] Key(int type,ulong id)
        {
            var bytes=new byte[8];
            WriteUInt64LittleEndian(bytes,((ulong)type<<60)|id);
            return bytes;
        }
        static void Count(List<ImageTreeRecord> rows,ulong id,int delta)
        {
            var inode=Inode(rows,id);
            WriteInt32LittleEndian(inode.AsSpan(56),ReadInt32LittleEndian(inode.AsSpan(56))+delta);
            WriteUInt32LittleEndian(inode.AsSpan(64),ReadUInt32LittleEndian(inode.AsSpan(64))+1);
        }
        List<ImageTreeRecord> Fresh()=>LabPublish.ReadCatalog(source).ToList();

        // Build the few required records directly, independently of the
        // filesystem editor. Make a regular file or an initially empty dir.
        static void Add(List<ImageTreeRecord> rows,ulong id,ulong parent,string name,int? size)
        {
            bool body=size>0;
            var key=ImageTree.DirectoryKey(parent,name);
            int nameLen=key.Length-12,padded=(nameLen+7)&~7;
            int start=body?104:100;
            var inode=new byte[start+padded+(body?40:0)];
            Inode(rows,size==null?19UL:18UL).AsSpan(0,92).CopyTo(inode);
            WriteUInt64LittleEndian(inode,parent);
            WriteUInt64LittleEndian(inode.AsSpan(8),id);
            WriteInt32LittleEndian(inode.AsSpan(56),size==null?0:1);
            WriteUInt16LittleEndian(inode.AsSpan(92),body?(ushort)2:(ushort)1);
            WriteUInt16LittleEndian(inode.AsSpan(94),(ushort)(inode.Length-start));
            inode[96]=4;
            inode[97]=2;
            WriteUInt16LittleEndian(inode.AsSpan(98),(ushort)nameLen);
            key.AsSpan(12).CopyTo(inode.AsSpan(start));
            if(body)
            {
                inode[100]=8;
                inode[101]=32;
                inode[102]=40;
                var stream=inode.AsSpan(start+padded);
                WriteInt64LittleEndian(stream,size!.Value);
                WriteInt64LittleEndian(stream[8..],((size.Value+4095)/4096)*4096L);
                WriteInt64LittleEndian(stream[24..],size.Value);
                rows.Add(new(Key(6,id),[1,0,0,0]));
            }
            rows.Add(new(Key(3,id),inode));
            var entry=new byte[18];
            WriteUInt64LittleEndian(entry,id);
            inode.AsSpan(16,8).CopyTo(entry.AsSpan(8));
            entry[16]=size==null?(byte)4:(byte)8;
            rows.Add(new(key,entry));
            Count(rows,parent,1);
        }

        static void Replace(List<ImageTreeRecord> rows,ulong id,int length)
        {
            var inode=Inode(rows,id);
            int p=inode.Length-40;
            WriteInt64LittleEndian(inode.AsSpan(p),length);
            WriteInt64LittleEndian(inode.AsSpan(p+8),((length+4095)/4096)*4096L);
            WriteInt64LittleEndian(inode.AsSpan(p+24),ReadInt64LittleEndian(inode.AsSpan(p+24))+length);
            WriteUInt32LittleEndian(inode.AsSpan(64),ReadUInt32LittleEndian(inode.AsSpan(64))+1);
            rows.RemoveAll(r=>Kind(r)==8 && Id(r)==id);
        }

        void Check(byte[] image,int files,int dirs,IReadOnlyDictionary<ulong,byte[]> changes,ulong missing=0)
        {
            Require(Hash(source)==pin && !ReferenceEquals(image,source),"fresh, unchanged mother");
            using var buffer=new BufferSource(image);
            var owner=new Container(buffer);
            foreach(ulong xid in new ulong[]{5,4,3})
            {
                bool current=xid==5;
                var selection=current?owner.OpenBest():owner.Inspect(owner.Checkpoints.Single(x=>x.Xid==xid));
                var catalog=selection.Read(selection.Volumes.Single());
                var review=selection.CheckSpace(catalog);
                Require(selection.Checkpoint.Xid==xid && catalog.Volume.Xid==xid &&
                    !catalog.Partial && catalog.Historical!=current,"publication version");
                Require(review is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                    catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"space and physical index");
                Require(catalog.Volume.FileCount==(current?(ulong)files:19UL) &&
                    catalog.Volume.DirectoryCount==(current?(ulong)dirs:3UL) &&
                    catalog.Stats.Folders==(current?dirs:3),"volume counts");
                var actual=catalog.Root.Descendants().ToArray();
                foreach(var originalEntry in entries)
                {
                    var found=actual.SingleOrDefault(e=>e.OriginalPath==originalEntry.OriginalPath);
                    if(current && originalEntry.ObjectId==missing)
                    {
                        Require(found==null,"removed file absent");
                        continue;
                    }
                    Require(found!=null && found.ObjectId==originalEntry.ObjectId && found.Kind==originalEntry.Kind,
                        "retained directory entry");
                    if(originalEntry.Readable && !originalEntry.UsesCompression &&
                       !(current && changes.ContainsKey(originalEntry.ObjectId)))
                        Require(catalog.ComputeHash(found!)==original.ComputeHash(originalEntry),"retained digest");
                }
                if(!current)continue;
                foreach(var (id,content) in changes)
                {
                    var links=actual.Where(e=>e.ObjectId==id).ToList();
                    Require(links.Count==(id==20?2:1) && links.All(e=>e.Readable && e.Length==content.Length &&
                        catalog.ComputeHash(e)==Hash(content)),"new file digest and aliases "+id);
                }
                Console.WriteLine($"LAB  files={files} dirs={dirs} pages={catalog.Stats.TreePages} "+
                    $"streams={review.ComparedStreams} free={review.CountedFreeBytes/block} image={Hash(image)}");
            }
        }

        var none=new Dictionary<ulong,byte[]>();
        var seed=Fresh();
        var compact=LabPublish.Rewrite(source,seed,none,66);
        Check(compact,19,3,none);
        Require(Hash(compact)==Hash(LabPublish.Rewrite(source,seed.AsEnumerable().Reverse(),none,66)),
            "deterministic independent of row order");

        var batch=Fresh();
        Add(batch,66,2,"New folder",null);
        var bodies=new Dictionary<ulong,byte[]>();
        var random=new Random(2566);
        foreach(int size in new[]{0,1,4095,4096,4097,12345})
        {
            ulong id=67+(ulong)bodies.Count;
            bodies[id]=new byte[size];
            random.NextBytes(bodies[id]);
            Add(batch,id,66,"note-"+size+".bin",size);
        }
        var added=LabPublish.Rewrite(source,batch,bodies,73);
        Check(added,25,4,bodies);
        using(var reader=new BufferSource(added))
            Require(Open(reader).Find("New folder/note-4097.bin") is {ObjectId:71,Length:4097},"new path");

        var changed=Fresh();
        Replace(changed,20,8199);
        Replace(changed,64,3);
        changed.RemoveAll(r=>Kind(r)==9?ReadUInt64LittleEndian(r.Value)==17:Id(r)==17);
        Count(changed,16,-1);
        var replace=new Dictionary<ulong,byte[]>{{20,new byte[8199]},{64,[77,88,99]}};
        random.NextBytes(replace[20]);
        var mixed=LabPublish.Rewrite(source,changed,replace,66);
        Check(mixed,18,3,replace,17);
        Require(ReadUInt64LittleEndian(mixed.AsSpan(23*block+240))==35,"11 metadata and 3 data retirements");

        var truncate=Fresh();
        byte[] target=Inode(truncate,20).AsSpan(0,108).ToArray();
        WriteUInt32LittleEndian(target.AsSpan(64),3);
        WriteUInt16LittleEndian(target.AsSpan(92),1);
        WriteUInt16LittleEndian(target.AsSpan(94),8);
        "file\0\0\0\0"u8.CopyTo(target.AsSpan(100));
        truncate.RemoveAll(r=>Id(r)==20 && Kind(r) is 3 or 6);
        truncate.Add(new(Key(3,20),target)); // leave the old extent for the publisher to retire
        var empty=new Dictionary<ulong,byte[]>{{20,[]}};
        var zero=LabPublish.Rewrite(source,truncate,empty,66);
        Check(zero,19,3,empty);
        Require(ReadUInt64LittleEndian(zero.AsSpan(23*block+240))==33,"truncated old data deferred");

        var renamed=Fresh();
        var link=renamed.Single(r=>Kind(r)==9 && ReadUInt64LittleEndian(r.Value)==18);
        renamed.Remove(link);
        renamed.Add(new(ImageTree.DirectoryKey(2,"moved"),link.Value));
        var movedInode=Inode(renamed,18);
        "moved"u8.CopyTo(movedInode.AsSpan(100));
        WriteUInt32LittleEndian(movedInode.AsSpan(64),2);
        using(var renamedBuffer=new BufferSource(LabPublish.Rewrite(source,renamed,none,66)))
        {
            var renamedCatalog=Open(renamedBuffer);
            Require(!renamedCatalog.Partial && renamedCatalog.Find("empty")==null &&
                renamedCatalog.Find("moved") is {ObjectId:18,Length:0,Readable:true},"renamed old empty file");
        }

        // Force splits in all three trees, including the fixed volume map.
        var large=Fresh();
        var many=new Dictionary<ulong,byte[]>();
        for(ulong i=0;i<640;i++)
        {
            many.Add(66+i,[(byte)i,(byte)(i>>8)]);
            Add(large,66+i,2,new string('r',209)+i.ToString("D4",System.Globalization.CultureInfo.InvariantCulture),2);
        }
        var expanded=LabPublish.Rewrite(source,large,many,706);
        Check(expanded,659,3,many);
        using(var reader=new BufferSource(expanded))
            Require(Open(reader).Stats is {TreePages:>111,IndexPages:>1},"multi-page map");

        void Bad(List<ImageTreeRecord> rows,Dictionary<ulong,byte[]> content,string reason,ulong next=66)
            =>Reject<InvalidDataException>(()=>LabPublish.Rewrite(source,rows,content,next),reason);
        Reject<InvalidDataException>(()=>LabPublish.Rewrite(compact,seed,none,66),"non-mother");
        Bad(seed,new(){{37,[1]}},"compressed content");
        Bad(seed,new(){{32,[1]}},"xattr content");
        Bad(seed,new(){{2,[1]}},"payload on directory");
        Bad(seed,new(){{66,[1]}},"payload without inode");
        Bad(seed,new(){{20,oldFile}},"missing generation increment");
        Bad(changed,new(){{64,[1,2,3]}},"missing replacement");
        Bad(batch,bodies,"reused next object id",72);
        var broken=Fresh();
        broken.RemoveAll(r=>Kind(r)==9 && ReadUInt64LittleEndian(r.Value)==20);
        Bad(broken,none,"broken hard links");
        broken=Fresh();
        broken.RemoveAll(r=>Kind(r)==4 && Id(r)==30);
        Bad(broken,none,"resource fork dropped");
        broken=Fresh();
        broken.Single(r=>Kind(r)==8 && Id(r)==20).Value[8]=96;
        Bad(broken,none,"foreign allocation");
        broken=Fresh();
        Count(broken,2,1);
        Bad(broken,none,"child count mismatch");
        broken=Fresh();
        Add(broken,66,2,"too-big",819*block);
        Bad(broken,new(){{66,new byte[819*block]}},"no room for COW metadata",67);
        Require(Hash(source)==pin,"source retained after all failures");
        Console.WriteLine("PASS  lab publish, fresh trees, data, old views and rejection cases");
    }
}
