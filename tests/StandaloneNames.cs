using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Public test vectors only. The second pair reverses UTF-8 length
    // order so a comparison of the packed length/hash word cannot pass.
    const string FirstPeer="13976149490633136",LastPeer="30014987371679333";
    const string AlbumPeer="album-HDR-761332.jpg",FilmPeer="🎞️1392355.heic";

    public static void StandaloneNames(Action<FreshImage>? inspect=null)
    {
        int start=count;
        static ImageTreeRecord Row(string name,ulong id=2)=>new(ImageTree.DirectoryKey(id,name),new byte[18]);
        static uint Word(ImageTreeRecord row)=>ReadUInt32LittleEndian(row.Key.AsSpan(8));
        static ImageTree Standard(params ImageTreeRecord[] rows)=>ImageTree.Plan(ImageTreeKind.Catalog,rows);
        static ImageTree Single(params ImageTreeRecord[] rows)=>ImageTree.Plan(ImageTreeKind.Catalog,rows,standalone:true);
        var one=Row(FirstPeer);
        var two=Row(LastPeer);
        var album=Row(AlbumPeer);
        var film=Row(FilmPeer);
        Require(Word(one)>>10==2105497 && Word(two)==Word(one) &&
            Word(album)>>10==3938165 && Word(film)>>10==3938165 && Word(album)>Word(film),
            "equal hashes with and without a length tie");
        Reject<InvalidDataException>(()=>Standard(one,two),"existing transaction policy still rejects a tie");
        Reject<InvalidDataException>(()=>Single(one,one),"identical key");
        Reject<InvalidDataException>(()=>Single(Row("é"),Row("e\u0301")),"canonical aliases");
        Reject<InvalidDataException>(()=>ImageTree.Plan(ImageTreeKind.ExtentRef,[],standalone:true),
            "policy is restricted to standalone catalogs");
        var plan=Single(film,two,album,one);
        bool Correct(ImageTree t)=>t.Records.Select(row=>Convert.ToHexString(row.Key)).SequenceEqual(
            new[]{one,two,album,film}.Select(row=>Convert.ToHexString(row.Key)));
        Require(Correct(plan) && Correct(Single(one,two,album,film)),"stored bytes decide the secondary order");
        var output=plan.Encode(1,[1027]);
        Require(Correct(ImageTree.Decode(ImageTreeKind.Catalog,1027,1,output,standalone:true)),
            "decode a standalone catalog");
        Reject<InvalidDataException>(()=>ImageTree.Decode(ImageTreeKind.Catalog,1027,1,output),
            "a standalone tie cannot silently enter transaction editing");

        static int Payload(ulong id,long offset,Span<byte> dest)
        {
            for(int k=0;k<dest.Length;k++)dest[k]=unchecked((byte)(19*(long)id+offset+k));
            return dest.Length;
        }
        var items=new List<FreshItem>
        {
            NewItem(16,2,FilmPeer,4103),NewItem(17,2,AlbumPeer,4131),
            NewItem(18,2,LastPeer,131),NewItem(19,2,FirstPeer,119),
            NewItem(20,2,"Archive"),NewItem(21,20,FirstPeer,3),NewItem(22,20,LastPeer,13)
        };
        for(int i=0;i<4096;i++)items.Add(NewItem((ulong)(23+i),2,$"frame-{i:D5}.jpg",0));
        var catalog=FreshCatalog.Build(items,512,FreshTime,standalone:true);
        var wide=ImageTree.Plan(ImageTreeKind.Catalog,catalog.Records.Reverse(),standalone:true);
        Require(wide.PageCount>100,"non-trivial catalog");
        var ids=Enumerable.Range(1500,wide.PageCount).Select(x=>(ulong)x).ToArray();
        var records=ImageTree.Decode(ImageTreeKind.Catalog,ids[0],1,wide.Encode(1,ids),standalone:true).Records;
        Require(records.Length==catalog.Records.Length && records.Zip(catalog.Records).All(pair=>
            pair.First.Key.AsSpan().SequenceEqual(pair.Second.Key) && pair.First.Value.AsSpan().SequenceEqual(pair.Second.Value)),
            "all separators and leaf entries survive a split tree");
        using var image=Fresh(16,items,Payload);
        var files=InspectFresh(image);
        Require(files.Root.Descendants().Count()==items.Count,"all files visible in the reader");
        foreach(var item in items.Where(f=>f.Length>0))
        {
            var row=files.Root.Descendants().Single(e=>e.Name==item.Name && e.Parent!.ObjectId==item.Parent);
            var actual=new byte[item.Length];
            var reference=new byte[item.Length];
            files.Read(row,0,actual);
            Payload(item.Id,0,reference);
            Require(row.ObjectId==item.Id && row.Length==item.Length && actual.AsSpan().SequenceEqual(reference),
                "payload retained by parent, spelling and file ID "+item.Name);
        }
        inspect?.Invoke(image);
        Console.WriteLine($"PASS  {count-start} standalone directory checks, {items.Count} entries, {wide.PageCount} catalog pages");
    }
}
