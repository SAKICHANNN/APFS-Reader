using Apfs.Reader.Images;
namespace Apfs.Mount;

internal sealed partial class LabEdits
{
    // Each operation prepares replacement records and only then swaps the map.
    // No existing byte array is changed. Use one editor per transaction.
    static ulong Now()=>checked((ulong)(DateTime.UtcNow.Ticks-DateTime.UnixEpoch.Ticks)*100);
    static byte[] Touch(Item item,ulong now,bool data)
    {
        var b=item.Body.ToArray();
        if(data)Put64(b,24,now);
        Put64(b,32,now);
        Put32(b,64,unchecked(U32(b,64)+1)); // APFS allows wrap to zero.
        return b;
    }
    static Item Adjust(Item folder,int delta,ulong now)
    {
        var b=Touch(folder,now,true);
        Put32(b,56,checked((uint)((int)folder.Count+delta)));
        return folder with {Body=b};
    }
    Item Get(ulong id)=>nodes.TryGetValue(id,out var item)?item:
        throw new InvalidDataException("APFS lab catalog: missing or protected object");
    Item Parent(ulong id)
    {
        var parent=Get(id);
        Need(parent.Folder,"parent is not an editable directory");
        return parent;
    }
    void CheckParent(ulong id,ulong parent)
    {
        for(int depth=0;parent!=2;depth++)
        {
            Need(parent!=id && depth<nodes.Count,"directory cycle");
            parent=Parent(parent).Parent;
        }
    }

    // APFS normalization-insensitive, case-sensitive names. ImageTree validates
    // the UTF-8 and hashes the normalized UTF-32 scalars. Never use a Windows
    // display alias or silently choose between equal 22-bit hash buckets.
    ulong? Find(ulong parent,byte[] key)
    {
        bool Match(ImageTreeRecord r)=>Id(r)==parent && U32(r.Key,8)>>10==U32(key,8)>>10;
        var existing=frozen.FirstOrDefault(r=>Kind(r)==9 && Match(r)) ??
            nodes.Values.Where(i=>Movable(i.Id)).Select(i=>i.Link).FirstOrDefault(Match);
        if(existing==null)return null;
        Need(existing.Key.AsSpan().SequenceEqual(key),"ambiguous name or hash collision");
        return U64(existing.Value);
    }

    void CheckPayload(ulong id,int bytes)
    {
        Need((uint)bytes<=Capacity && nodes.Values.Where(n=>n.Id!=id && n.Pending!=null)
            .Sum(n=>(long)Round((ulong)n.Pending!.Length))+(long)Round((ulong)bytes)<=(long)Capacity,
            "pending data exceeds the entire fixture capacity");
    }
    static byte[] StreamFor(ReadOnlySpan<byte> data,byte[]? previous=null)
    {
        if(data.IsEmpty)return [];
        var stream=previous is {Length:40}?previous.ToArray():new byte[40];
        ulong n=(ulong)data.Length;
        Put64(stream,0,n);Put64(stream,8,Round(n));
        Put64(stream,24,unchecked(U64(stream,24)+n));
        return stream;
    }

    internal ulong CreateDirectory(ulong parent,string name)=>Create(parent,name,true,default);
    internal ulong CreateFile(ulong parent,string name,ReadOnlySpan<byte> data=default)=>Create(parent,name,false,data);

    ulong Create(ulong parent,string name,bool folder,ReadOnlySpan<byte> data)
    {
        var owner=Parent(parent);
        var key=ImageTree.DirectoryKey(parent,name);
        Need(Find(parent,key)==null,"name already exists");
        ulong id=NextObjectId,now=Now();
        Need(id<Mask,"object IDs exhausted");
        CheckPayload(id,data.Length);
        var body=new byte[92];
        Put64(body,0,parent);Put64(body,8,id);
        for(int i=16;i<=40;i+=8)Put64(body,i,now);
        Put64(body,48,0x8000); // INODE_NO_RSRC_FORK
        Put32(body,56,folder?0u:1u);
        Put32(body,64,1);
        // Match the fixture's ordinary user and directory/file permissions.
        Put32(body,72,99);Put32(body,76,99);
        Put16(body,80,folder?DirectoryMode:FileMode);
        var entry=new byte[18];
        Put64(entry,0,id);Put64(entry,8,now);Put16(entry,16,folder?4:8);
        var item=new Item(id,body,new(key,entry),StreamFor(data),[],folder?null:data.ToArray());
        nodes=new(nodes){[id]=item,[parent]=Adjust(owner,1,now)};
        NextObjectId=id+1;
        return id;
    }

    // Whole-file replacement, including truncation to zero. Both original
    // hard links to inode 20 still reference the same inode and private ID.
    internal void Write(ulong id,ReadOnlySpan<byte> data)
    {
        var file=Get(id);
        Need(!file.Folder,"cannot write a directory");
        CheckPayload(id,data.Length);
        var updated=file with {Body=Touch(file,Now(),true),Stream=StreamFor(data,file.Stream),
                               Pending=data.ToArray(),Extents=[]};
        nodes=new(nodes){[id]=updated};
    }

    internal void Delete(ulong id)
    {
        var item=Get(id);
        Need(Movable(id) && (!item.Folder || item.Count==0),"protected object or nonempty directory");
        var next=new Dictionary<ulong,Item>(nodes){[item.Parent]=Adjust(Parent(item.Parent),-1,Now())};
        next.Remove(id);
        nodes=next;
    }

    internal void Rename(ulong id,ulong parent,string name,bool replace=false)
    {
        var item=Get(id);
        Need(Movable(id),"protected name");
        var old=Parent(item.Parent);
        var dest=Parent(parent);
        if(item.Folder)CheckParent(id,parent);
        var key=ImageTree.DirectoryKey(parent,name);
        ulong? target=Find(parent,key);
        if(target==id)return;
        if(target is ulong victim)
            Need(replace && !item.Folder && Movable(victim) && !Get(victim).Folder,"cannot replace destination");
        ulong now=Now();
        var body=Touch(item,now,false);
        Put64(body,0,parent);
        var entry=item.Link.Value.ToArray();
        // date_added belongs to membership, not to this spelling of the name.
        if(parent!=item.Parent)Put64(entry,8,now);
        var next=new Dictionary<ulong,Item>(nodes);
        if(target.HasValue)next.Remove(target.Value);
        int change=target.HasValue?-1:0;
        if(item.Parent!=parent)
        {
            next[item.Parent]=Adjust(old,-1,now);
            change++;
        }
        next[parent]=Adjust(dest,change,now);
        next[id]=item with {Body=body,Link=new(key,entry)};
        nodes=next;
    }
}
