using Apfs.Reader.Images;
namespace Apfs.Mount;

internal sealed partial class LabPublish
{
    static int Type(ImageTreeRecord r)=>(int)(Get64(r.Key,0)>>60);
    static ulong Id(ImageTreeRecord r)=>Get64(r.Key,0)&Mask;
    static bool Same(ImageTreeRecord left,ImageTreeRecord right)
        =>left.Key.AsSpan().SequenceEqual(right.Key) && left.Value.AsSpan().SequenceEqual(right.Value);
    static string Key(ImageTreeRecord r)=>Convert.ToHexString(r.Key);
    static int Mode(ImageTreeRecord inode)=>Get16(inode.Value,80)>>12;
    // Exhaustive simple inodes for the pinned mother. Never infer that an
    // unknown old ID is uncompressed, private, or free of xattrs. 20 alone
    // has two hard links and a single unshared data stream.
    static bool SimpleFile(ulong id)=>id is 17 or 18 or 20 or >=25 and <=29 or 64 or 65;
    static bool Editable(ulong id)=>SimpleFile(id) || id is 2 or 16 or 19 or >=66;

    static bool Protected(ImageTreeRecord row)
    {
        if(!Editable(Id(row)) || Type(row) is not (3 or 6 or 9))return true;
        if(Type(row)!=9)return false;
        ulong child=Get64(row.Value,0);
        // No restructuring old folders, hard links or complex objects.
        return child<66 && (!SimpleFile(child) || child==20);
    }

