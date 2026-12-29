using Apfs.Reader;
using Location=Apfs.Reader.WorkspaceFileGuard.FolderLocation;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FolderLocationTests(string root)
    {
        string parent=Directory.CreateDirectory(Path.Combine(root,"scratch","folder-location-"+Guid.NewGuid().ToString("N"))).FullName;
        var id=Guid.NewGuid();
        string path=Location.Candidate(parent,id);
        Require(Path.GetDirectoryName(path)==parent && Path.GetFileName(path)=="APFS Reader "+id.ToString("N"),
            "one generated child under a selected parent");
        foreach(string invalid in new[]{"","relative",@".\relative",@"\\host\share\parent",@"\\?\C:\folder",
            parent+"\\",parent+"/next",parent+":alternate",Path.Combine(parent,"..","one"),
            Path.Combine(parent,"demo.sparsebundle"),Path.Combine(parent,"trail."),Path.Combine(parent,"CON"),
            Path.Combine(parent," leading"),Path.Combine(parent,new string('x',242))})
            Reject<IOException>(()=>Location.Candidate(invalid,id),"ambiguous or nonlocal folder");
        Reject<IOException>(()=>Location.Candidate(parent,Guid.Empty),"missing identity");
        string absent=Path.Combine(parent,"absent");
        Reject<IOException>(()=>new Location(absent,id),"missing parent");
        Require(!Directory.EnumerateFileSystemEntries(parent).Any(),"preflight creates no files or directories");

        var lease=new Location(parent,id);
        using(lease)
        {
            lease.CheckParent();
            lease.RequireVacant();
            Require(lease.MountPoint==path && !Directory.EnumerateFileSystemEntries(parent).Any(),
                "access and identity checked without claiming the path");
            Directory.CreateDirectory(path);
            Reject<IOException>(lease.RequireVacant,"late empty directory");
            lease.CheckParent();
            File.WriteAllBytes(Path.Combine(path,"keep"),[3,8,7]);
            Reject<IOException>(lease.RequireVacant,"late occupied directory");
        }
        lease.Dispose();
        Reject<ObjectDisposedException>(lease.CheckParent,"released lease");
        Reject<ObjectDisposedException>(lease.RequireVacant,"released lease cannot start a host");
        Reject<IOException>(()=>new Location(parent,id),"occupied before reservation");
        Require(File.ReadAllBytes(Path.Combine(path,"keep")).AsSpan().SequenceEqual(new byte[]{3,8,7}),
            "other contents untouched");
        var next=Guid.NewGuid();
        using(var other=new Location(parent,next))
        {
            File.WriteAllBytes(other.MountPoint,[6,4]);
            Reject<IOException>(other.RequireVacant,"late file conflict");
        }
        Require(File.ReadAllBytes(Location.Candidate(parent,next)).AsSpan().SequenceEqual(new byte[]{6,4}) &&
            Directory.EnumerateFileSystemEntries(parent).Count()==2,"release has no path-based cleanup");
        using var sibling=new Location(parent,Guid.NewGuid());
        sibling.RequireVacant();
        Console.WriteLine("PASS  folder reservation, caller rights, both name races and no path deletion");
    }
}
