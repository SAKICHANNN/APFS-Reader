using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal ulong NextFileId=>Page((int)Volume.Block).U64(176);

    // A null body denotes a directory. A zero-length array is a file.
    internal readonly record struct Addition(ulong Parent,string Name,byte[]? Data);

    internal sealed partial class Revision
    {
        ulong nextFile,files,folders;

        // IDs follow insertion order. A new directory can be the parent
        // of a later row. A failed row leaves no publishable transaction.
        internal static Revision Create(ExistingVolume source,ReadOnlySpan<Addition> additions,
            ulong stamp,CancellationToken cancel=default)
        {
            Need(additions.Length is >0 and <=1536,"addition count");
            var plan=new Revision(source,stamp,cancel);
            foreach(var item in additions)
            {
                cancel.ThrowIfCancellationRequested();
                plan.Add(item);
            }
            return plan;
        }

        static uint NameHash(byte[] key)=>ReadUInt32LittleEndian(key.AsSpan(8))>>10;
        static string Spelling(ImageTreeRecord row)=>Encoding.UTF8.GetString(row.Key.AsSpan(12,row.Key.Length-13));

        byte[] NewName(ulong parent,string name,ImageTreeRecord? except=null)
        {
            Need(WorkspaceManifest.ValidName(name) && name[0]!='.',"protected or invalid Windows name");
            var key=ImageTree.DirectoryKey(parent,name,source.Names);
            string visible=name.Normalize();
            var projected=new WinNames();
            Need(visible.Length<=WindowsNames.MaxPreservedLength,"name would require a Windows alias");
            foreach(var row in rows)
            {
                if(Type(row)!=9 || Id(row)!=parent || row==except)continue;
                // Refuse ambiguous APFS hash buckets and Windows aliases.
                string other=Spelling(row);
                Need(row.Value.Length>=18 && projected.Assign(other,U(row.Value))==other.Normalize() &&
                    NameHash(key)!=NameHash(row.Key) && !StringComparer.OrdinalIgnoreCase.Equals(visible,other.Normalize()),
                    "directory entry collision");
            }
            return key;
        }

        ImageTreeRecord Inode(ulong id)
        {
            var record=rows.SingleOrDefault(r=>Type(r)==3 && Id(r)==id);
            Need(record is {Value.Length:>=100},"missing inode");
            return record!;
        }

        ImageTreeRecord CheckEntry(ulong id,ulong parent,byte[] name,bool folder)
        {
            var entries=rows.Where(r=>Type(r)==9 && r.Value.Length>=8 && U(r.Value)==id).ToArray();
            Need(entries.Length==1 && Id(entries[0])==parent && entries[0].Key.AsSpan(12).SequenceEqual(name) &&
                entries[0].Value.Length==18 && ReadUInt16LittleEndian(entries[0].Value.AsSpan(16))==(folder?4:8),
                "ambiguous directory entry");
            return entries[0];
        }

        // Verify the old child count before changing the directory. The
        // caller changes exactly the checked number of directory records.
        ImageTreeRecord TouchDirectory(ulong id,int delta)
        {
            Directory(id);
            var record=Inode(id);
            ReadOnlySpan<byte> p=record.Value;
            var (name,stream)=Split(p);
            int children=rows.Count(r=>Type(r)==9 && Id(r)==id);
            Need(p.U64(8)==id && p.U16(80)>>12==4 && (p.U16(80)&0xec0)==0xc0 &&
                p.U64(48)==0x8000 && (id==2?p.U32(68)==0:EditableFlags(p)) &&
                stream.Length==0 && p.U64(84)==0 &&
                stamp>=p.U64(24) && stamp>=p.U64(32) && p.U32(56)==children && children+delta>=0 &&
                rows.All(r=>Id(r)!=id || Type(r) is 3 or 9 || KeepAttribute(r)),"unsupported parent attributes or child count");
            CheckEntry(id,p.U64(0),name,true);
            var changed=p.ToArray();
            W64(changed,24,stamp);W64(changed,32,stamp);
            W32(changed,56,(uint)(children+delta));W32(changed,64,unchecked(p.U32(64)+1));
            rows[rows.IndexOf(record)]=record with {Value=changed};
            return record;
        }

        void Add(Addition item,int? countedChildren=null)
        {
            bool folder=item.Data==null;
            Need(nextFile<Mask && (folder?folders:files)<Mask,"file number or count exhausted");
            var key=NewName(item.Parent,item.Name);
            ReadOnlySpan<byte> owner=countedChildren.HasValue?Inode(item.Parent).Value:TouchDirectory(item.Parent,1).Value;
            ulong id=nextFile++;
            var entry=new byte[18];
            W64(entry,0,id);W64(entry,8,stamp);W16(entry,16,folder?4:8);
            rows.Add(new(key,entry));

            var inode=new byte[92];
            W64(inode,0,item.Parent);W64(inode,8,id);
            for(int at=16;at<=40;at+=8)W64(inode,at,stamp);
            W64(inode,48,0x8000);
            W32(inode,56,folder?checked((uint)(countedChildren??0)):1u);
            // Inherit numeric ownership from the checked containing folder.
            owner[72..80].CopyTo(inode.AsSpan(72));
            W16(inode,80,folder?0x41ed:0x81a4);
            rows.Add(new(Words((3UL<<60)|id),Pack(inode,key.AsSpan(12),[])));
            if(folder)folders++;
            else
            {
                files++;
                if(item.Data!.Length>0)Replace(id,item.Data);
            }
        }
    }
}
