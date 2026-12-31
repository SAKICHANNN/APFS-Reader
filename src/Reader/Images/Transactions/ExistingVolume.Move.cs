using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // Bind destructive namespace operations to the observed file ID,
    // directory ID and exact on-disk spelling, never to an alias alone.
    internal readonly record struct Location(ulong File,ulong Parent,string Name);

    internal sealed partial class Revision
    {
        sealed record Item(ImageTreeRecord Inode,ImageTreeRecord Link,byte[] Stream,bool Folder);

        Item Resolve(Location from)
        {
            ulong id=from.File;
            Need(id>=16 && id<nextFile && WorkspaceManifest.ValidName(from.Name) &&
                from.Name[0]!='.',"protected source name");
            var inode=Inode(id);
            ReadOnlySpan<byte> p=inode.Value;
            var (name,stream)=Split(p);
            Need(p.U64(0)==from.Parent && p.U64(8)==id && (p.U64(48)&~SparseFlag)==0x8000 && EditableFlags(p) &&
                p.U64(84)==0 && stamp>=p.U64(24) && stamp>=p.U64(32) &&
                EditableMode(id,p.U16(80)),"protected inode or stale parent");
            bool folder=p.U16(80)>>12==4;
            Need(folder || p.U16(80)>>12==8,"only ordinary files and directories");
            if(folder)
                Need(stream.Length==0 && (p.U16(80)&0x40)!=0 &&
                    rows.All(r=>Id(r)!=id || Type(r) is 3 or 9 || KeepAttribute(r)) &&
                    p.U32(56)==rows.Count(r=>Id(r)==id && Type(r)==9),"unsupported directory");
            else
                Need(p.U32(56)==1 && rows.All(r=>Id(r)!=id || Type(r) is 3 or 6 or 8 || KeepAttribute(r)),
                    "linked or extended file");
            var entry=CheckEntry(id,from.Parent,name,folder);
            Need(Spelling(entry)==from.Name,"stale source spelling");
            Directory(from.Parent);
            return new(inode,entry,stream,folder);
        }

        internal static Revision Delete(ExistingVolume source,Location from,ulong stamp,
            CancellationToken cancel=default)
        {
            var plan=new Revision(source,stamp,cancel);
            plan.Remove(from,false);
            return plan;
        }

        void Remove(Location from,bool fileOnly)
        {
            var item=Resolve(from);
            Need(!fileOnly || !item.Folder,"directory replacement");
            TouchDirectory(from.Parent,-1);
            Need(rows.Remove(item.Link),"missing deletion target");
            DropItem(from.File,item);
        }

        void DropItem(ulong file,Item item)
        {
            RequireRemovable(file);
            if(item.Folder)
            {
                Need(folders>0 && rows.All(r=>Id(r)!=file || Type(r)!=9),
                    "directory must be empty");
                folders--;
            }
            else
            {
                Need(files>0,"inconsistent file count");
                foreach(var range in DetachExtents(file,item.Stream))
                    if(range.First!=0)AppendRun(removed,range.First,range.Count);
                files--;
            }
            RemoveHint(file);
            Need(rows.Remove(Inode(file)),"missing deletion inode");
        }

        // An overwrite requires the expected destination file ID as well
        // as the exact destination spelling. Only single-link files can
        // participate. A failed replacement never publishes a deletion.
        internal static Revision Move(ExistingVolume source,Location from,ulong parent,string name,ulong stamp,
            ulong? replace=null,CancellationToken cancel=default)
        {
            var plan=new Revision(source,stamp,cancel);
            plan.Relocate(from,parent,name,replace);
            return plan;
        }

        void Relocate(Location from,ulong parent,string name,ulong? replace)
        {
            var item=Resolve(from);
            Need(parent!=from.Parent || name!=from.Name,"unchanged location");
            Directory(parent,item.Folder?from.File:0);
            if(replace is ulong target)
            {
                Need(!item.Folder && target!=from.File,"invalid replacement");
                Remove(new(target,parent,name),true);
            }
            var key=NewName(parent,name,item.Link);
            bool moved=from.Parent!=parent;
            TouchDirectory(from.Parent,moved?-1:0);
            if(moved)TouchDirectory(parent,1);
            Need(rows.Remove(item.Link),"missing move target");
            Attach(from.File,item,parent,key,moved);
        }

        void Attach(ulong file,Item item,ulong parent,byte[] key,bool moved)
        {
            var inode=Inode(file);
            var entry=item.Link.Value.ToArray();
            if(moved)W64(entry,8,stamp);
            var updated=Pack(inode.Value,key.AsSpan(12),item.Stream,SparseBytes(inode.Value));
            W64(updated,0,parent);W64(updated,32,stamp);
            ReadOnlySpan<byte> old=inode.Value;
            W32(updated,64,unchecked(old.U32(64)+1));
            Need(rows.Remove(inode),"missing move inode");
            rows.Add(new(key,entry));
            rows.Add(inode with {Value=updated});
        }
    }
}
