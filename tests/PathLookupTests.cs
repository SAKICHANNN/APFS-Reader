using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void PathLookupChecks()
    {
        var root=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        var names=new WinNames();
        var children=new List<Entry>();
        Entry Add(string raw,ulong id,bool folder=false)
        {
            var item=new Entry(root,names.Assign(raw,id),raw,id,folder?EntryKind.Folder:EntryKind.File,0,
                null,null,null,folder?null:"synthetic");
            children.Add(item);
            return item;
        }
        var upper=Add("A.jpg",11);
        var lower=Add("a.jpg",12);
        var suffix=Add(lower.Name,13);
        var device=Add("CON.txt",14);
        Add(device.Name,15);
        var colon=Add("a:b",16);
        Add(colon.Name,17);
        var trailing=Add("end.",18);
        Add(trailing.Name,19);
        Add("é",20);
        Add("e\u0301",21);
        Add("PHOTO",22,true);
        var folder=Add("photo",23,true);
        folder.Populate([new Entry(folder,"Only.jpg","Only.jpg",24,EntryKind.File,0,null,null,null,"synthetic")]);
        var normal=Add("Folder",25,true);
        normal.Populate([new Entry(normal,"Item","Item",26,EntryKind.File,0,null,null,null,"synthetic")]);
        var literal=Add(@"Folder\Item",27);
        Add(@"\Folder",28);
        Add(@"Folder\",29);
        Add(@"\",30);
        var control=Add("x\u202Ey",31);
        Add("Long-"+new string('z',290),32);
        var linked=Add("Link",33);
        Add("link",33); // Two paths to one object must not collapse.
        var unique=Add("Only.txt",34);
        Add("a?b",35);
        root.Populate(children);

        void Check<T>(Func<PathMode,Func<string,T?>> lookup,Func<T,string> path) where T:class
        {
            var auto=lookup(PathMode.Auto);
            var display=lookup(PathMode.Virtual);
            var raw=lookup(PathMode.Original);
            foreach(var item in root.Descendants().Prepend(root))
            {
                Require(path(display(item.Path)!)==item.Path,"exact virtual round trip");
                Require(path(raw(item.OriginalPath)!)==item.Path,"exact original round trip");
            }
            foreach(string p in new[]{upper.Name,"a.JPG",lower.Name,device.Name,colon.Name,trailing.Name,
                "É","e\u0301","photo/Only.jpg",literal.OriginalName,@"\Folder",@"Folder\",@"\",linked.Name})
                Reject<ArgumentException>(()=>auto(p),"ambiguous selection");
            Require(path(raw("a.jpg")!)==lower.Path && path(raw(lower.Name)!)==suffix.Path &&
                display("a.jpg")==null && raw("A.JPG")==null,"case sensitive aliases never guessed");
            Require(path(auto("only.TXT")!)==unique.Path && path(auto("FOLDER/item")!)==@"\Folder\Item" &&
                path(auto("a~003Fb")!)==@"\a~003Fb","unambiguous Windows paths");
            Require(raw(DirectoryIndex.Label(control.OriginalName))==null && raw("Folder/ITEM")==null &&
                path(raw(@"Folder\Item")!)==literal.Path && path(display(@"Folder\Item")!)==@"\Folder\Item",
                "do not decode labels or reinterpret original separators");
            foreach(var bad in new[]{"","..","Folder/./Item","Folder//Item","Only.txt/x","Missing"})
                Require(auto(bad)==null && display(bad)==null && raw(bad)==null,"invalid or absent path");
            Reject<ArgumentException>(()=>auto(new string('x',32001)),"path length limit");
        }
        Check<Entry>(mode=>PathLookup.For(root,mode),e=>e.Path);
        foreach(int version in new[]{1,2})
        {
            if(version==2)unique.IdentityNotice="synthetic";
            var origin=new IndexOrigin("APFS Reader directory",version,DateTime.UtcNow,null,Guid.NewGuid(),"demo",1,
                null,null,false,false,0,0,null,null,null);
            using var stream=new MemoryStream();
            var saved=DirectoryIndex.Write(stream,origin,root);
            stream.Position=0;
            var index=DirectoryIndex.Load(stream,saved.Digest);
            Require(index.Find("a.jpg")?.ObjectId==upper.ObjectId,"internal virtual lookup stays unchanged");
            Check<IndexRow>(mode=>PathLookup.For(index,mode),e=>e.VirtualPath);
        }
        using var cancel=new CancellationTokenSource();
        var cached=PathLookup.For(root,PathMode.Auto,cancel.Token);
        Require(cached("only.txt")==unique,"cached ordinary hit");
        cancel.Cancel();
        Reject<OperationCanceledException>(()=>cached("only.txt"),"cancel between batch selections");

        // One batch may address the same broad folder repeatedly or descend
        // through the full catalog depth. Neither case requires subtree scans.
        var broad=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        var siblings=new List<Entry>();
        for(int i=0;i<8192;i++)
            siblings.Add(new Entry(broad,"a~003A"+i,"a:"+i,(ulong)i+10,EntryKind.File,0,null,null,null,"synthetic"));
        broad.Populate(siblings);
        var many=PathLookup.For(broad,PathMode.Auto);
        var originals=PathLookup.For(broad,PathMode.Original);
        foreach(var sibling in siblings)
            Require(many(sibling.Path)==sibling && originals(sibling.OriginalPath)==sibling,"shared parent");
        var deep=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        var leaf=deep;
        for(int i=0;i<256;i++)
        {
            var next=new Entry(leaf,"d","d",(ulong)i+10,EntryKind.Folder,0,null,null,null,null);
            leaf.Populate([next]);
            leaf=next;
        }
        Require(PathLookup.For(deep,PathMode.Auto)(leaf.Path)==leaf,"full supported depth");
        LongOriginalPathChecks();
        Console.WriteLine("PASS  exact original and virtual paths, collisions, literals, parent names and offline v1/v2");
    }

    static void LongOriginalPathChecks()
    {
        // Long names are shortened independently at every level. The listing
        // can therefore admit a path whose original exceeds the display limit.
        var root=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        var leaf=root;
        string name=new string('A',251)+".jpg";
        for(int i=0;i<126;i++)
        {
            ulong id=(ulong)i+90;
            bool file=i==125;
            var child=new Entry(leaf,new WinNames().Assign(name,id),name,id,file?EntryKind.File:EntryKind.Folder,
                0,null,null,null,file?"synthetic":null);
            leaf.Populate([child]);
            leaf=child;
        }
        string original=leaf.OriginalPath;
        Require(original.Length==32256 && leaf.Path.Length==30366,"original exceeds display budget");
        string atLimit=string.Concat(Enumerable.Repeat("/"+new string('Z',1024),256));

        void Check<T>(Func<PathMode,CancellationToken,Func<string,T?>> lookup,T expected) where T:class
        {
            using var cancel=new CancellationTokenSource();
            var raw=lookup(PathMode.Original,cancel.Token);
            Require(raw(original)==expected && raw(original[1..])==expected,"long exact original round trip");
            Require(raw(original[..^1]+"G")==null,"long original still case-sensitive");
            Require(raw(atLimit)==null,"maximum original length accepted for lookup");
            Reject<ArgumentException>(()=>raw(atLimit+"/"),"over original length budget");
            foreach(var mode in new[]{PathMode.Auto,PathMode.Virtual})
            {
                var display=lookup(mode,cancel.Token);
                Require(display(leaf.Path)==expected,"shortened path still resolves");
                Reject<ArgumentException>(()=>display(original),"display path limit preserved");
            }
            cancel.Cancel();
            Reject<OperationCanceledException>(()=>raw(original),"cancel cached original lookup");
        }
        Check<Entry>((mode,token)=>PathLookup.For(root,mode,token),leaf);
        var origin=new IndexOrigin("APFS Reader directory",1,DateTime.UtcNow,null,Guid.NewGuid(),"demo",1,
            null,null,false,false,0,0,null,null,null);
        using var stream=new MemoryStream();
        var saved=DirectoryIndex.Write(stream,origin,root);
        stream.Position=0;
        var index=DirectoryIndex.Load(stream,saved.Digest);
        var row=index.Find(leaf.Path)!;
        Require(row.OriginalPath==original && row.ObjectId==leaf.ObjectId,"long original retained by index");
        Check<IndexRow>((mode,token)=>PathLookup.For(index,mode,token),row);
    }
}
