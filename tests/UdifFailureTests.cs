using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void UdifFailures(string root)
    {
        byte[] input=File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs"));
        var fixture=new UdifSample(input);
        var whole=fixture.Build();
        var raw=new BufferSource(whole);
        var map=UdifMap.Inspect(raw,default)!;
        Require(map.Ranges.Length>8 && map.DataOffset==UdifSample.Lead && map.Ranges[0].Offset==UdifSample.Lead+UdifSample.Prefix,
            "non-zero fork, table and extent bases");
        Reject<OperationCanceledException>(()=>UdifMap.Inspect(raw,new(true)),"cancel before index");
        var fresh=new BufferSource(whole);
        using(var stop=new CancellationTokenSource())
        {
            fresh.ReadTrace=(p,_)=>{if(p==map.XmlOffset)stop.Cancel();};
            Reject<OperationCanceledException>(()=>UdifMap.Inspect(fresh,stop.Token),"cancel during index");
        }
        static void Invalid(byte[] data)=>Reject<InvalidDataException>(
            ()=>UdifMap.Inspect(new BufferSource(data),default),"invalid image");
        static void Unsupported(byte[] data)=>Reject<NotSupportedException>(
            ()=>UdifMap.Inspect(new BufferSource(data),default),"unsupported image");
        using var plain=new BufferSource(input);
        Require(UdifMap.Inspect(plain,default)==null,"unwrapped APFS");
        Invalid(fixture.Build((footer,t)=>footer[360]^=1));
        Invalid(fixture.Build((footer,t)=>UdifSample.L(footer,492,long.MaxValue)));
        Invalid(fixture.Build((footer,t)=>UdifSample.L(footer,216,UdifSample.Lead+4)));
        Invalid(fixture.Build((footer,t)=>UdifSample.L(footer,32,whole.LongLength)));
        Invalid(fixture.Build((footer,t)=>UdifSample.L(t,244+8,255))); // logical overlap
        Invalid(fixture.Build((footer,t)=>UdifSample.L(t,244+8,257))); // gap
        Invalid(fixture.Build((footer,t)=>UdifSample.L(t,244+24,0))); // storage overlap
        Invalid(fixture.Build((footer,t)=>UdifSample.L(t,204+32,ImageDecoding.MaxInput+1)));
        Invalid(fixture.Build((footer,t)=>UdifSample.U(t,204,0)));
        Invalid(fixture.Build((footer,t)=>UdifSample.U(t,204,1)));
        Invalid(fixture.Build((footer,t)=>UdifSample.U(t,204,0xffffffff)));
        Invalid(fixture.Build((footer,t)=>UdifSample.U(t,200,uint.MaxValue)));
        Invalid(fixture.Build((footer,t)=>UdifSample.L(t,t.Length-8,1)));
        Invalid(fixture.Build((footer,t)=>UdifSample.U(t,4,0)));
        Unsupported(fixture.Build((footer,t)=>UdifSample.U(footer,60,2)));
        Unsupported(fixture.Build((footer,t)=>UdifSample.U(footer,12,8)));
        Unsupported(fixture.Build((footer,t)=>UdifSample.U(t,64,9)));
        Unsupported(fixture.Build((footer,t)=>UdifSample.U(t,204,0x80000009)));
        Unsupported(fixture.Build(transform:_=>"bplist00"));
        Invalid(fixture.Build(transform:x=>x.Replace("</data>","</data><key>Data</key><data>QQ==</data>")));
        Invalid(fixture.Build(transform:x=>x.Replace("<key>Data","<key>Fake")));
        Invalid(fixture.Build(transform:x=>x.Replace("<data>","<data>#")));
        Invalid(fixture.Build(transform:x=>x.Replace("<key>blkx</key>","<key>blkx</key><array/>")));
        Invalid(fixture.Build(transform:x=>x+"<dict/>"));
        Invalid(fixture.Build(transform:x=>x.Replace("<key>Data", "<key>ignore</key>"+string.Concat(
            Enumerable.Repeat("<dict>",36))+string.Concat(Enumerable.Repeat("</dict>",36))+"<key>Data")));
        Invalid(fixture.Build(transform:x=>"<!DOCTYPE plist [<!ENTITY key 'Data'>]>"+x.Replace(">Data<",">&key;<")));
        var optional=fixture.Build((footer,t)=>{
            Array.Clear(footer,80,12);Array.Clear(footer,352,12);Array.Clear(t,64,12);
        },x=>x.Replace("<key>Data","<key>other</key><dict><key>Data</key><data>AAAA</data></dict><key>Data"));
        using(var decoded=UdifSource.Open(new BufferSource(optional),default))
        {
            var report=ImageVerification.Run(decoded,default,null);
            Require(report is {TablesVerified:0,LogicalBytesWithCrc:0,StoredCrcVerified:false,Dmg.MasterVerified:false} &&
                report.LogicalSha256==Convert.ToHexStringLower(SHA256.HashData(input)),"no false claim for absent checksums");
        }
        using(var source=new UdifSource(raw,map))
        using(var session=new Session(source,"DMG",""))
        {
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view,view.Selection.Volumes.Single());
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>session.CheckImage(stop.Token,new StopReport(stop)),"interrupt check");
            Require(session.ImageCheck==null && !session.Failed,"cancelled image not certified");
            var report=session.CheckImage();
            Require(report is {TablesVerified:1,StoredCrcVerified:true} && report.LogicalBytesWithCrc==input.Length &&
                report.LogicalSha256==Convert.ToHexStringLower(SHA256.HashData(input)) &&
                report.StoredSha256==Convert.ToHexStringLower(SHA256.HashData(whole)),"independent payload and file");
            var file=cat.Find("欢迎使用.txt")!;
            long at=file.Data!.Mapping!.Parts[0].Physical;
            var data=map.Ranges.Single(e=>e.Start<=at && e.End>at);
            int hits=0;
            raw.ReadTrace=(p,n)=>{if(p==data.Offset && n==data.Stored)hits++;};
            string before=cat.ComputeHash(file);
            int first=hits;
            Require(before==cat.ComputeHash(file) && first>0 && hits>first,"second file hash reaches backing image");
            var request=new CopyPlan(cat,[file]);
            string target=Path.GetFullPath(Path.Combine(root,"copy-test",Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(target);
            hits=0;
            var ok=VerifiedCopy.Run(request,target);
            Require(ok.Complete && ok.Verified==1 && hits>=2 &&
                ArchiveAudit.Run(ok.Folder,ok.ManifestSha256).Complete,"two reads and independent published target");
            hits=0;
            raw.ReadTrace=(p,n)=>
            {
                if(p==data.Offset && n==data.Stored && ++hits==2)raw.ChangeByteForTest((int)p);
            };
            var broken=VerifiedCopy.Run(request,target);
            Require(hits==2 && broken.Failed==1 && broken.Verified==0 && !broken.Complete && cat.Faulted && session.ImageCheck==null &&
                !Directory.GetFiles(broken.Folder,file.Name,SearchOption.AllDirectories).Any(),"second backing read failed, never published");
            Require(ArchiveAudit.Run(ok.Folder,ok.ManifestSha256).Complete,"previous batch unchanged");
            Reject<IOException>(()=>session.CheckImage(),"damaged image revoked");
        }
        foreach(int kind in Enumerable.Range(0,5))
        {
            byte[] image=fixture.Build((footer,t)=>{
                if(kind==1){Array.Clear(footer,352,12);t[72]^=1;}
            });
            using var altered=new BufferSource(image);
            using var src=(UdifSource)UdifSource.Open(altered,default);
            using var session=new Session(src,"DMG","");
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view,view.Selection.Volumes.Single());
            if(kind==0)altered.ChangeByteForTest(UdifSample.Lead); // unused prefix but covered by stored CRC
            if(kind==2)altered.ChangeByteForTest((int)map.XmlOffset+15);
            if(kind==3)altered.ChangeByteForTest(image.Length-2);
            if(kind==4)altered.ReadTrace=(p,n)=>{if(p==0 && n==image.Length)altered.ChangeByteForTest((int)map.XmlOffset);};
            if(kind is 2 or 3)Reject<IOException>(()=>cat.Verify(),"indexed layout changed");
            else Reject<IOException>(()=>session.CheckImage(),"data checksum or post-read layout changed");
            Require(session.Failed && cat.Faulted && session.ImageCheck==null,"unverified results do not survive");
            Reject<IOException>(()=>session.Plan([cat.Root]),"revoked image cannot start copy");
        }
        Console.WriteLine("PASS  adversarial UDIF maps, XML, CRC failures, cancellation, real re-read and publication gate");
    }
}
