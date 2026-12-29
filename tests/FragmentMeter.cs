using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // The original test partition and every bridge reply are memory-only.
    // Windows sees no device handle, volume discovery or manager here.
    public static void FragmentMeter()
    {
        const int block=4096,bytes=16*block,repeats=12;
        byte[] image=File.ReadAllBytes(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        const string origin="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        Require(Hash(image)==origin,"pinned fixture only");
        using var power=DevicePower.ForCheck(out _);
        using var channel=new SessionChannel(image);
        using var raw=PartitionSource.ForPowerCheck(channel,MockDevice(),power);
        using var output=new MemoryStream();
        using var view=VerifiedSlice.OpenIndexed(raw,image.Length,output,FixtureBinding,origin);
        var selection=new Container(view).OpenBest();
        var catalog=selection.Read(selection.Volumes.Single());
        Require(selection.CheckSpace(catalog).Consistent && !catalog.NeedsAttention,"reviewed sample");
        string dir=PrivatePartitionFolder();
        using var journal=new WorkspaceLog(new FileStream(Path.Combine(dir,"fragment.apfswork"),FileMode.CreateNew,
            FileAccess.ReadWrite,FileShare.None),origin,true);
        var tree=new WorkspaceTree(catalog,journal,()=>1L<<30);
        var control=new Container(new BufferSource(image)).OpenBest();
        var reference=control.Read(control.Volumes.Single());
        foreach(string name in new[]{"分段数据.bin","稀疏数据.bin"})
        {
            string path=@"\读取测试\"+name;
            byte[] want=Contents(reference,path);
            var node=tree.Find(path)!;
            var dest=new byte[want.Length];
            catalog.Verify(true);
            int before=channel.Requests;
            Require(tree.Read(node,0,dest)==dest.Length && want.SequenceEqual(dest),"APFS content from workspace");
            Console.WriteLine($"FILE  {name} {channel.Requests-before} {Hash(dest)}");
        }

        // Copy the same synthetic 64 KiB payload into different layouts
        // in separate memory. No writes to image or the held source.
        var input=new byte[image.Length];
        var payload=new byte[bytes];
        new Random(958).NextBytes(payload);
        var layouts=new Dictionary<string,ExtentData>();
        foreach(var shape in new[]{"linear","cluster","pair","alternate"})
        {
            var runs=new List<Run>();
            for(int i=0;i<16;i++)
            {
                int p=shape switch
                {
                    "linear"=>1+i,
                    "cluster"=>80+(i*7)%16*2,
                    "pair"=>160+(i*5)%16*2+256*(i/8),
                    _=>32+i*2+256*(i%2)
                };
                runs.Add(new(i*block,p*block,block));
                payload.AsSpan(i*block,block).CopyTo(input.AsSpan(p*block,block));
            }
            layouts.Add(shape,new(runs,bytes,input.Length,block));
        }
        using var synthetic=DevicePower.ForCheck(out _);
        using var stream=new SessionChannel(input);
        using var source=PartitionSource.ForPowerCheck(stream,MockDevice(),synthetic);
        using var buffer=new MemoryStream();
        using var verified=VerifiedSlice.OpenIndexed(source,input.Length,buffer,FixtureBinding);
        var data=new byte[bytes];
        Console.WriteLine("PAYLOAD  "+Hash(payload));
        for(int pass=-1;pass<4;pass++)
        foreach(string shape in pass%2==0?layouts.Keys.AsEnumerable():layouts.Keys.Reverse())
        {
            var layout=layouts[shape];
            int reads=stream.Requests;
            long start=Stopwatch.GetTimestamp();
            int loops=pass<0?1:repeats;
            for(int i=0;i<loops;i++)
            {
                data.AsSpan().Fill(143);
                layout.Read(verified,0,data);
                Require(payload.AsSpan().SequenceEqual(data),"exact address and payload");
            }
            double elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            int needed=shape is "linear" or "cluster"?1:2;
            Require(stream.Requests-reads==loops*needed,"no duplicate auth block within one compact read, no reuse across reads");
            if(pass>=0)Console.WriteLine(FormattableString.Invariant(
                $"READ  {pass} {shape} {loops} {stream.Requests-reads} {elapsed:F4}"));
        }
        Require(Hash(image)==origin && journal.Generation==0,"immutable original and no local write");
        Console.WriteLine("PASS  mapped APFS files and paired synthetic layouts over the ordered channel");
    }
}
