using System.Text;
using System.IO.Compression;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // By default one independent attribute and two disjoint optional
    // streams on blocks already allocated by the pinned DemoReader fixture.
    static class ForkFixture
    {
        internal const int HeaderBlock=130,ForkBlock=131;
        internal const int HeaderId=90,ForkId=91;
        internal const string Note="com.example.note";
        internal static byte[] Header(int codec,int size,byte[]? payload=null)
        {
            var bytes=new byte[16+(payload?.Length??0)];
            "fpmc"u8.CopyTo(bytes);
            WriteInt32LittleEndian(bytes.AsSpan(4),codec);
            WriteInt64LittleEndian(bytes.AsSpan(8),size);
            payload?.CopyTo(bytes,16);
            return bytes;
        }

        internal static byte[] Legacy(params byte[][] members)
        {
            int count=members.Length,offset=4+8*count;
            int length=offset+members.Sum(m=>m.Length);
            byte[] data=new byte[260+length];
            WriteInt32BigEndian(data,256);
            WriteInt32BigEndian(data.AsSpan(4),data.Length);
            WriteInt32BigEndian(data.AsSpan(8),length+4);
            WriteInt32BigEndian(data.AsSpan(256),length);
            WriteInt32LittleEndian(data.AsSpan(260),count);
            for(int i=0;i<count;i++)
            {
                WriteInt32LittleEndian(data.AsSpan(264+i*8),offset);
                WriteInt32LittleEndian(data.AsSpan(268+i*8),members[i].Length);
                members[i].CopyTo(data,260+offset);
                offset+=members[i].Length;
            }
            return data;
        }

        internal static byte[] OffsetTable(byte[] member)
        {
            var data=new byte[8+member.Length];
            WriteInt32LittleEndian(data,8);
            WriteInt32LittleEndian(data.AsSpan(4),data.Length);
            member.CopyTo(data,8);
            return data;
        }

        internal static byte[] Zlib(ReadOnlySpan<byte> data)
        {
            using var bytes=new MemoryStream();
            using(var zip=new ZLibStream(bytes,CompressionLevel.Optimal,true))zip.Write(data);
            return bytes.ToArray();
        }

        internal static byte[] Image(byte[] demo,int size,byte[]? header,byte[]? resource,
            bool external=true,bool marked=true,int headerBlock=HeaderBlock,int forkBlock=ForkBlock,
            int resourceId=ForkId,int noteId=0)
        {
            var image=demo.ToArray();
            List<(byte[] Key,byte[] Value)> records=[];
            static byte[] Key(int id,int type,int extra=0)
            {
                var key=new byte[8+extra];
                WriteUInt64LittleEndian(key,(ulong)type<<60|(uint)id);
                return key;
            }
            static byte[] Name(int id,int type,string text)
            {
                var name=Encoding.UTF8.GetBytes(text+"\0");
                var key=Key(id,type,2+name.Length);
                WriteUInt16LittleEndian(key.AsSpan(8),(ushort)name.Length);
                name.CopyTo(key,10);
                return key;
            }
            static byte[] Inode(int id,int parent,int kind)
            {
                var inode=new byte[92];
                WriteInt64LittleEndian(inode,parent);
                WriteInt64LittleEndian(inode.AsSpan(8),id);
                WriteInt32LittleEndian(inode.AsSpan(56),1);
                WriteUInt16LittleEndian(inode.AsSpan(80),(ushort)(kind<<12|0x124));
                return inode;
            }
            void Attribute(string name,byte[] data,int stream=0,int block=0)
            {
                byte[] value=new byte[4+(stream==0?data.Length:48)];
                WriteUInt16LittleEndian(value,stream==0?(ushort)2:(ushort)1);
                WriteUInt16LittleEndian(value.AsSpan(2),(ushort)(value.Length-4));
                if(stream==0)data.CopyTo(value,4);
                else
                {
                    Require(data.Length<=Bs,"single-block synthetic attribute");
                    WriteInt64LittleEndian(value.AsSpan(4),stream);
                    WriteInt64LittleEndian(value.AsSpan(12),data.Length);
                    WriteInt64LittleEndian(value.AsSpan(20),Bs);
                    WriteInt64LittleEndian(value.AsSpan(36),data.Length);
                    data.CopyTo(image,block*Bs);
                }
                records.Add((Name(47,4,name),value));
            }
            void Extent(int id,int block)
            {
                byte[] run=new byte[24];
                WriteInt64LittleEndian(run,Bs);
                WriteInt64LittleEndian(run.AsSpan(8),block);
                records.Add((Key(id,8,8),run));
            }
            records.Add((Key(2,3),Inode(2,1,4)));
            byte[] link=new byte[18];
            WriteInt64LittleEndian(link,47);link[16]=8;
            records.Add((Name(2,9,"sample"),link));
            byte[] file=Inode(47,2,8);
            if(size>0)WriteInt64LittleEndian(file.AsSpan(48),0x40000);
            if(marked)file[68]=32;
            WriteInt64LittleEndian(file.AsSpan(84),size);
            records.Add((Key(47,3),file));
            if(resource!=null)Attribute("com.apple.ResourceFork",resource,resourceId,ForkBlock);
            if(header!=null)Attribute("com.apple.decmpfs",header,external?HeaderId:0,HeaderBlock);
            // An alias claims exactly the original length and uses its one extent.
            if(noteId==HeaderId)Attribute(Note,header!,HeaderId,HeaderBlock);
            else if(noteId==ForkId)Attribute(Note,resource!,ForkId,ForkBlock);
            else Attribute(Note,"note"u8.ToArray());
            if(header!=null && external)Extent(HeaderId,headerBlock);
            if(resource!=null && resourceId==ForkId)Extent(ForkId,forkBlock);

            // Repack the existing root as a leaf. Keep its object identity
            // and object-map transaction, and reseal only the RAM copy.
            var page=image.AsSpan(28*Bs,Bs);
            page[32..].Clear();
            WriteUInt16LittleEndian(page[32..],3);
            WriteInt32LittleEndian(page[36..],records.Count);
            WriteUInt16LittleEndian(page[42..],(ushort)(8*records.Count));
            int start=56+8*records.Count,end=Bs-40,k=0,v=0;
            for(int i=0;i<records.Count;i++)
            {
                var (key,value)=records[i];
                v+=value.Length;
                var slot=page[(56+8*i)..];
                WriteUInt16LittleEndian(slot,(ushort)k);
                WriteUInt16LittleEndian(slot[2..],(ushort)key.Length);
                WriteUInt16LittleEndian(slot[4..],(ushort)v);
                WriteUInt16LittleEndian(slot[6..],(ushort)value.Length);
                key.CopyTo(page[(start+k)..]);value.CopyTo(page[(end-v)..]);k+=key.Length;
            }
            Require(start+k<=end-v,"synthetic root capacity");
            WriteUInt16LittleEndian(page[44..],(ushort)k);
            WriteUInt16LittleEndian(page[46..],(ushort)(end-v-start-k));
            var footer=page[end..];
            WriteInt32LittleEndian(footer,1);
            WriteInt32LittleEndian(footer[4..],Bs);
            WriteInt32LittleEndian(footer[16..],records.Max(r=>r.Key.Length));
            WriteInt32LittleEndian(footer[20..],records.Max(r=>r.Value.Length));
            WriteInt64LittleEndian(footer[24..],records.Count);
            WriteInt64LittleEndian(footer[32..],1);
            FixtureChecksum(page);
            var volume=image.AsSpan(22*Bs,Bs);
            WriteInt64LittleEndian(volume[184..],1);
            WriteInt64LittleEndian(volume[192..],0);
            FixtureChecksum(volume);
            return image;
        }
    }
}
