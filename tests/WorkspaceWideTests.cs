using System.Buffers.Binary;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WideWorkspaceTests()
    {
        WideDeltas();
    }

    static void WideDeltas()
    {
        const int old=16<<20,limit=32<<20;
        var basis=new byte[limit+1];
        new Random(8726).NextBytes(basis);
        foreach(var (size,units) in new[]{
            (old-1,65536),(old,65536),(old+1,32769),(limit-1,65536),(limit,65536)})
        {
            var view=basis.AsSpan(0,size);
            var patch=WorkspaceDelta.EncodeLocal(view,view,3,out bool extended);
            Require(patch is [1,_,_] && !extended &&
                BinaryPrimitives.ReadUInt16LittleEndian(patch.AsSpan(1))==units-1,
                "segment count at "+size);
            Require(WorkspaceDelta.Decode(view,patch!,size).AsSpan().SequenceEqual(view),
                "same-position copy at "+size);
        }

        // A checkpoint and target on opposite sides of the boundary still
        // use one common segment width. Verify the wire bytes both ways.
        byte[] larger=WorkspaceDelta.Encode(basis.AsSpan(0,old),basis.AsSpan(0,old+1),7)!;
        Require(larger is [1,255,127,0,0,0,_] && larger[^1]==basis[old] &&
            WorkspaceDelta.Decode(basis.AsSpan(0,old),larger,old+1).AsSpan().SequenceEqual(basis.AsSpan(0,old+1)),
            "checkpoint growth and a one-byte tail");
        byte[] smaller=WorkspaceDelta.Encode(basis.AsSpan(0,old+1),basis.AsSpan(0,old),3)!;
        Require(smaller is [1,255,127] && WorkspaceDelta.Decode(basis.AsSpan(0,old+1),smaller,old)
            .AsSpan().SequenceEqual(basis.AsSpan(0,old)),"shorter target with wide checkpoint");

        // A single byte in the final full segment needs one literal and
        // no more than one same-position copy, even at maximum length.
        byte[] target=basis[..limit];
        target[^512]^=1;
        var difference=WorkspaceDelta.EncodeLocal(basis.AsSpan(0,limit),target,518,out bool directory);
        Require(!directory && difference is {Length:518} &&
            difference.AsSpan(0,6).SequenceEqual(new byte[]{1,254,255,0,0,0}) &&
            difference.AsSpan(6).SequenceEqual(target.AsSpan(^512)) &&
            WorkspaceDelta.Decode(basis.AsSpan(0,limit),difference,limit).AsSpan().SequenceEqual(target),
            "last full segment at maximum length");
        Require(WorkspaceDelta.Encode(basis.AsSpan(0,limit),target,517)==null &&
            WorkspaceDelta.Encode(basis,target,int.MaxValue)==null &&
            WorkspaceDelta.Encode(target,basis,int.MaxValue)==null,"strict patch and input budgets");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(basis,[1,255,255],limit),"wide input too long");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(target,[1,255,255],limit+1),"wide output too long");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(target,[1,254,255],limit),"one segment short");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(target,[1,255,255],old+1),"old run width on wide data");

        // Absolute aligned offsets remain in bytes. An offset that would
        // fit 256 bytes cannot authorize a full 512-byte segment.
        byte[] copy=[3,0,0,0,0,0,0,1,254,255];
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(3),limit-512);
        var output=WorkspaceDelta.Decode(target,copy,limit,true);
        Require(output.AsSpan(0,512).SequenceEqual(target.AsSpan(^512)) &&
            output.AsSpan(512).SequenceEqual(target.AsSpan(512)),"aligned copy at final legal byte");
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(3),limit-511);
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(target,copy,limit,true),"short aligned source");
        Console.WriteLine("PASS  16 and 32 MiB delta boundaries, mixed widths, record bytes and strict budgets");
    }
}
