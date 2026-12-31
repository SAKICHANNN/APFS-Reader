using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;

namespace Apfs.Tests;

internal static partial class Suite
{
    const string RangeFile="file.bin",RangeNeighbor="neighbor.bin";
    static readonly string[] RangeCases=["catalog","reference","crossed","permuted"];
    static byte[] PieceBody(int page)=>ExistingBody(61+page,Bs);

    // Two complete trees can disagree on where to divide a range.
    // Keep the independent neighbor present through every change.
    static (byte[] Data,byte[] Body,int[] Physical) RangeSample(string name,
        Action<List<ImageTreeRecord>,List<ImageTreeRecord>>? change=null)
    {
        var payload=Enumerable.Range(0,8).SelectMany(PieceBody).ToArray();
        var seed=new VolumeTransaction(4,[new(2,RangeFile,payload),new(2,RangeNeighbor,[3,1,4])]);
        var data=seed.Snapshot(PublicationStage.Clean);
        var source=new ExistingVolume(data);
        var catalog=source.Catalog.Records.ToList();
        var refs=source.References.Records.ToList();
        var stream=catalog.Single(r=>ExistingKey(r)==((8UL<<60)|16));
        int first=checked((int)ReadUInt64LittleEndian(stream.Value.AsSpan(8)));
        var owner=refs.Single(r=>ExistingKey(r)==((2UL<<60)|(uint)first));
        Require(ReadUInt64LittleEndian(stream.Value)==8*Bs && refs.Count==2 &&
            ExistingKey(refs[1])==((2UL<<60)|(uint)(first+8)),"adjacent but distinct owners");
        catalog.Remove(stream);
        refs.Remove(owner);
        (int,int)[] order=name switch
        {
            "reference"=>[(0,8)],
            "permuted"=>[(5,3),(0,2),(2,3)],
            _=>[(0,2),(2,3),(5,3)]
        };
        var pages=new List<int>();
        foreach(var (offset,n) in order)
        {
            var key=stream.Key.ToArray();
            var value=stream.Value.ToArray();
            WriteUInt64LittleEndian(key.AsSpan(8),(ulong)pages.Count*Bs);
            WriteUInt64LittleEndian(value,(ulong)n*Bs);
            WriteUInt64LittleEndian(value.AsSpan(8),(ulong)(first+offset));
            catalog.Add(new(key,value));
            pages.AddRange(Enumerable.Range(offset,n));
        }
        int at=first;
        foreach(int n in name=="catalog"?new[]{8}:new[]{3,4,1})
        {
            var key=owner.Key.ToArray();
            var value=owner.Value.ToArray();
            WriteUInt64LittleEndian(key,(2UL<<60)|(uint)at);
            WriteUInt64LittleEndian(value,(1UL<<60)|(uint)n);
            refs.Add(new(key,value));
            at+=n;
        }
        change?.Invoke(catalog,refs);
        var tree=ImageTree.Plan(ImageTreeKind.Catalog,catalog,source.Catalog.LongestKey,
            source.Catalog.LongestValue,names:source.Names);
        var owners=ImageTree.Plan(ImageTreeKind.ExtentRef,refs,source.References.LongestKey,
            source.References.LongestValue);
        Require(tree.PageCount==1 && owners.PageCount==1,"single leaf test trees");
        ulong root=source.Volume.RootId,extent=(ulong)source.Volume.ExtentTree;
        int block=source.Metadata.Single(i=>ReadUInt64LittleEndian(data.AsSpan(i*Bs+8))==root);
        tree.Encode(source.Checkpoint.Xid,[root])[root].CopyTo(data,block*Bs);
        owners.Encode(source.Checkpoint.Xid,[extent])[extent].CopyTo(data,(int)extent*Bs);
        return (data,pages.SelectMany(PieceBody).ToArray(),pages.Select(i=>first+i).ToArray());
    }

    public static void ExistingRanges()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline range test");
        int before=count;
        using var folder=new InputPath(ExistingScratch("ranges-"));
        string Save(string leaf,byte[] data)
        {
            string path=Path.Combine(folder.Folder,leaf+".apfs");
            WriteSeed(path,data);
            return CopyHash(path);
        }

