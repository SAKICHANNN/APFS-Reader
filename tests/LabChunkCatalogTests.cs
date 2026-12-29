using Apfs.Reader.Transactions;
using Apfs.Mount;
using Apfs.Reader.Images;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkCatalogTests(string root)
    {
        int before=count;
        ChunkCatalogCases.Identity();
        ChunkCatalogCases.Bounds();
        ChunkCatalogCases.Streaming();
        ChunkCatalogCases.Invalid();
        Console.WriteLine($"PASS  {count-before} multi-chunk catalog checks");
    }

    static class ChunkCatalogCases
    {
        const int B=4096;
        const ulong T=FreshTime,Mask=(1UL<<60)-1;
        static readonly ChunkLayout L=ChunkLayout.For(192);
        static int Refuse(long offset,Span<byte> dest)=>throw new IOException("unexpected provider read");
        static ChunkItem Dir(ulong id,ulong parent,string name)=>new(id,parent,name,0,null,T,T+1,T+2,T+3);
        static ChunkItem File(ulong id,ulong parent,string name,long length)=>
            Dir(id,parent,name) with {Length=length,Read=Refuse};
        static ChunkCatalog Make(long xid,ChunkCatalog? prior,params ChunkItem[] entries)=>
            ChunkCatalog.Build(L,xid,T,T+(ulong)xid,prior,entries);
        static ulong Word(byte[] bytes,int at=0)=>ReadUInt64LittleEndian(bytes.AsSpan(at));
        static byte[] Value(FreshCatalog c,ulong kind,ulong id)=>
            c.Records.Single(r=>Word(r.Key)==((kind<<60)|id)).Value;

        static void Verify(ChunkLayout layout,ChunkCatalog state)
        {
            var c=state.Catalog;
            var root=Value(c,3,2);
            Require(Word(root,16)==T && Word(root,40)==T && Word(root,24)==state.RootChanged &&
                Word(root,32)==state.RootChanged && Word(Value(c,3,3),24)==T,"root and private timestamps");
            Require(c.NextObjectId==state.NextObjectId && c.Files+c.Directories==(ulong)state.Items.Count &&
                state.Items.Select(i=>i.Id).SequenceEqual(state.Items.Select(i=>i.Id).Order()),"ordered stable IDs");
            var records=c.Records.Where(r=>Word(r.Key)>>60==9).ToDictionary(r=>Word(r.Value));
            int start=layout.VolumeStart(state.Xid),next=start,index=0;
            foreach(var item in state.Items)
            {
                byte[] inode=Value(c,3,item.Id);
                var name=records[item.Id];
                Require(Word(inode)==item.Parent && Word(inode,8)==item.Id &&
                    Word(inode,16)==item.Created && Word(inode,24)==item.Modified &&
                    Word(inode,32)==item.Changed && Word(inode,40)==item.Accessed &&
                    (Word(name.Key)&Mask)==item.Parent && Word(name.Value,8)==item.Created &&
                    Encoding.UTF8.GetString(name.Key[12..^1])==item.Name,"inode and directory record");
                if(item.Length==0)
                {
                    Require(!c.DataStarts.ContainsKey(item.Id),"no empty or folder extent");
                    continue;
                }
                var file=Value(c,8,item.Id);
                var physical=c.Extents[index];
                var extent=state.Extents[index++];
                long pages=(item.Length+B-1)/B;
                Require(Value(c,6,item.Id).AsSpan().SequenceEqual(new byte[]{1,0,0,0}) &&
                    (long)Word(inode,inode.Length-40)==item.Length && (long)Word(file)==pages*B &&
                    Word(file,8)==(ulong)next && c.DataStarts[item.Id]==(ulong)next &&
                    (Word(physical.Key)&Mask)==(ulong)next && Word(physical.Value,8)==item.Id &&
                    (Word(physical.Value)&Mask)==(ulong)pages &&
                    extent.Block==next && extent.Length==item.Length,"data stream and physical owner");
                next+=(int)pages;
            }
            Require(c.DataBlocks==(ulong)(next-start) && c.Extents.Length==index && state.Extents.Count==index &&
                next+state.Items.Count+16<=start+layout.VolumeWidth,"volume quota and extent coverage");
            Require(ImageTree.Plan(ImageTreeKind.Catalog,c.Records).PageCount>0 &&
                ImageTree.Plan(ImageTreeKind.ExtentRef,c.Extents).PageCount>0,"valid tree key order");
        }

        internal static void Identity()
        {
            var empty=Make(2,null);
            Require(empty.RootChanged==T && empty.NextObjectId==16,"empty initial state");
            Verify(L,empty);
            var folder=Dir(300,2,"first");
            var body=File(18,300,"报告",B+17);
            var other=File(101,2,"second",1);
            ChunkItem[] input=[folder,other,body];
            var a=Make(3,empty,input);
            input[0]=body;
            Require(a.NextObjectId==301 && a.RootChanged==T+3 && a.Items[2].Name=="first","sparse IDs and copied input");
            Verify(L,a);
            var b=Make(4,a,other,body with {Name="新名",Length=2*B,Modified=T+4},folder,File(302,300,"empty",0));
            Require(b.NextObjectId==303 && b.RootChanged==a.RootChanged,"inside changes keep root time");
            Verify(L,b);
            var c=Make(5,b,body with{Parent=2},folder with{Name="second"});
            Require(c.RootChanged==T+5 && c.NextObjectId==303,"root changes and retired high ID");
            Verify(L,c);
            var d=Make(6,c,File(303,2,"file",0));
            var e=Make(7,d);
            var f=Make(8,e,Dir(310,2,"last"));
            Require(f.NextObjectId==311 && L.VolumeStart(f.Xid)==L.VolumeStart(2),"slot reuse retains ID high water");
            Verify(L,f);
            Verify(L,a);
            foreach(ulong retired in new ulong[]{16,18,101,300,301,302,303,309})
                Reject<InvalidDataException>(()=>Make(9,f,Dir(retired,2,"retired")),"deleted or skipped ID");
            Reject<InvalidDataException>(()=>Make(9,f,File(310,2,"last",0)),"cannot change directory type");
            var end=Make(9,f,File(Mask-1,2,"edge",1));
            Require(end.NextObjectId==Mask,"maximum stable ID");
            Verify(L,end);
        }

        internal static void Bounds()
        {
            foreach(int mib in new[]{192,512,1024,4096,16384,65536})
            {
                var layout=ChunkLayout.For(mib);
                long exact=(long)(layout.VolumeWidth-16-3)*B;
                ChunkCatalog Bound(long size)=>ChunkCatalog.Build(layout,2,T,T,null,
                    [Dir(30,2,"dir"),File(17,30,"empty",0),File(50,30,"full",size)]);
                var full=Bound(exact);
                Verify(layout,full);
                Require(Bound(exact-B+1).Catalog.DataBlocks==full.Catalog.DataBlocks,"partial page charged");
                Reject<InvalidDataException>(()=>Bound(exact+1),"slot overrun by one byte");
            }
            var nested=Enumerable.Range(0,33).Select(i=>Dir((ulong)i+16,i==0?2:(ulong)i+15,"level")).ToArray();
            Require(Make(2,null,nested[..32]).Items.Count==32,"maximum depth");
            Reject<InvalidDataException>(()=>Make(2,null,nested),"depth 33");
            var many=Enumerable.Range(0,1536).Select(i=>i%32==0?Dir((ulong)i+16,2,"dir"+i):
                File((ulong)i+16,(ulong)(i/32)*32+16,"leaf"+(i%32),1)).Reverse().ToArray();
            var max=Make(2,null,many);
            Require(max.Items.Count==1536 && max.Extents.Count==1488 &&
                ImageTree.Plan(ImageTreeKind.Catalog,max.Catalog.Records).PageCount>1,"maximum entry count");
            Reject<InvalidDataException>(()=>Make(2,null,[..many,Dir(1552,2,"over")]),"entry count bound");
        }

        internal static void Streaming()
        {
            var layout=ChunkLayout.For(65536);
            ChunkCatalog? state=null;
            for(int xid=2;xid<=6;xid++)state=ChunkCatalog.Build(layout,xid,T,T,state,[]);
            const long length=(4L<<30)+53;
            int calls=0;
            long seen=-1;
            int Read(long offset,Span<byte> dest)
            {
                calls++;
                seen=offset;
                dest.Fill(0x6d);
                return dest.Length;
            }
            long before=GC.GetAllocatedBytesForCurrentThread();
            var plan=ChunkCatalog.Build(layout,7,T,T+10,state,
                [File(80,2,"next",19),File(23,2,"large",length) with{Read=Read}]);
            long allocation=GC.GetAllocatedBytesForCurrentThread()-before;
            Require(calls==0 && allocation<(1<<20) && plan.Extents[0].Length==length,"stream planning without loading bodies");
            Verify(layout,plan);
            var id=LabCycleOrigin.Fixture(4);
            using var root=ChunkPageView.Blank(layout.MiB,id.Container,id.Volume,id.Label,T);
            using var image=root.Overlay(new Dictionary<int,byte[]>(),plan.Extents);
            long at=layout.Offset(layout.VolumeStart(7));
            var actual=new byte[B+51];
            image.Read(at+length-104,actual);
            Require(at>int.MaxValue && calls==1 && seen==length-104 &&
                !actual.AsSpan(0,104).ContainsAnyExcept((byte)0x6d) &&
                !actual.AsSpan(104).ContainsAnyExcept((byte)0),"high stream offset and zero tail");
            Reject<IOException>(()=>image.Page(plan.Extents[1].Block),"provider called lazily");
            Require(image.Failed && !root.Failed,"provider failure isolated");
            Console.WriteLine($"CHUNKCAT  length={length} slot={at} allocated={allocation} reads={calls}");
        }

        internal static void Invalid()
        {
            var previous=Make(2,null,File(16,2,"a",1));
            Reject<InvalidDataException>(()=>Make(2,previous),"same XID");
            Reject<InvalidDataException>(()=>Make(4,previous),"skipped XID");
            Reject<InvalidDataException>(()=>Make(3,null),"missing prior");
            Reject<InvalidDataException>(()=>ChunkCatalog.Build(ChunkLayout.For(512),3,T,T+4,previous,[]),"profile");
            Reject<InvalidDataException>(()=>ChunkCatalog.Build(L,3,T+1,T+4,previous,[]),"birth time");
            Reject<InvalidDataException>(()=>ChunkCatalog.Build(L,3,T,T+1,previous,[]),"backdating");
            Reject<InvalidDataException>(()=>ChunkCatalog.Build(L,2,T,long.MaxValue,null,[]),"time overflow");
            var folder=Dir(16,2,"valid");
            Require(Make(2,null,folder with{Name=new string('字',120)}).Items.Count==1,"120 UTF-16 units");
            foreach(var bad in new ChunkItem[][]{
                [null!],[folder,folder],[folder with{Id=15}],[folder with{Id=Mask}],
                [folder with{Parent=16}],[folder with{Parent=17},Dir(17,16,"cycle")],
                [File(16,2,"regular",0),Dir(17,16,"child")],[folder with{Parent=27}],
                [folder,Dir(17,2,"VALID")],[folder with{Name="e\u0301"}],[folder with{Name="NUL.txt"}],
                [folder with{Name=new string('x',121)}],[folder with{Created=0}],[folder with{Accessed=ulong.MaxValue}],
                [folder with{Length=1}],[File(16,2,"bad",-1)],[File(16,2,"huge",long.MaxValue)],
                [Dir(16,2,"13976149490633136"),Dir(17,2,"30014987371679333")]})
                Reject<InvalidDataException>(()=>Make(2,null,bad),"invalid catalog item or relation");
        }
    }
}
