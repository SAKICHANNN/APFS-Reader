using Apfs.Core;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Public hdiutil UDZO files pinned by tools/udif-segment-fixtures.py.
    // The GPT contains HFS+. This checks the wrapper, not APFS compatibility.
    internal static void UdifSegmentCases(string root)
    {
        const string logical="7094494ccc3edb30e8a242761e8d9048e1c3e59a0fc1a87579b7b88f352df9f8";
        const string stored="f9bda704aac7bcd5865ef618abcbee1a25f16aa949b31884105f96dc36150e5d";
        string dir=Path.Combine(root,"udif-segments");
        string[] names=["dmg-gpt-segmented.dmg","dmg-gpt-segmented.002.dmgpart","dmg-gpt-segmented.003.dmgpart",
            "dmg-gpt-segmented.004.dmgpart","dmg-gpt-segmented.005.dmgpart"];
        var parts=names.Select(n=>File.ReadAllBytes(Path.Combine(dir,n))).ToArray();
        var files=new List<ImageSource>();
        try
        {
            foreach(string path in names)files.Add(new ImageSource(Path.Combine(dir,path)));
            using var disk=UdifSource.OpenSegments(files,default);
            files.Clear(); // Ownership transferred, including independence from the caller's list.
            using var one=new ImageSource(Path.Combine(dir,"dmg-gpt-segment-one.dmg"));
            using var reference=UdifSource.Open(one,default);
            Require(disk.Length==2254848 && reference.Length==disk.Length && disk.Details is
                {SegmentCount:5,SegmentId:"3cfaf5bd1b1544ad94ed00476f5ee8e3",Tables:8,TablesWithCrc:8,Ranges:13,
                 HasStoredCrc:true,MasterVerified:true,StoredBytes:204275},"public segment inventory");
            var expected=new byte[disk.Length];
            var decoded=new byte[disk.Length];
            reference.Read(0,expected);
            disk.Read(0,decoded);
            Require(expected.SequenceEqual(decoded),"all decoded bytes match single segment");
            var report=ImageVerification.Run(disk,default,null);
            var single=ImageVerification.Run(reference,default,null);
            Require(report is {StoredCrcVerified:true,Segments.Count:5,LogicalBytesWithCrc:2246656,TablesVerified:8} &&
                report.Dmg==disk.Details && report.StoredBytes==204275 && report.StoredSha256==stored &&
                report.LogicalSha256==logical && single.LogicalSha256==logical &&
                single is {Segments.Count:0,Dmg.SegmentCount:1,Dmg.SegmentId:null} &&
                single.StoredSha256=="d5186fc7f723b6acce5a9540550cd23511d90407fbbdaf95f9d82ea5228645ec",
                "stored concatenation, original disk SHA and skipped sectors");
            uint[] crcs=[0xc4b63bac,0xef87d211,0x86dd4b2d,0x05ddddcb,0x2cc2c741];
            for(int i=0;i<parts.Length;i++)
            {
                var part=parts[i];
                string hash=Convert.ToHexStringLower(SHA256.HashData(part));
                Require(report.Segments[i]==new ImageSegmentVerification(i+1,part.Length,i==4?28776:40960,hash,crcs[i]),
                    "segment digest and CRC "+i);
                Reject<NotSupportedException>(()=>UdifSource.Open(new BufferSource(part),default),"lone part "+i);
            }
            Parallel.For(0,96,new ParallelOptions{MaxDegreeOfParallelism=2},i=>
            {
                var random=new Random(i);
                int at=i==0?0:i==1?expected.Length-1:random.Next(expected.Length);
                var actual=new byte[Math.Min(expected.Length-at,random.Next(1,65537))];
                disk.Read(at,actual);
                Require(expected.AsSpan(at,actual.Length).SequenceEqual(actual),"random split UDZO range");
            });
            disk.Read(disk.Length,Span<byte>.Empty);
            Reject<InvalidDataException>(()=>disk.Read(disk.Length,new byte[1]),"split UDZO tail bounds");
            Console.WriteLine($"PASS  hdiutil five-part GPT/HFS+ wrapper {report.StoredBytes} bytes SHA-256 {stored}");
            Console.WriteLine($"PASS  8 table CRCs and 5 data CRCs, {report.LogicalBytes} logical bytes SHA-256 {logical}");
        }
        finally{foreach(var file in files)file.Dispose();}
        SegmentFailures(parts);
        SegmentPasses(parts);
        SplitRawCases();
        Console.WriteLine($"PASS  {count:N0} checks including split DMG metadata, integrity, cancellation and cache invalidation");
    }

    static void SegmentFailures(byte[][] originals)
    {
        static void Invalid(params byte[][] bytes)=>Reject<InvalidDataException>(
            ()=>UdifSource.OpenSegments(bytes.Select(b=>new BufferSource(b)).ToArray(),default).Dispose(),"invalid set");
        Invalid();
        Invalid(originals[0]);
        Invalid(originals[..^1]);
        Invalid(originals[0],originals[2],originals[1],originals[3],originals[4]);
        Invalid(originals[0],originals[1],originals[1],originals[3],originals[4]);
        Invalid(Enumerable.Repeat(originals[0],65).ToArray());
        void Corrupt(int index,Action<byte[],int> edit)
        {
            var bytes=originals.ToArray();
            var change=bytes[index]=originals[index].ToArray();
            edit(change,change.Length-512);
            Invalid(bytes);
        }
        foreach(int at in new[]{0,7,11,15,23,31,39,47,55,59,63,65,92,223,231,232,351,360,364,491,499,511})
            Corrupt(3,(b,p)=>b[p+at]^=1);
        Corrupt(0,(b,p)=>Array.Clear(b,p+64,16));
        Corrupt(0,(b,p)=>Array.Clear(b,p+80,136));
        Corrupt(4,(b,p)=>Array.Clear(b,p+352,136));
        Corrupt(0,(b,p)=>WriteUInt64BigEndian(b.AsSpan(p+492),ulong.MaxValue));
        Corrupt(1,(b,p)=>WriteUInt64BigEndian(b.AsSpan(p+32),ulong.MaxValue));
        Corrupt(0,(b,p)=>WriteUInt32BigEndian(b.AsSpan(p+60),uint.MaxValue));
        var wrongMaster=originals.Select(b=>b.ToArray()).ToArray();
        foreach(var b in wrongMaster)b[^(512-360)]^=1;
        Invalid(wrongMaster);
        var shortFile=originals.ToArray();
        shortFile[2]=shortFile[2][..511];
        Invalid(shortFile);
        void BadXml(int part,string xml)
        {
            var set=originals.ToArray();
            var last=originals[part][^512..];
            byte[] data=Bytes.Utf8.GetBytes(xml);
            WriteInt64BigEndian(last.AsSpan(224),data.Length);
            set[part]=[..originals[part][..40960],..data,..last];
            Invalid(set);
        }
        const string empty="<plist><dict><key>resource-fork</key><dict/></dict></plist>";
        BadXml(0,empty);
        BadXml(1,Bytes.Utf8.GetString(originals[0][40960..^512]));
        BadXml(1,empty.Replace("dict/>","dict><key>blkx</key><array/></dict>"));
        BadXml(1,empty.Replace("dict/>","dict/><key>other</key><dict/>"));
        BadXml(1,empty.Replace("dict/>","dict/><key>resource-fork</key><dict/>"));
        BadXml(1,empty+"<plist/>");
        BadXml(1,"bplist00");
        BadXml(1,"<!DOCTYPE plist [<!ENTITY k 'resource-fork'>]>"+empty.Replace("resource-fork","&k;"));
        BadXml(1,empty.PadRight(65537));
        foreach(int i in Enumerable.Range(0,originals.Length))
        {
            var changed=originals.Select(b=>new BufferSource(b.ToArray())).ToArray();
            changed[i].ChangeByteForTest(7);
            using var disk=UdifSource.OpenSegments(changed,default);
            Reject<IOException>(()=>ImageVerification.Run(disk,default,null),"per-segment data CRC "+i);
        }
    }

    static void SegmentPasses(byte[][] originals)
    {
        var parts=originals.Select(b=>new BufferSource(b.ToArray())).ToArray();
        for(int i=parts.Length-1;i>=0;i--)
            Require(UdifSource.SegmentNumber(parts[i],5,default)==i+1 && parts[i] is {Reads:1,Largest:512},
                "ordering hint inspects one footer");
        Reject<InvalidDataException>(()=>UdifSource.SegmentNumber(parts[3],4,default),"incomplete multi-selection");
        Reject<OperationCanceledException>(()=>UdifSource.SegmentNumber(parts[0],5,new(true)),"cancel ordering");
        foreach(uint value in new[]{0u,6u,uint.MaxValue})
        {
            var bad=originals[0].ToArray();
            WriteUInt32BigEndian(bad.AsSpan(bad.Length-512+56),value);
            Reject<InvalidDataException>(()=>UdifSource.SegmentNumber(new BufferSource(bad),5,default),"bad ordinal");
        }
        Reject<OperationCanceledException>(()=>UdifSource.OpenSegments(parts,new(true)),"cancel before set");
        using(var stop=new CancellationTokenSource())
        {
            parts[3].ReadTrace=(at,_)=>{if(at==40960)stop.Cancel();};
            Reject<OperationCanceledException>(()=>UdifSource.OpenSegments(parts,stop.Token),"cancel in continuation XML");
            parts[3].ReadTrace=null;
        }
        using var disk=UdifSource.OpenSegments(parts,default);
        // The zlib member starting at fork byte 5756 spans the first four parts.
        long[] hits=new long[parts.Length];
        for(int i=0;i<parts.Length;i++)
        {
            int index=i;
            parts[i].ReadTrace=(at,_)=>{if(at<40960)hits[index]++;};
        }
        const int at=(40+2048)*512+3;
        disk.Read(at,new byte[1]);
        disk.Read(at+27,new byte[1]);
        Require(hits.SequenceEqual([1L,1,1,1,0]),"compressed member crosses three boundaries, then cache hit");
        disk.BeginPass(false,default);
        disk.Read(at+99,new byte[1]);
        Require(hits.SequenceEqual([2L,2,2,2,0]),"next evidence pass re-reads all four files");
        using(var stop=new CancellationTokenSource())
        {
            parts[3].ReadTrace=(p,n)=>{if(p==0 && n==parts[3].Length)stop.Cancel();};
            Reject<OperationCanceledException>(()=>ImageVerification.Run(disk,stop.Token,null),"cancel in stored bytes");
            parts[3].ReadTrace=null;
        }
        using(var stop=new CancellationTokenSource())
        {
            parts[3].ReadTrace=(p,n)=>{if(p==0 && n<parts[3].Length)stop.Cancel();};
            Reject<OperationCanceledException>(()=>ImageVerification.Run(disk,stop.Token,null),"cancel in logical bytes");
            parts[3].ReadTrace=null;
        }
        Require(ImageVerification.Run(disk,default,null).TablesVerified==8,"fresh scan after cancellation");
        foreach(int i in new[]{0,1,4})
        {
            int position=i==4?28776:40960;
            parts[i].ChangeByteForTest(position);
            Reject<IOException>(()=>disk.BeginPass(true,default),"changed plist "+i);
            parts[i].ChangeByteForTest(position);
            parts[i].ChangeByteForTest((int)parts[i].Length-1);
            Reject<IOException>(()=>disk.BeginPass(true,default),"changed trailer "+i);
            parts[i].ChangeByteForTest((int)parts[i].Length-1);
        }
        parts[4].ReadTrace=(p,n)=>{if(p==0 && n<parts[4].Length)parts[1].ChangeByteForTest(40960);};
        Reject<IOException>(()=>ImageVerification.Run(disk,default,null),"late metadata mutation during logical scan");
    }

    sealed class SegmentProbe(byte[] bytes):ISource,IBufferedSource
    {
        public long Length=>bytes.Length;
        internal int Disposed;
        internal bool Changed,FailClose;
        public void Read(long at,Span<byte> target)
        {
            Bounds.Require(Length,at,target.Length);
            bytes.AsSpan((int)at,target.Length).CopyTo(target);
        }
        public void BeginPass(bool checkLayout,CancellationToken cancel)
        {
            if(checkLayout && Changed)throw new IOException("changed backing handle");
        }
        public void Dispose(){Disposed++;if(FailClose)throw new IOException("failed closing");}
    }

    static void SplitRawCases()
    {
        var data=new byte[8192];
        new Random(9703).NextBytes(data);
        byte[][] Build(int count,Action<byte[]>? edit=null)
        {
            static void Crc(byte[] b,int p,ReadOnlySpan<byte> value)
            {
                UdifSample.U(b,p,2);UdifSample.U(b,p+4,32);UdifSample.U(b,p+8,Bytes.Crc32(value));
            }
            var table=new byte[284];
            "mish"u8.CopyTo(table);
            UdifSample.U(table,4,1);
            UdifSample.L(table,16,16);
            Crc(table,64,data);
            UdifSample.U(table,200,2);
            UdifSample.U(table,204,1);
            UdifSample.L(table,220,16);
            UdifSample.L(table,236,data.Length);
            UdifSample.U(table,244,uint.MaxValue);
            UdifSample.L(table,252,16);
            UdifSample.L(table,268,data.Length);
            edit?.Invoke(table);
            string rows="<dict><key>blkx</key><array><dict><key>Data</key><data>"+
                Convert.ToBase64String(table)+"</data></dict></array></dict>";
            var parts=new byte[count][];
            int pos=0;
            for(int i=0;i<count;i++)
            {
                int end=i+1==count?data.Length:(i+1)*data.Length/count-7;
                var tail=new byte[512];
                "koly"u8.CopyTo(tail);
                UdifSample.U(tail,4,4);UdifSample.U(tail,8,512);UdifSample.U(tail,12,1);
                UdifSample.L(tail,16,pos);UdifSample.L(tail,32,end-pos);
                UdifSample.U(tail,56,(uint)i+1);UdifSample.U(tail,60,(uint)count);
                tail[64]=1;
                Crc(tail,80,data.AsSpan(pos,end-pos));
                Crc(tail,352,table.AsSpan(72,4));
                var xml=Bytes.Utf8.GetBytes("<plist><dict><key>resource-fork</key>"+
                    (i==0?rows:"<dict></dict>")+"</dict></plist>");
                UdifSample.L(tail,216,end-pos);UdifSample.L(tail,224,xml.Length);
                UdifSample.U(tail,488,1);UdifSample.L(tail,492,16);
                parts[i]=[..data[pos..end],..xml,..tail];
                pos=end;
            }
            return parts;
        }
        static SegmentProbe[] Wrap(byte[][] files)=>files.Select(b=>new SegmentProbe(b)).ToArray();
        foreach(int n in new[]{2,64})
        {
            var sources=Wrap(Build(n));
            var disk=UdifSource.OpenSegments(sources,default);
            using(disk)
            {
                var slice=new byte[data.Length-17];
                disk.Read(11,slice);
                Require(data.AsSpan(11,slice.Length).SequenceEqual(slice),"raw unaligned cross-file read");
                Require(ImageVerification.Run(disk,default,null).Segments.Count==n,"segment count boundary");
                sources[^1].Changed=true;
                Reject<IOException>(()=>disk.BeginPass(true,default),"last handle changed");
            }
            disk.Dispose();
            Require(sources.All(s=>s.Disposed==1),"all supplied handles released exactly once");
            Reject<ObjectDisposedException>(()=>disk.Read(0,new byte[1]),"closed set");
        }
        var fail=Wrap(Build(3));
        Reject<InvalidDataException>(()=>UdifSource.OpenSegments([fail[0],fail[0],fail[2]],default),"duplicate source");
        Require(fail.All(p=>p.Disposed==0),"no ownership transfer on failure");
        var close=UdifSource.OpenSegments(fail,default);
        fail[1].FailClose=true;
        Reject<IOException>(close.Dispose,"dispose error");
        Require(fail.All(s=>s.Disposed==1),"remaining handles released after close error");
        foreach(int p in new[]{31,40,76,211,235,259,275})
            Reject<InvalidDataException>(()=>UdifSource.OpenSegments(Wrap(Build(2,b=>b[p]^=1)),default),"bad table "+p);
        Reject<InvalidDataException>(()=>UdifSource.OpenSegments(Wrap(Build(2,b=>Array.Clear(b,64,136))),default),
            "table without CRC");
        using var bad=UdifSource.OpenSegments(Wrap(Build(2,b=>b[72]^=1)),default);
        Reject<IOException>(()=>ImageVerification.Run(bad,default,null),"table content mismatch despite valid master and data CRCs");
    }
}