        foreach(string name in RangeCases)
        {
            var (data,body,pages)=RangeSample(name);
            var source=new ExistingVolume(data);
            Require(source.DataPages==9 && Contents(source.View,RangeFile).SequenceEqual(body) &&
                Contents(source.View,RangeNeighbor) is [3,1,4],"read "+name);
            string initial=Save(name,data);
            var change=ExistingBody(111,3*Bs+2);
            var altered=body.ToArray();
            change.CopyTo(altered,2*Bs-1);

            string Check(string suffix,Revision plan,byte[]? expected,int payload,int[] retired)
            {
                var commit=new Revision.Publication(plan);
                Require(plan.PayloadPages.Length==payload && plan.RetiredData.SequenceEqual(retired.Order()) &&
                    commit.Verified.DataPages==(expected==null?1:1+(expected.Length+Bs-1)/Bs),
                    "exact physical pages "+name+suffix);
                foreach(var stage in Enum.GetValues<PublicationStage>())
                {
                    var bytes=commit.Snapshot(stage);
                    using var file=new BufferSource(bytes);
                    var tree=Open(file);
                    var want=stage>=PublicationStage.Checkpoint?expected:body;
                    Require(Contents(tree,RangeNeighbor) is [3,1,4] && (want==null?tree.Find(RangeFile)==null:
                        Contents(tree,RangeFile).SequenceEqual(want)),"published contents "+name+suffix);
                }
                var saved=commit.Snapshot(PublicationStage.Clean);
                using var buffer=new BufferSource(saved);
                var box=new Container(buffer);
                var prior=box.Inspect(box.Checkpoints[1]);
                var old=prior.Read(prior.Volumes.Single());
                Require(prior.CheckSpace(old).Consistent && Contents(old,RangeFile).SequenceEqual(body) &&
                    Contents(old,RangeNeighbor) is [3,1,4],"retained original "+name+suffix);
                return suffix.Length==0?"":Save(name+suffix,saved);
            }

            var edit=Revision.Patch(source,16,2*Bs-1,change,ExistingStamp);
            string patched=Check("-patch",edit,altered,5,pages[1..6]);
            var remove=Revision.Delete(source,new(16,2,RangeFile),ExistingStamp);
            string deleted=Check("-remove",remove,null,0,pages);
            byte[] shorter=body[..(2*Bs+17)];
            Check("",new(source,16,shorter,ExistingStamp),shorter,1,pages[2..]);
            Check("",new(source,16,body,ExistingStamp),body,0,[]);
            Require(CopyHash(Path.Combine(folder.Folder,name+".apfs"))==initial,"original is unchanged");
            Console.WriteLine($"RANGE  {Path.GetFileName(folder.Folder)} {name} {initial} {patched} {deleted}");
        }

        void RejectOwner(Action<List<ImageTreeRecord>> change)
        {
            var sample=RangeSample("crossed",(_,refs)=>change(refs));
            Reject<InvalidDataException>(()=>Revision.Patch(new(sample.Data),16,1,[1],ExistingStamp),
                "refuse bad ownership before patch");
            Reject<InvalidDataException>(()=>Revision.Delete(new(sample.Data),new(16,2,RangeFile),ExistingStamp),
                "refuse bad ownership before removal");
        }
        // Index zero is the untouched neighbor, followed by the three
        // replacement references for the test stream in physical order.
        RejectOwner(refs=>WriteUInt64LittleEndian(refs[2].Value.AsSpan(8),17));
        RejectOwner(refs=>WriteUInt32LittleEndian(refs[2].Value.AsSpan(16),2));
        RejectOwner(refs=>refs.RemoveAt(2));
        RejectOwner(refs=>
        {
            WriteUInt64LittleEndian(refs[^1].Value,(1UL<<60)|2);
            refs.RemoveAt(0);
        });
        Reject<OperationCanceledException>(()=>Revision.Patch(new(RangeSample("crossed").Data),16,1,[1],
            ExistingStamp,new(true)),"cancel split ranges");
        Console.WriteLine($"PASS  {count-before} independent extent checks");
    }
}
