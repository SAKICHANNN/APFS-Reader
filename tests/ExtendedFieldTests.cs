using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void ExtendedFieldCases(byte[] original)
    {
        byte[] fields=new byte[12+8+40];
        WriteUInt16LittleEndian(fields,2);
        WriteUInt16LittleEndian(fields.AsSpan(2),48);
        fields[4]=4;fields[6]=5;
        fields[8]=8;fields[10]=40;
        Require(FileTree.ValidateExtendedFields(fields)==2,"padded xfields counted as value bytes");
        fields[2]=56;
        Require(FileTree.ValidateExtendedFields(fields)==2,"documented descriptor-inclusive count");
        foreach(byte wrong in new byte[]{0,4,40,45,47,49,55,57})
        {
            fields[2]=wrong;
            Reject<InvalidDataException>(()=>FileTree.ValidateExtendedFields(fields),"inconsistent extended field count");
        }
        fields[2]=48;
        foreach(byte type in new byte[]{4,8,13,64,127,192,255})
        {
            fields[4]=fields[8]=type;
            Reject<InvalidDataException>(()=>FileTree.ValidateExtendedFields(fields),"repeated extended field type");
        }
        fields[4]=4;fields[8]=8;fields[6]=9;
        Reject<InvalidDataException>(()=>FileTree.ValidateExtendedFields(fields),"aligned width exceeds values");
        fields[6]=5;fields[10]=32;
        Reject<InvalidDataException>(()=>FileTree.ValidateExtendedFields(fields),"unclaimed field bytes");
        // Locate an inode in the existing, artificial APFS sample. No disk I/O.
        int location=-1;
        for(int block=29;block<42 && location==-1;block++)
        {
            int start=4096*block;
            var page=original.AsMemory(start,4096);
            if(ReadUInt32LittleEndian(page.Span[28..])!=14)continue;
            var tree=new TreePage(page,block,false,false);
            for(int i=0;i<tree.Count;i++)
            {
                if(ReadUInt64LittleEndian(tree.Key(i))!=(3UL<<60|40UL))continue;
                var value=tree.Value(i);
                if(value.Length==140 && value[96]==8 && page.Span.Overlaps(value,out int within))location=start+within;
            }
        }
        Require(location>=0,"identified test inode with stream");
        using var reference=new BufferSource(original);
        var baseline=Open(reference);
        string welcome="欢迎使用.txt";
        var digest=baseline.ComputeHash(baseline.Find(welcome)!);
        foreach(byte used in new byte[]{40,44,0,39,41})
        {
            var bytes=(byte[])original.Clone();
            bytes[location+94]=used;
            FixtureChecksum(bytes.AsSpan(location/4096*4096,4096));
            using var source=new BufferSource(bytes);
            var parsed=Open(source);
            var item=parsed.Find(welcome);
            if(used is 40 or 44)
                Require(item is {Readable:true} && parsed.ComputeHash(item)==digest && !parsed.NeedsAttention,
                    "valid counted inode preserves actual data");
            else
                Require(item is not {Readable:true} && parsed.NeedsAttention &&
                    parsed.Find("旅行手记/海岸日记.txt") is {Readable:true},"only the malformed inode loses readability");
        }
        Console.WriteLine("PASS  aligned extended fields, exact size conventions, unique types, healthy siblings and isolated bad records");
    }
}
