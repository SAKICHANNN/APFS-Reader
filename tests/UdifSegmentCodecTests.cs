using Apfs.Core;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Four synthetic data forks. Each outer boundary cuts through a single
    // member, including the first and last bytes of its framing.
    internal static void UdifSegmentCodecTests()
    {
        byte[] plain=new byte[8192];
        for(int i=0;i<plain.Length;i+=8)"APFS-RO!"u8.CopyTo(plain.AsSpan(i));
        string digest=Convert.ToHexStringLower(SHA256.HashData(plain));

        // ADC literal then 8-byte backreferences. Bzip2 and XZ are Python
        // bz2.compress(plain) and lzma.compress(plain,format=lzma.FORMAT_XZ).
        // The Apple lzfse e634ca58 vector also appears in ExternalForkTests.
        List<byte> adc=[0x87,.."APFS-RO!"u8];
        for(int i=8;i<plain.Length;i+=8)adc.AddRange([0x44,0,7]);
        (uint Tag,string Name,byte[] Member)[] cases=[
            (0x80000004,"ADC",adc.ToArray()),
            (0x80000006,"Bzip2",Convert.FromBase64String(
                "QlpoOTFBWSZTWf++FfoABf+WACACIQDYACAAUIYEBVQNlPABQA4AEACgBAAgAUAPi7kinChIf98K/QA=")),
            (0x80000007,"LZFSE",Convert.FromBase64String(
                "YnZ4MgAgAAAMAEAAAAUAcKkle9v4EAAwkAAAADy8QA/vAHAFXAEAAFcAAAAA8Bu8IL8BwG8AAAAAAAAA"+
                "AAAAAAAAAAAAAAAAAAAAAD8JAADwkwAAAAAA3wPA9wAA8JN8D/wk3wMAAAAAAAAAAAAAAAAAAAAAAAAA"+
                "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAALXoHwAAAAAAAAAAwIv9f/+P/w9idngk")),
            (0x80000008,"XZ",Convert.FromBase64String(
                "/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4B//ADBdACCUBM++v58mzm3wxUvjL2NUaJqvk+jEXyKP/z2t"+
                "qkXnbphbVFUhlVJTQlFHK2flAADtWpr5NPSSHwABTIBAAAAAZfY9kbHEZ/sCAAAAAARZWg=="))
        ];
        foreach(var (tag,name,member) in cases)
        {
            var parts=Build(tag,member);
            Reject<InvalidDataException>(()=>UdifSource.OpenSegments(parts[..^1],default).Dispose(),name+" missing part");
            Reject<OperationCanceledException>(()=>UdifSource.OpenSegments(parts,new(true)).Dispose(),name+" cancelled open");
            using var disk=UdifSource.OpenSegments(parts,default);
            Require(disk.Details is {SegmentCount:4,Tables:1,Ranges:1,MasterVerified:true} &&
                disk.Details.Encodings.SequenceEqual([name]),name+" split inventory");
            int[] hits=new int[parts.Length];
            for(int i=0;i<parts.Length;i++)
            {
                int index=i;
                parts[i].ReadTrace=(at,_)=>{if(at==0)hits[index]++;};
            }
            var random=new Random(914);
            for(int i=0;i<100;i++)
            {
                var slice=new byte[random.Next(1,2049)];
                int at=random.Next(plain.Length-slice.Length+1);
                disk.Read(at,slice);
                Require(slice.AsSpan().SequenceEqual(plain.AsSpan(at,slice.Length)),name+" random slice");
            }
            Require(hits.All(n=>n==1),name+" one member crosses all four data forks and is cached");
            disk.BeginPass(false,default);
            var actual=new byte[plain.Length];
            disk.Read(0,actual);
            Require(hits.All(n=>n==2) && actual.AsSpan().SequenceEqual(plain),name+" fresh full read");
            var report=ImageVerification.Run(disk,default,null);
            Require(report is {Segments.Count:4,StoredCrcVerified:true,TablesVerified:1} &&
                report.LogicalBytesWithCrc==plain.Length && report.LogicalSha256==digest &&
                report.Segments.Sum(s=>s.DataBytes)==member.Length,name+" full check");

            // Rebuild all storage offsets and checksums after changing the stream.
            // The set must open and fail in the decoder before returning any bytes.
            void BadMember(byte[] encoded,string reason)
            {
                using var bad=UdifSource.OpenSegments(Build(tag,encoded),default);
                byte[] first=[0xa5];
                Reject<IOException>(()=>bad.Read(0,first),name+" "+reason);
                Require(first[0]==0xa5,name+" failed read left destination intact");
            }
            BadMember(member[..^1],"truncated");
            BadMember([..member,0],"trailing byte");
            BadMember([..member,..member],"concatenated members");
            using var wrongTable=UdifSource.OpenSegments(Build(tag,member,badTable:true),default);
            Reject<IOException>(()=>ImageVerification.Run(wrongTable,default,null),name+" logical CRC");
            using var wrongData=UdifSource.OpenSegments(Build(tag,member,badData:true),default);
            Reject<IOException>(()=>ImageVerification.Run(wrongData,default,null),name+" data fork CRC");
            Reject<InvalidDataException>(()=>UdifSource.OpenSegments(
                Build(tag,member,sectors:ImageDecoding.MaxOutput/512+1),default).Dispose(),name+" expansion cap");
        }
        foreach(uint tag in new uint[]{0x7ffffffe,0x80000009})
            Reject<NotSupportedException>(()=>UdifSource.OpenSegments(Build(tag,cases[0].Member),default).Dispose(),
                $"unsupported split tag 0x{tag:X8}");
        Console.WriteLine("PASS  four-part synthetic ADC, Bzip2, LZFSE and XZ members, strict boundaries and CRCs");

        BufferSource[] Build(uint tag,byte[] member,bool badTable=false,bool badData=false,int sectors=16)
        {
            static void Crc(byte[] target,int at,ReadOnlySpan<byte> data)
            {
                UdifSample.U(target,at,2);
                UdifSample.U(target,at+4,32);
                UdifSample.U(target,at+8,Bytes.Crc32(data));
            }
            var table=new byte[284];
            "mish"u8.CopyTo(table);
            UdifSample.U(table,4,1);UdifSample.L(table,16,sectors);
            Crc(table,64,plain);
            if(badTable)table[72]^=1; // Master CRC below covers the altered descriptor.
            UdifSample.U(table,200,2);
            UdifSample.U(table,204,tag);UdifSample.L(table,220,sectors);UdifSample.L(table,236,member.Length);
            UdifSample.U(table,244,uint.MaxValue);UdifSample.L(table,252,sectors);UdifSample.L(table,268,member.Length);
            string rows="<dict><key>blkx</key><array><dict><key>Data</key><data>"+
                Convert.ToBase64String(table)+"</data></dict></array></dict>";
            int[] cuts=[0,1,member.Length/2,member.Length-1,member.Length];
            var parts=new BufferSource[cuts.Length-1];
            for(int i=0;i<parts.Length;i++)
            {
                var data=member.AsSpan(cuts[i],cuts[i+1]-cuts[i]);
                var xml=Bytes.Utf8.GetBytes("<plist><dict><key>resource-fork</key>"+
                    (i==0?rows:"<dict/>")+"</dict></plist>");
                var tail=new byte[512];
                "koly"u8.CopyTo(tail);
                UdifSample.U(tail,4,4);UdifSample.U(tail,8,512);UdifSample.U(tail,12,1);
                UdifSample.L(tail,16,cuts[i]);UdifSample.L(tail,32,data.Length);
                UdifSample.U(tail,56,(uint)i+1);UdifSample.U(tail,60,(uint)parts.Length);
                tail[64]=1;
                Crc(tail,80,data);
                if(badData && i==2)tail[88]^=1;
                UdifSample.L(tail,216,data.Length);UdifSample.L(tail,224,xml.Length);
                Crc(tail,352,table.AsSpan(72,4));
                UdifSample.U(tail,488,1);UdifSample.L(tail,492,sectors);
                parts[i]=new BufferSource([..data,..xml,..tail]);
            }
            return parts;
        }
    }
}
