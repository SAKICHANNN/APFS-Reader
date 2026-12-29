using Apfs.Core;
using Apfs.Reader;
using static Apfs.Reader.NativePreparationStep;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static async Task NativeOpeningTests(string root)
    {
        int before=count;
        static (NativePreparationStep Step,int Percent) Decode(string message)
        {
            Require(NativeVolumes.TryReadPreparation(message,out var step,out int percent),"recognized pass");
            return (step,percent);
        }
        foreach(var step in Enum.GetValues<NativePreparationStep>())
        {
            foreach(int percent in Enumerable.Range(0,101))
            {
                var lines=new List<string>();
                var meter=new NativeVolumes.PreparationMeter(lines.Add);
                meter.Report(step,percent,100);
                meter.Report(step,percent,100);
                meter.Report(step,0,100);
                Require(lines.Count==1 && Decode(lines.Single())==(step,percent),"exact phase and percentage");
            }
        }
        const string prefix="正在写入空白底本  ·  ";
        foreach(var bad in new string?[]{null,"","100%","正在完成  ·  100%",prefix+"00%",prefix+"+1%",
            prefix+"1.0%",prefix+"-1%",prefix+"101%",prefix+"1 %",prefix+"١%",prefix+"１%",
            prefix+"100% ",prefix+"0%\n",prefix+"1\0%","x"+prefix+"0%",new('x',129)})
            Require(!NativeVolumes.TryReadPreparation(bad,out _,out _),"never guess at a phase");

        var invalid=new NativeVolumes.PreparationMeter(_=>throw new Exception("unexpected progress"));
        invalid.Report(ReadingImage,0,0);
        invalid.Report(ReadingImage,-1,10);
        invalid.Report(ReadingImage,12,10);
        invalid.Source(false).Report(new("读取镜像文件",1,1));
        invalid.Source(true).Report(ScanProgress.Fraction("other",1));
        invalid.Readback().Report(ScanProgress.Fraction("回读新镜像并核对 SHA-256",0));
        invalid.Readback().Report(new("回读新镜像并核对 SHA-256",1));

        invalid.DeviceIndex().Report(new(VerifiedSlice.IndexProgress,1,1));
        invalid.DeviceIndex().Report(new("unrelated",1,1){PartitionStage=PartitionScanStage.CheckIndex});
        invalid.DeviceIndex().Report(new(VerifiedSlice.IndexProgress,1,1){PartitionStage=PartitionScanStage.FirstRead});
        invalid.Readback().Report(new("回读新镜像并核对 SHA-256",1,1){PartitionStage=PartitionScanStage.CheckIndex});

        var seed=new SeedMessages();
        string dir=Path.Combine(root,"scratch","opening-"+Guid.NewGuid().ToString("N"));
        using var folder=new InputPath(Directory.CreateDirectory(dir).FullName);
        string file=NativeVolumes.BasePath(Path.Combine(folder.Folder,"example.apfs"));
        var result=NativeImages.CreateSeed(file,4,"Example",default,new NativeVolumes.SeedProgress(seed));
        Require(seed.Items.Select(Decode).SequenceEqual([(WritingStarter,0),(WritingStarter,100),
            (ReadingStarter,0),(ReadingStarter,100)]),"actual starter write and readback");

        var seen=new List<(NativePreparationStep,int)>();
        async Task Receive(string message)
        {
            await Task.Yield();
            seen.Add(Decode(message));
        }
        using(var session=Session.Image(file))
        {
            var view=session.Inspect(session.Layout.Single());
            session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"actual source preflight");
            await NativeVolumes.DuringPreparation(Receive,default,(meter,token)=>
            {
                var first=session.WorkspaceIdentity(token,meter.Source(false));
                var again=session.WorkspaceIdentity(token,meter.Source(true));
                Require(first==again,"unchanged workspace identity");
                Require(session.ImageCheck?.StoredSha256 is {Length:64} stored && result.Sha256.Length==64 &&
                    Convert.FromHexString(stored).SequenceEqual(Convert.FromHexString(result.Sha256)),
                    "identical 32-byte digests for the starter and the opened source");
            });
        }
        Require(seen.SequenceEqual([(CheckingSource,0),(CheckingSource,100),
            (CheckingWorkspace,0),(CheckingWorkspace,100)]),"source and workspace independently checked");
        seen.Clear();
        using(var blank=ChunkVolumeCases.Create(192))
        {
            await NativeVolumes.DuringPreparation(Receive,default,(meter,token)=>
            {
                string original=blank.View.Sha256(token,meter.Track(CheckingLayout));
                string again=blank.View.Sha256(token,meter.Track(ComparingImage));
                Require(original==again,"progress did not affect the hash");
            });
            var groups=seen.GroupBy(p=>p.Item1).ToArray();
            Require(groups.Select(g=>g.Key).SequenceEqual([CheckingLayout,ComparingImage]) &&
                groups.All(g=>g.First().Item2==0 && g.Last().Item2==100 &&
                    g.SequenceEqual(g.Distinct().OrderBy(p=>p.Item2))),"full passes in order");
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>blank.View.Sha256(stop.Token,(at,total)=>
            {
                if(at==total)stop.Cancel();
            }),"last hash callback cannot promote a cancelled pass");
        }

        // A blocked reporter must not hold the session lock or an unbounded backlog.
        using var gate=new ManualResetEventSlim();
        var resumed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values=new List<string>();
        async Task Slow(string text)
        {
            gate.Set();
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            values.Add(text);
        }
        await NativeVolumes.DuringPreparation(Slow,default,(meter,token)=>
        {
            meter.Report(CheckingSource,0,1);
            if(!gate.Wait(TimeSpan.FromSeconds(10),token))throw new TimeoutException();
            for(int i=0;i<1000;i++)meter.Report(i%2==0?WritingImage:ReadingImage,0,1);
            meter.Report(ComparingImage,1,1);
            resumed.SetResult();
        });
        Require(values.Count==33 && Decode(values.First())==(CheckingSource,0) &&
            Decode(values.Last())==(ComparingImage,100),"bounded nonblocking reader with a final drain");

        await CheckOpeningFailures();
        await LocalOpeningTests(folder.Folder);
        Console.WriteLine($"PASS  {count-before} native opening progress checks");
    }

    // Optional NTFS integration test. No drive letter, service or live disk.
    public static async Task NativeOpeningFile()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(root) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local NTFS preparation");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        Require(new DriveInfo(root[..3]).AvailableFreeSpace>(1L<<30),"space for one synthetic stage");
        string dir=Path.Combine(scratch.Folder,"opening-file-"+Guid.NewGuid().ToString("N"));
        using var folder=new InputPath(Directory.CreateDirectory(dir).FullName);
        string target=Path.Combine(folder.Folder,"example.apfs");
        var reports=new List<(NativePreparationStep Step,int Percent)>();
        async Task Report(string text)
        {
            await Task.Yield();
            Require(!File.Exists(target),"a progress update cannot publish the file");
            Require(NativeVolumes.TryReadPreparation(text,out var pass,out int value),"NTFS phase");
            reports.Add((pass,value));
        }
        using var blank=ChunkVolumeCases.Create(192);
        FreshImageFile? file=null;
        ISource? view=null;
        string expected=blank.View.Sha256();
        try
        {
            await NativeVolumes.DuringPreparation(Report,default,(meter,token)=>
                file=FreshImageFile.StartChunks(target,blank,out view,token,meter:meter));
            Require(file!=null && view!=null && !File.Exists(target) && file.Sha256==expected,
                "complete stage remains private");
            var passes=reports.Select(p=>p.Step).Distinct().ToArray();
            Require(passes.SequenceEqual([WritingImage,ReadingImage,ComparingImage]) &&
                reports.SequenceEqual(reports.Distinct().OrderBy(p=>p.Step).ThenBy(p=>p.Percent)),
                "ordered progress from the actual write, reread and hash passes");
            foreach(var pass in passes)
                Require(reports.Contains((pass,0)) && reports.Contains((pass,100)),"start and end of each pass");
            Require(file!.FinishChunks(blank,view!)==expected && !File.Exists(target),"verified before publishing");
            file.CommitChunks(blank,expected);
        }
        finally
        {
            view?.Dispose();
            file?.Dispose();
        }
        using var input=File.OpenRead(target);
        Require(input.Length==192L<<20 &&
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))==expected &&
            Directory.GetFileSystemEntries(dir).Length==1,"one verified final image");
        Console.WriteLine($"PASS  {count-before} NTFS opening checks, {reports.Count} updates, SHA-256 {expected}");
    }

    static async Task CheckOpeningFailures()
    {
        bool started=false,done=false;
        try
        {
            await NativeVolumes.DuringPreparation(_=>Task.CompletedTask,new(true),(_,_)=>started=true);
            throw new Exception("started after cancellation");
        }
        catch(OperationCanceledException){Require(!started,"pre-cancelled opening");}
        try
        {
            await NativeVolumes.DuringPreparation(_=>Task.FromException(new IOException("pipe closed")),
                default,(meter,token)=>
            {
                try
                {
                    meter.Report(WritingImage,0,100);
                    if(!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))throw new TimeoutException();
                    token.ThrowIfCancellationRequested();
                }
                finally{done=token.IsCancellationRequested;}
            });
            throw new Exception("lost progress error");
        }
        catch(IOException error){Require(error.Message=="pipe closed" && done,"stop and join after reporting error");}
        var reports=new List<string>();
        try
        {
            await NativeVolumes.DuringPreparation(s=>{reports.Add(s);return Task.CompletedTask;},default,(meter,_)=>
            {
                meter.Report(ReadingImage,0,1);
                meter.Report(ReadingImage,1,1);
                throw new InvalidDataException("readback mismatch");
            });
            throw new Exception("returned after failed verification");
        }
        catch(InvalidDataException error)
        {
            Require(error.Message=="readback mismatch" && reports.Count==2 &&
                reports[^1].EndsWith("100%",StringComparison.Ordinal),"100 percent does not confirm success");
        }
    }
}
