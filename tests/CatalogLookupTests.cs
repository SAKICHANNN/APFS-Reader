using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void CatalogLookupChecks()
    {
        var names=new WinNames();
        var root=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        var dir=new Entry(root,"Photos","Photos",3,EntryKind.Folder,0,null,null,null,null);
        root.Populate([dir]);
        var items=new List<Entry>();
        void Add(string raw,string expected)
        {
            ulong id=(ulong)items.Count+16;
            string name=names.Assign(raw,id);
            Require(name==expected,"unchanged Windows alias");
            items.Add(new Entry(dir,name,raw,id,EntryKind.File,0,null,null,null,"synthetic"));
        }
        Add("IMG.jpg","IMG.jpg");
        Add("img.jpg","img~11.jpg");
        Add("e\u0301.jpg","é.jpg");
        Add("é.jpg","é~13.jpg");
        Add("CON.jpg","_CON.jpg");
        Add("_CON.jpg","_CON~15.jpg");
        Add("LPT¹.txt","_LPT¹.txt");
        Add(". .","~002E~0020~002E");
        Add("a:b\\c?x. ","a~003Ab~005Cc~003Fx~002E~0020");
        Add("x\u202Ey\u2066.z","x~202Ey~2066.z");
        Add("图集 🖼.dng","图集 🖼.dng");
        Add(new string('q',240),new string('q',240));
        Add(new string('q',241),new string('q',237)+"~1c");
        dir.Populate(items);
        using var source=new BufferSource(new byte[4096]);
        var volume=new VolumeHeader(1,1,0,"Lookup",Guid.Empty,(ulong)items.Count,1,0,null,0,2,0,0,null);
        var tree=new Catalog(new Blocks(source,4096,1),volume,new(),root,
            new(0,0,0,items.Count,0,items.Count,0,1,items.Count,0),false,ct=>ct.ThrowIfCancellationRequested(),
            new(true,0,0,0,0,0,0,"synthetic"),DetachedIndex.Empty,[]);

        // Preserve the old string-based lookup as an independent regression oracle.
        void Compare(string path)
        {
            Entry? expected=root;
            foreach(string part in path.Split(['\\','/'],StringSplitOptions.RemoveEmptyEntries))
            {
                if(part is "." or ".." || part.Contains(':') || !expected.IsFolder){expected=null;break;}
                expected=expected.Child(part);
                if(expected==null)break;
            }
            Require(ReferenceEquals(tree.Find(path),expected),"catalog lookup follows Child and ignores empty parts");
        }
        Require(tree.Find(null!)==root,"null selects root");
        foreach(string path in new[]{"","/","\\","//\\//","Photos","Photos//.","Photos/../IMG.jpg",
            "Photos/IMG.jpg//bad","Photos/missing","Photos/IMG.jpg:stream","Photos/\ud800",new string('x',32001)})
            Compare(path);
        foreach(var item in items)
        {
            Require(tree.Find(item.Path)==item,"exact alias maps to the listed entry");
            Compare(item.OriginalPath);
            Compare("//pHoToS/\\/"+item.Name.ToUpperInvariant()+@"\/");
            Compare("photos//"+item.Name.ToLowerInvariant());
        }
        Require(source.Reads==0,"lookup reads no file contents");
    }
}
