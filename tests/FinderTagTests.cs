using Apfs.Core;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Generate with python -B tools/finder-tags-fixtures.py. Instrument the
    // logical APFS source so even a read that returns no useful tags is visible.
    internal static void TestFinderTags(string root)
    {
        FinderTagFormats();
        string file=Path.Combine(root,"sample","FinderTags.apfs");
        string clean=Path.Combine(root,"sample","FinderTagsClean.apfs");
        Require(Digest(file)=="70BBCA3D5EEA381D307BD7458F97265C086BA491F6DAB5B53F143B079E34E959" &&
            Digest(clean)=="C5DACB8F9D1399D5B54A1D2D7D056D739A4606B3CE9F93248494310475AEFB16","fixed tag images");
        using var other=new ImageSource(clean);
        var healthy=Open(other);
        Require(!healthy.Partial && healthy.Stats.ReadableFiles==7 && healthy.Stats.Folders==1,"healthy sample");

        using var input=new BufferSource(File.ReadAllBytes(file));
        const int block=4096;
        var reads=new List<(long Offset,int Count)>();
        void Trace(long pos,int length)=>reads.Add((pos,length));
        long[] Payload()=>reads.Where(r=>r.Offset+r.Count>128*block).Select(r=>r.Offset/block).ToArray();
        input.ReadTrace=Trace;
        var catalog=Open(input);
        Require(catalog.Partial && catalog.Log.Count("attribute.layout")==1 && Payload().Length==0,
            "mount-independent indexing fetched no external tags, attachments or file data");
        Entry Find(string path)=>catalog.Find(path)??throw new Exception("Missing sample "+path);
        var chosen=Find("精选.CR3");
        var external=Find("导出.TIF");
        var absent=Find("无标签.JPG");
        var missing=Find("缺少区段.txt");
        reads.Clear();
        Require(FinderTags.HasAttribute(chosen) && FinderTags.HasAttribute(external) && FinderTags.HasAttribute(missing) &&
            !FinderTags.HasAttribute(absent) && !FinderTags.HasAttribute(catalog.Root),"exact ordinal attribute only");
        Require(FinderTags.Read(catalog,absent)==null && FinderTags.Read(catalog,catalog.Root)==null,
            "no FinderInfo or case-insensitive fallback");
        Reject<ArgumentException>(()=>FinderTags.Read(catalog,healthy.Find("无标签.JPG")!),"foreign missing field");
        Reject<ArgumentException>(()=>FinderTags.Read(catalog,healthy.Find("精选.CR3")!),"foreign present field");
        Reject<OperationCanceledException>(()=>FinderTags.Read(catalog,chosen,new(true)),"cancel before I/O");
        Reject<IOException>(()=>FinderTags.Read(catalog,missing),"missing extent is not no tags");
        Reject<NotSupportedException>(()=>FinderTags.Read(catalog,Find("过大.txt")),"reject 64 KiB plus one before reading");
        Reject<InvalidDataException>(()=>FinderTags.Read(catalog,Find("无数据.txt")),"zero-length attribute");
        Require(reads.Count==0,"presence checks, foreign entries and blocked attributes touch no source bytes");

        var tags=FinderTags.Read(catalog,chosen)!;
        FinderTag[] expected=[
            new("精选\n6","精选",FinderTagColor.Red),new("待修\n5","待修",FinderTagColor.Yellow),
            new("北海道 🌊\n4","北海道 🌊",FinderTagColor.Blue),new("归档\n0","归档",FinderTagColor.None),
            new("e\u0301","e\u0301",FinderTagColor.Unspecified),new("蓝色","蓝色",FinderTagColor.Unspecified),
            new("自定义\n9","自定义",FinderTagColor.Unknown)];
        Require(tags.SequenceEqual(expected) && chosen.Resource!=null && chosen.Attributes.Count==4,
            "inline tag names, raw values, combining marks and numeric suffix only");
        long leaf=reads.Single(r=>r.Offset>=29*block).Offset;
        Require(Payload().Length==0 && leaf is >=29*block and <40*block,"single verified metadata leaf");
        reads.Clear();
        Require(FinderTags.Read(catalog,external)!.SequenceEqual(expected) && Payload().SequenceEqual([280L,300L]),
            "XML matches binary and reads only both selected attribute extents");
        reads.Clear();
        var nested=FinderTags.Read(catalog,Find(@"拍摄\样片.NEF"))!;
        Require(nested.Select(t=>t.Name).SequenceEqual(["待选","原片/北",@"..\旁片","待选"]) &&
            nested[0].Color==FinderTagColor.Green && nested[0]==nested[3] && Payload().SequenceEqual([301L]),
            "external binary data preserves duplicates and path-like labels without following them");
        reads.Clear();
        Require(FinderTags.Read(catalog,Find("拍摄"))!.Single()==new FinderTag("胶片\n3","胶片",FinderTagColor.Purple),
            "selected directory");
        Require(FinderTags.Read(catalog,Find("空列表.txt")) is {Count:0},"present empty array");
        var colors=FinderTags.Read(catalog,Find("色码.txt"))!;
        Require(colors.Select(t=>t.Color).SequenceEqual([FinderTagColor.None,FinderTagColor.Gray,FinderTagColor.Green,
            FinderTagColor.Purple,FinderTagColor.Blue,FinderTagColor.Yellow,FinderTagColor.Red,FinderTagColor.Orange]),
            "all observed suffixes");
        foreach(var name in new[]{"损坏","混合类型","异常颜色","异常方向"})
            Reject<InvalidDataException>(()=>FinderTags.Read(catalog,Find(name+".txt")),name);
        Require(!catalog.Faulted && Payload().Length==0,"malformed metadata is a local error");
        Require(FinderTags.Read(catalog,Find("上限.txt"))!.SequenceEqual(expected) &&
            Payload().SequenceEqual(Enumerable.Range(340,16).Select(n=>(long)n)),"inclusive 64 KiB boundary");
        reads.Clear();
        using(var stop=new CancellationTokenSource())
        {
            input.ReadTrace=(p,n)=>{Trace(p,n);if(p==280*block)stop.Cancel();};
            Reject<OperationCanceledException>(()=>FinderTags.Read(catalog,external,stop.Token),"cancel between extents");
            Require(Payload().SequenceEqual([280L]) && !catalog.Faulted,"no read after cancellation");
            input.ReadTrace=Trace;
        }
        catalog.Access.Protect(catalog,new IndexCoverage([300],block,null),catalog.Volume.Xid+1,default);
        reads.Clear();
        Reject<IOException>(()=>FinderTags.Read(catalog,external),"newer index denies the tag stream");
        Require(reads.Count==0 && external.Readable && !catalog.Faulted,"denied tag data never touches a blocked extent");

        // Instrumentation positive control, separate from the tag reads.
        catalog.Read(chosen,0,new byte[1]);
        catalog.Read(chosen,0,new byte[1],chosen.Resource);
        catalog.Read(chosen,0,new byte[1],chosen.Attributes.Single(a=>a.Name=="com.example.notes"));
        Require(Payload().SequenceEqual([130L,260L,261L]),"monitor catches the body, resource and attachment");
        input.ChangeByteForTest((int)leaf+128);
        Reject<IOException>(()=>FinderTags.Read(catalog,chosen),"embedded tag rereads a pinned APFS page");
        Require(catalog.Faulted,"changed source revokes the catalog");
        Reject<IOException>(()=>FinderTags.Read(catalog,absent),"no new result on failed source");
        Console.WriteLine("PASS  selected Finder tags, source boundaries, denied streams, cancellation and stale leaf");
        Console.WriteLine($"PASS  {count:N0} Finder tag checks");
    }

    static void FinderTagFormats()
    {
        static byte[] Xml(string value)=>Encoding.UTF8.GetBytes("<plist version=\"1.0\"><array>"+value+"</array></plist>");
        static byte[] Shared(int count)=>ObjectTable([
            [0xaf,0x11,(byte)(count>>8),(byte)count,..Enumerable.Repeat((byte)1,count)],[0x51,0x4b]]);
        static void Bad(byte[] data)=>Reject<InvalidDataException>(()=>FinderTags.Parse(data),"invalid Finder tag plist");
        Require(FinderTags.Parse(Shared(256)).Count==256,"inclusive tag count and shared values");
        Bad(Shared(257));
        Bad(ObjectTable([[0xd0]]));
        Bad(ObjectTable([[0xa1,0]]));
        Bad(ObjectTable([[0xa1,1],[0xa0]]));
        Bad(ObjectTable([[0xa1,1],[0x51,0]]));
        Reject<NotSupportedException>(()=>FinderTags.Parse("bplist01"u8.ToArray()),"unsupported version");
        Reject<OperationCanceledException>(()=>FinderTags.Parse(Shared(1),new(true)),"cancel before parsing");
        Require(FinderTags.Parse("<plist version=\"1.0\"><array/></plist>"u8.ToArray()).Count==0,"empty XML");
        Require(FinderTags.Parse(Xml("<string>  A &amp; B  &#10;8</string>")).Single() is
            {Raw:"  A & B  \n8",Name:"  A & B  ",Color:FinderTagColor.Unknown},"no trimming or inferred color");
        Require(FinderTags.Parse(Xml("<string>"+new string('a',256)+"</string>")).Single().Name.Length==256,
            "inclusive name size");
        foreach(var value in new[]{"<dict/>","<integer>1</integer>","<string a='x'>x</string>",
            "<string><string>text</string></string>","<string/>","<string></string>","<string> </string>",
            "<string>\n1</string>","<string>a\n1\n2</string>","<string>name\nX</string>",
            "<string>a\n10</string>","<string>one&#x2028;two</string>","<string>tab&#9;x</string>",
            "<string>name</string><true/>","<string>"+new string('x',257)+"</string>",
            string.Concat(Enumerable.Repeat("<string>x</string>",257))})
            Bad(Xml(value));
        foreach(var doc in new[]{"<plist><array/></plist>","<plist version='1.0'><dict/></plist>",
            "<plist version='1.0'><array xmlns='unknown'/></plist>",
            "<plist version='1.0'><array/><array/></plist>","<plist version='1.0'><array/></plist>x",
            "<!DOCTYPE plist [<!ENTITY tag 'hidden'>]><plist version='1.0'><array><string>&tag;</string></array></plist>"})
            Bad(Encoding.UTF8.GetBytes(doc));
        Console.WriteLine("PASS  bounded string arrays, strict XML and binary, unknown colors and raw text");
    }
}
