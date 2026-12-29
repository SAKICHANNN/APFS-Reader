using Apfs.Core;
namespace Apfs.Tests;

internal static class Probe
{
    public static void Snapshots(string filename)
    {
        var watch=System.Diagnostics.Stopwatch.StartNew();
        using var source=new ImageSource(filename);
        var container=new Container(source);
        var selection=container.OpenBest();
        var volume=selection.Volumes.Single();
        var snapshots=selection.GetSnapshots(volume);
        if(snapshots.Count!=512)throw new Exception("Unexpected number of snapshots");
        var live=selection.Read(volume);
        if(live.Find("file")!=null || live.Log.Partial)throw new Exception("Live tree mismatch");
        int count=0;
        foreach(var snap in snapshots.Reverse())
        {
            var cat=selection.Read(snap);
            var e=cat.Find("file")??throw new Exception($"Missing file {snap.Name}");
            if(e.Length>100)throw new Exception("Unexpected file length");
            byte[] data=new byte[e.Length];
            cat.Read(e,0,data);
            if(snap.Name!=$"Snapshot {count}" || System.Text.Encoding.UTF8.GetString(data)!=$"Snapshot {count}\n" ||
                cat.Log.Partial || cat.Snapshot!=snap || cat.Volume.Xid!=snap.Xid)
                throw new Exception($"Wrong snapshot {count} "+string.Join(" / ",cat.Log.Notices));
            count++;
        }
        Console.WriteLine($"Verified current tree plus {count} named snapshots in {watch.Elapsed}.");
    }
    public static void Inspect(string filename)
    {
        Console.WriteLine("-- "+Path.GetFileName(filename));
        using var img=new ImageSource(filename);
        foreach(var p in DiskLayout.Read(img))
        {
            using var slice=p.Open(img);
            var volume=new Container(slice);
            Console.WriteLine($"checkpoints {volume.Checkpoints.Count} latest {volume.Latest.Xid}");
            foreach(var line in volume.Log.Notices)Console.WriteLine(line);
            foreach(var c in volume.Checkpoints.Take(4))
            {
                try
                {
                    var s=volume.Inspect(c);
                    foreach(var line in s.Log.Notices)Console.WriteLine(line);
                    foreach(var v in s.Volumes)
                    {
                        Console.WriteLine($"V {c.Xid} x{v.Xid} id{v.Id} {v.Name} files {v.FileCount} snapshots {v.Snapshots} {v.Unsupported}");
                        var tree=s.Read(v);
                        Console.WriteLine(tree.Stats);
                        foreach(var line in tree.Log.Notices)Console.WriteLine(line);
                        foreach(var e in tree.Root.Descendants().Take(70))
                        {
                            string hash="";
                            if(e.Readable && e.Length<=16*1024*1024)
                            {
                                try {hash=tree.ComputeHash(e)[..12];}
                                catch(Exception ex){hash=ex.Message;}
                            }
                            Console.WriteLine($" {e.Path} {e.Kind} {e.Length} {e.Status} {hash}");
                        }
                    }
                    if(s.Volumes.Count!=0)break;
                }
                catch(Exception e){Console.WriteLine(e.Message+" "+e.StackTrace?.Split('\n').Take(2).Last());}
            }
        }
    }
}
