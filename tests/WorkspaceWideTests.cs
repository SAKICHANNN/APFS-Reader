using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WideWorkspaceTests()
    {
        WideDeltas();
        WideManifests();
    }

    static void WideManifests()
    {
        const ulong first=1UL<<63;
        const int old=262144,limit=524288;
        const long page=65536;
        static WorkspaceContent FileRow(ulong key,WorkspaceData data)=>new(key,32,1,2,3,4,data);
        static void RefuseTag(byte[] input,byte tag)
        {
            var wrong=(byte[])input.Clone();
            wrong[7]=tag;
            SHA256.HashData(wrong.AsSpan(0,wrong.Length-32),wrong.AsSpan(^32));
            Reject<InvalidDataException>(()=>WorkspaceManifest.Decode(wrong),"noncanonical local manifest tag");
        }

        // Independent little-endian vectors. One nonzero byte per logical
        // 64 KiB page avoids having to store a 32 GiB test file here.
        var name=new WorkspaceName(first,1,"large.bin",false,false);
        var input=new SortedDictionary<long,WorkspaceChunk>();
        string hex=Convert.ToHexString(Enumerable.Repeat((byte)0x5a,32).ToArray());
        foreach(var (count,expected) in new[]{
            (old,"1ee8c3c778d16adecc128c2c7dfe753f7643baee23ab22dfcf4c5cc7cacc3c29"),
            (old+1,"d248c81165dee16a8133f113b1c845a2ebbdc160b29f2b1cea8f05d58923fb37"),
            (limit,"a1ad397212b9ab1359ccb98c0b08156a7d11fede539da14739e8b9542125eaef")})
        {
            for(int i=input.Count;i<count;i++)input.Add(i,new((i+1L)*4096,1,hex));
            var data=WorkspaceData.FromPages(count*page,0,input,true);
            var plan=new WorkspaceManifest(first+1,[name],[FileRow(first,data)]);
            byte[] stored=plan.Encode();
            Require(WorkspaceManifest.IsWide(stored)==(count>old) &&
                Convert.ToHexStringLower(SHA256.HashData(stored))==expected,"wide manifest vector "+count);
            byte[] reusable=new byte[stored.Length+9];
            Array.Fill(reusable,(byte)0xab);
            var check=plan.EncodeForCommit(reusable,stored.Length);
            Require(check!=null && Convert.ToHexStringLower(check)==expected &&
                reusable.AsSpan(0,stored.Length).SequenceEqual(stored) &&
                !reusable.AsSpan(stored.Length).ContainsAnyExcept((byte)0xab),"wide commit exact range");
            var saved=WorkspaceManifest.Decode(stored);
            Require(saved.Contents.Single().Data?.BlockCount==count &&
                saved.Encode().AsSpan().SequenceEqual(stored),"reopen page table "+count);
            RefuseTag(stored,(byte)(count>old?'2':'3'));
            if(count==old)continue;
            Reject<InvalidDataException>(()=>WorkspaceData.FromPages(count*page,0,input,false),"ordinary table budget");
            Reject<InvalidDataException>(()=>new WorkspaceManifest(first,[],[FileRow(2,data)]).Encode(),
                "oversized ordinary workspace");
            Reject<InvalidDataException>(()=>(plan with{Names=[name with{Name=new string('a',241)}]}).Encode(),
                "oversized component on wide local drive");
            input[count-1]=input[count-1] with{Offset=4096};
            var overlap=WorkspaceData.FromPages(count*page,0,input,true);
            Reject<InvalidDataException>(()=>(plan with{Contents=[FileRow(first,overlap)]}).Encode(),
                "late overlap in wide table");
            input[count-1]=new(count*4096L,1,hex);
        }
        input.Add(limit,new((limit+1L)*4096,1,hex));
        Reject<InvalidDataException>(()=>WorkspaceData.FromPages((limit+1)*page,0,input,true),"one row too many");

        // 32,768 rows of 512 bytes. Shrink the first by the exact envelope
        // size, then add one byte. No file on its own needs a large table.
        const int items=32768;
        string stem=new string('図',140)+"AB";
        var names=Enumerable.Range(0,items).Select(i=>new WorkspaceName(first+(ulong)i,1,
            stem+i.ToString("D6"),false,false)).ToArray();
        names[0]=names[0] with{Name=new string('界',124)};
        var contents=names.Select(n=>FileRow(n.Key,WorkspaceData.Original(0))).ToArray();
        var many=new WorkspaceManifest(first+items,names,contents);
        byte[] narrow=many.Encode();
        Require(narrow.Length==16<<20 && narrow.AsSpan().StartsWith("APFSMAN1"u8),"last ordinary envelope");
        names[0]=names[0] with{Name=names[0].Name+"A"};
        byte[] wider=many.Encode();
        Require(wider.Length==narrow.Length+1 && WorkspaceManifest.IsWide(wider) &&
            WorkspaceManifest.Decode(wider).Encode().AsSpan().SequenceEqual(wider),"first wide envelope");
        WideJournalChecks(narrow,wider);
        RefuseTag(wider,(byte)'1');
        RefuseTag(wider,(byte)'2');
        byte[] malformed=(byte[])wider.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(16),items+1);
        SHA256.HashData(malformed.AsSpan(0,malformed.Length-32),malformed.AsSpan(^32));
        Reject<InvalidDataException>(()=>WorkspaceManifest.Decode(malformed),"wide directory bound");
        Console.WriteLine("PASS  local manifest vectors through 524,288 rows and exact 16 MiB crossover");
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