    void Validate(ImageTreeRecord[] rows,SortedDictionary<ulong,byte[]> bodies,ulong nextObjectId)
    {
        Need(nextObjectId is >=66 and <=Mask,"next inode ID");
        var old=original.Records;
        var before=old.ToDictionary(Key);
        var after=rows.ToDictionary(Key);
        var inodes=rows.Where(r=>Type(r)==3).ToDictionary(Id);
        var streams=rows.Where(r=>Type(r)==6).ToDictionary(Id);
        var names=rows.Where(r=>Type(r)==9).ToArray();
        var edges=new Dictionary<ulong,List<ImageTreeRecord>>();
        var children=new Dictionary<ulong,int>();

        foreach(var row in rows)
        {
            int type=Type(row);
            ulong id=Id(row);
            Need(id<nextObjectId,"record beyond next inode ID");
            if(type==3)
            {
                Need(row.Value.Length>=92,"short inode");
                if(id<66)Need(before.ContainsKey(Key(row)),"reallocated old ID");
            }
            if(type==9)
            {
                Need(row.Value.Length>=18,"short directory entry");
                ulong child=Get64(row.Value,0);
                if(!edges.TryGetValue(child,out var list))edges.Add(child,list=[]);
                list.Add(row);
                children[id]=children.GetValueOrDefault(id)+1;
            }
            if(type==6)Need(row.Value.Length==4 && Get32(row.Value,0)==1,"shared stream");
            if(Protected(row))
                Need(before.TryGetValue(Key(row),out var prior) && Same(prior,row),"protected or foreign record");
        }
        foreach(var prior in old)
        {
            ulong id=Id(prior);
            int type=Type(prior);
            if(type==8 && (bodies.ContainsKey(id) || SimpleFile(id) && !inodes.ContainsKey(id)))continue;
            if(type==3 && !inodes.ContainsKey(id))
                Need(SimpleFile(id) && id!=20,"unsupported removal");
            if(Protected(prior))
                Need(after.TryGetValue(Key(prior),out var kept) && Same(kept,prior),"lost original record");
        }
        foreach(var id in bodies.Keys)
            Need(inodes.TryGetValue(id,out var node) && Mode(node)==8 && (SimpleFile(id) || id>=66),
                "body is not an editable regular file");
        foreach(var id in streams.Keys.Where(Editable))
            Need(inodes.TryGetValue(id,out var node) && Mode(node)==8,"orphan stream reference");
        foreach(var entry in names)
        {
            ulong parent=Id(entry),child=Get64(entry.Value,0);
            Need(inodes.TryGetValue(child,out var target) &&
                (Get16(entry.Value,16)&15)==Mode(target),"dangling or mistyped directory entry");
            Need(parent==1 || parent!=3 && inodes.TryGetValue(parent,out var dir) && Mode(dir)==4,
                "invalid directory parent");
            if(Editable(child) && child!=20)
                Need(entry.Value.Length==18 && Get16(entry.Value,16)<16,"unsupported directory flags");
        }

        foreach(var (id,node) in inodes)
        {
            if(!Editable(id))continue;
            var v=node.Value;
            int kind=Mode(node);
            Need(kind is 4 or 8 && (id>=66 || kind==Mode(before[Key(node)])) &&
                Get64(v,8)==id && Get64(v,48) is 0 or 0x8000 && Get32(v,68)==0 && Get64(v,84)==0,
                "unsupported inode, clone, encryption or compression");
            // This experiment never changes protection classes or permissions.
            // Apple File System Reference pp. 76–77: pad1 is reserved.
            uint owner=id==2?0u:99u;
            int mode=id<66?Get16(before[Key(node)].Value,80):kind==4?0x41ed:0x81a4;
            Need(Get32(v,60)==0 && Get32(v,72)==owner && Get32(v,76)==owner &&
                Get16(v,80)==mode && Get16(v,82)==0,"unsupported protection, owner, mode or padding");
            timestamp=Math.Max(timestamp,Math.Max(Get64(v,24),Get64(v,32)));
            Need(timestamp<=long.MaxValue-2,"invalid timestamp");
            int links=id==20?2:1;
            var entries=edges.GetValueOrDefault(id)??[];
            Need(entries.Count==links,"missing or unexpected hard link");
            var (name,size,allocated)=Fields(v);
            Need(entries.Any(r=>Id(r)==Get64(v,0) && r.Key.AsSpan(12).SequenceEqual(name)),
                "primary name or parent mismatch");
            if(id==20)Need(Get64(v,0)==19,"hard link primary changed");
            if(id<66 && (!Same(node,before[Key(node)]) || bodies.ContainsKey(id)))
                Need(Get32(v,64)!=Get32(before[Key(node)].Value,64),"unchanged write generation");
            if(kind==4)
            {
                Need(Get32(v,56)==children.GetValueOrDefault(id) && size==0 && allocated==0,
                    "directory child count or data");
                continue;
            }
            Need(Get32(v,56)==links && streams.ContainsKey(id)==(size!=0),"file or stream links");
            if(bodies.TryGetValue(id,out var payload))
            {
                Need(size==(ulong)payload.Length && allocated==(ulong)BlockCount(payload.Length)*BlockSize,
                    "body length or allocation");
            }
            else if(id>=66)Need(size==0 && allocated==0,"missing file body");
            else
            {
                var previous=Fields(before[Key(node)].Value);
                Need(previous.Size==size && previous.Allocated==allocated,"missing replacement body");
            }
        }
        // Check reachability once per directory. Private-dir is deliberately
        // outside the visible root in the original fixture.
        var reachable=new HashSet<ulong>{2};
        foreach(ulong id in inodes.Keys.Where(id=>id!=3 && Mode(inodes[id])==4))
        {
            var trail=new HashSet<ulong>();
            for(ulong at=id;!reachable.Contains(at);at=Get64(inodes[at].Value,0))
                Need(inodes.ContainsKey(at) && trail.Add(at),"detached or cyclic directory");
            reachable.UnionWith(trail);
        }
    }

    static (byte[] Name,ulong Size,ulong Allocated) Fields(byte[] inode)
    {
        Need(inode.Length>=100 && Get16(inode,92) is 1 or 2,"inode fields");
        int count=Get16(inode,92);
        // Match the two layouts actually used by editable fixture inodes.
        // NAME is XF_DO_NOT_COPY, DSTREAM is XF_SYSTEM_FIELD. Reject unknown
        // and reserved flag combinations before assigning any physical runs.
        int start=96+4*count,length=Get16(inode,98),padded=(length+7)&~7;
        int end=start+padded+(count==2?40:0);
        Need(end==inode.Length && Get16(inode,94)==end-start && inode[96]==4 && inode[97]==2 &&
            length>=2 && inode[start+length-1]==0 &&
            !inode.AsSpan(start+length,padded-length).ContainsAnyExcept((byte)0),
            "malformed inode fields");
        var name=inode.AsSpan(start,length).ToArray();
        if(count==1)return (name,0,0);
        int pos=start+padded;
        Need(inode[100]==8 && inode[101]==32 && Get16(inode,102)==40 &&
            Get64(inode,pos)>0 && Get64(inode,pos+16)==0,"unsupported data stream");
        return (name,Get64(inode,pos),Get64(inode,pos+8));
    }
}
