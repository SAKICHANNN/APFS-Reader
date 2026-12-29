using Apfs.Core;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ContinuationAnchorTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() &&
            File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local anchor tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("CONTINUATION ANCHOR  "+folder.Folder);
        string Save(string name,byte[] image)
        {
            string path=Path.Combine(folder.Folder,"anchor-"+name+".apfs");
            using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            output.Write(image);
            output.Flush(true);
            return path;
        }
        CycleCases.ContinuationAnchor(Save);
        CycleCases.LargeAnchor(Save);
        Console.WriteLine($"PASS  {count-before} anchored continuation checks");
    }

    static partial class CycleCases
    {
        internal static void LargeAnchor(Func<string,byte[],string> save)
        {
            var origin=VolumeOrigin.Fixture(16);
            ulong t=origin.Created;
            var dir=new VolumeRevision(16,2,"目录",null,t,t,t,t);
            var sub=dir with{Id=17,Parent=16,Name="图片"};
            var file=dir with{Id=18,Parent=17,Name="原件",Data=new byte[4097]};
            var files=Enumerable.Range(0,250).Select(i=>file with
            {
                Id=(ulong)(100+i),Name=new string('图',85)+i,Data=[]
            }).ToArray();
            var current=VolumeTransaction.StartVolume(origin,[],t+2000);
            for(int n=3;n<=33;n++)
            {
                VolumeRevision[] rows=n<29?[]:n==29?[dir,sub,file,..files]:[dir,sub,file,..files[..216]];
                current=current.Next(rows,t+(ulong)n*1000);
            }
            var image=current.Snapshot(PublicationStage.Clean);
            var proof=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,33,Hash(image));
            using var source=ReopenSource.Open(save("large-33",image),proof);
            Require(source.Catalog.Stats.TreePages>16,"multi-page historical directory");
            var anchored=source.PrepareAnchoredContinuation(current.HistoryKey());
            Require(anchored.NextObjectId==350,"high ID retained after shrinking directory");
            ulong stamp=t+34000;
            byte[] body=[44,88];
            var resumed=anchored.Replace(file.Id,body,stamp);
            var expected=current.Next([dir,sub,file with{Data=body,Modified=stamp,Changed=stamp},..files[..216]],stamp);
            Require(resumed.HistoryKey()==expected.HistoryKey() &&
                ReplayPlan(resumed,image).AsSpan().SequenceEqual(expected.Snapshot(PublicationStage.Clean)),
                "multi-page history after all metadata rings wrapped");
            source.Verify();
            Console.WriteLine("Verified 16 MiB XID 33 -> 34  "+expected.FinalSha256);
        }

        internal static void ContinuationAnchor(Func<string,byte[],string> save)
        {
            var origin=VolumeOrigin.Fixture(4);
            ulong t=origin.Created;
            var file=new VolumeRevision(16,37,"leaf.raw",[1,2,3],t,t,t,t);
            var dir=file with{Id=37,Parent=2,Name="照片",Data=null};
            var retired=file with{Id=900,Name="retired"};
            var keep=Enumerable.Range(0,23).Select(i=>file with{Id=(ulong)(50+i),Name=$"keep{i}",Data=[]}).ToArray();
            // Vary the number of catalog pages and delete the original high ID
            // before the first anchor. A surviving tree cannot infer this floor.
            var all=new VolumeRevision[24][];
            all[0]=[];
            all[1]=[file,dir];
            var uninterrupted=VolumeTransaction.StartVolume(origin,all[1],t+2000);
            for(int n=3;n<=8;n++)
            {
                all[n-1]=n switch
                {
                    3=>[file,dir,retired,..keep],
                    4=>[file,dir,retired,..keep[..18]],
                    _=>[file,dir,..keep[..18]]
                };
                uninterrupted=uninterrupted.Next(all[n-1],t+(ulong)n*1000+17);
                if(n==7)Reject<InvalidDataException>(()=>uninterrupted.HistoryKey(),"low XIDs need complete replay");
            }
            string key=uninterrupted.HistoryKey(),previous="";
            byte[] image=uninterrupted.Snapshot(PublicationStage.Clean);
            var headers=new Dictionary<int,int>();
            for(int xid=8;xid<=24;xid++)
            {
                var proof=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,xid,Hash(image));
                string path=save(xid.ToString(),image);
                using var source=ReopenSource.Open(path,proof);
                headers.Add(xid,checked((int)source.Catalog.Volume.Block));
                Require(key.Length==208 && key.All(ch=>char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') &&
                    VolumeTransaction.MatchesHistoryKey(key,xid,image.Length,proof.Sha256.ToLowerInvariant()),
                    "fixed ASCII native receipt");
                Reject<InvalidDataException>(()=>source.PrepareContinuation(),"no keyless fallback");
                Reject<OperationCanceledException>(()=>source.PrepareAnchoredContinuation(key,new(true)),
                    "pre-canceled anchor");
                if(previous!="")Reject<InvalidDataException>(()=>source.PrepareAnchoredContinuation(previous),
                    "another generation's key");
                var model=source.PrepareAnchoredContinuation(key);
                Require(model.Origin==origin && model.NextObjectId==901 &&
                    model.Modified==uninterrupted.Modified && model.Sha256==proof.Sha256,"anchored state");
                Reject<InvalidDataException>(()=>model.Replace(900,[1],t+90000),"retired inode");
                if(xid==8)
                {
                    InvalidHistoryKeys(source,key,proof);
                    var prior=(VolumeTransaction)typeof(ReopenSource.Continuation)
                        .GetField("previous",System.Reflection.BindingFlags.Instance|
                            System.Reflection.BindingFlags.NonPublic)!.GetValue(model)!;
                    Reject<InvalidDataException>(()=>prior.Plan(),"no plan from a baseline");
                    Reject<InvalidDataException>(()=>prior.Snapshot(PublicationStage.Clean),"no synthetic old snapshot");
                    Reject<InvalidDataException>(()=>prior.HistoryKey(),"no key export from an input");
                    Reject<InvalidOperationException>(()=>_=prior.PreviousSha256,"no fictional old predecessor");
                    using var bytes=new BufferSource(image);
                    prior.CheckContinuationBytes(bytes,default);
                    using var stop=new CancellationTokenSource();
                    bytes.ReadTrace=(at,_)=>{if(at>0)stop.Cancel();};
                    Reject<OperationCanceledException>(()=>prior.CheckContinuationBytes(bytes,stop.Token),
                        "cancel pinned baseline comparison");
                }
                if(xid is 8 or 14 or 20 or 24)
                {
                    Observe(image,all,xid);
                    Console.WriteLine($"Verified XID {xid}  {proof.Sha256}");
                }
                if(xid==24)
                {
                    AlteredHistoryCases(save,key,proof,image,headers);
                    break;
                }
                ulong modified=t+(ulong)(xid+1)*1000;
                byte[] body=new byte[(xid%4) switch{0=>65537,1=>0,2=>B-1,_=>B*3}];
                new Random(331+xid).NextBytes(body);
                file=file with{Data=body,Modified=modified,Changed=modified};
                all[xid]=[file,dir,..keep[..18]];
                uninterrupted=uninterrupted.Next(all[xid],modified);
                var next=model.Replace(file.Id,body,modified);
                var published=ReplayPlan(next,image);
                Require(published.AsSpan().SequenceEqual(uninterrupted.Snapshot(PublicationStage.Clean)) &&
                    next.HistoryKey()==uninterrupted.HistoryKey(),"seven-stage successor and next credential");
                Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(image),"anchor input unchanged");
                source.Verify();
                previous=key;
                key=next.HistoryKey();
                image=published;
            }
        }

        // Deliberately recompute the public checksum. It cannot establish trust.
        static string AlterKey(string key,Action<byte[]> alter)
        {
            var bytes=Convert.FromBase64String(key.Replace('-','+').Replace('_','/'));
            alter(bytes);
            SHA256.HashData(bytes.AsSpan(0,124),bytes.AsSpan(124));
            return Convert.ToBase64String(bytes).Replace('+','-').Replace('/','_');
        }

        static void InvalidHistoryKeys(ReopenSource source,string key,ReopenReceipt proof)
        {
            bool Matches(string? value)=>VolumeTransaction.MatchesHistoryKey(value,proof.Xid,proof.Bytes,proof.Sha256);
            foreach(var bad in new string?[]{null,"",key[1..],key+"=",key[..207]+" ",key[..207]+"中",
                key[..207]+(key[^1]=='a'?"b":"a"),AlterKey(key,k=>k[0]^=1),AlterKey(key,k=>k[16]^=1),
                AlterKey(key,k=>WriteInt32LittleEndian(k.AsSpan(48),int.MaxValue))})
            {
                Require(!Matches(bad),"malformed or mismatched anchor");
                Reject<InvalidDataException>(()=>source.PrepareAnchoredContinuation(bad!),"no missing-key bypass");
            }
            Require(!VolumeTransaction.MatchesHistoryKey(key,proof.Xid,proof.Bytes,null) &&
                !VolumeTransaction.MatchesHistoryKey(key,proof.Xid,proof.Bytes,"000") &&
                !VolumeTransaction.MatchesHistoryKey(key,proof.Xid,proof.Bytes,new string('Q',64)) &&
                !VolumeTransaction.MatchesHistoryKey(key,proof.Xid,16L<<20,proof.Sha256) &&
                !VolumeTransaction.MatchesHistoryKey(AlterKey(key,k=>WriteInt32LittleEndian(k.AsSpan(12),int.MaxValue)),
                    int.MaxValue,proof.Bytes,proof.Sha256),"strict digest, geometry and generation bounds");
            foreach(int at in new[]{48,68,76,84,92,100})
            {
                string edited=AlterKey(key,k=>k[at]^=1);
                Reject<InvalidDataException>(()=>source.PrepareAnchoredContinuation(edited),"resealed key claim "+at);
            }
        }

        static void AlteredHistoryCases(Func<string,byte[],string> save,string key,ReopenReceipt proof,byte[] image,
            Dictionary<int,int> headers)
        {
            int xid=proof.Xid;
            void Refuse(string name,byte[] altered,Action<byte[]>? alterKey=null)
            {
                string path=save(name,altered);
                Reject<InvalidDataException>(()=>ReopenSource.Open(path,proof).Dispose(),"independent digest "+name);
                var changed=proof with{Sha256=Hash(altered)};
                using var source=ReopenSource.Open(path,changed);
                Reject<InvalidDataException>(()=>source.PrepareAnchoredContinuation(key),"bound image "+name);
                string forged=AlterKey(key,k=>
                {
                    Convert.FromHexString(changed.Sha256).CopyTo(k,16);
                    alterKey?.Invoke(k);
                });
                Require(VolumeTransaction.MatchesHistoryKey(forged,xid,image.Length,changed.Sha256),
                    "test reaches physical history checks "+name);
                Reject<InvalidDataException>(()=>source.PrepareAnchoredContinuation(forged),"forged history "+name);
                Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(altered),"preserve rejected image "+name);
            }

            var stale=image.ToArray();
            var omap=stale.AsSpan((headers[xid-4]-1)*B,B);
            WriteUInt64LittleEndian(omap[48..],1);
            FixtureChecksum(omap);
            Refuse("retired-pointer",stale);
            var counters=image.ToArray();
            var apsb=counters.AsSpan(headers[xid]*B,B);
            foreach(int at in new[]{224,232})WriteUInt64LittleEndian(apsb[at..],U64(apsb,at)+1);
            FixtureChecksum(apsb);
            Refuse("invented-counts",counters,k=>
            {
                foreach(int at in new[]{108,116})WriteUInt64LittleEndian(k.AsSpan(at),U64(k,at)+1);
            });
            var g=SingleChunkLayout.For(4);
            var old=image.ToArray();
            var retired=old.AsSpan(g.Map(xid-3)*B,B);
            retired[^1]^=1;
            FixtureChecksum(retired);
            Refuse("retired-map",old);
            var padding=image.ToArray();
            padding[^1]^=1;
            Refuse("reserved-tail",padding);
        }
    }
}
