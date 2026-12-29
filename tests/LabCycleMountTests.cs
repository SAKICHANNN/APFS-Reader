using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Explicit lab entry point only. No CLI image, workspace or drive arguments.
    public static void LabCycleMountTests(string root)=>CycleCases.MountRun(root);
    public static void LiveQueryTests(string root)=>CycleCases.MountRun(root,live:true,queries:true);
    public static void LabLiveMountTests(string root)=>CycleCases.MountRun(root,true);
    public static void LabDispatchTests(string root)
    {
        MountRuntime.Prepare();
        CycleCases.MountRun(root,true,true);
    }

    static partial class CycleCases
    {
        internal static void MountRun(string root,bool live=false,bool dispatch=false,bool queries=false)
        {
            string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
            Require(DriverLabLocation.Allowed(project) &&
                (root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
                    Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
                "local test assembly and local artifacts only");
            using var tools=new InputPath(Path.Combine(project,"tools"));
            using var guard=tools.OpenFile("driver-lab.py",true)!;
            var guardId=WindowsInput.Stamp(guard,false);
            using var script=tools.OpenFile("check-cycle-client.py",true)!;
            using var liveScript=live?tools.OpenFile("check-live-client.py",true)!:null;
            LocalStamp? liveId=liveScript==null?null:WindowsInput.Stamp(liveScript,false);
            using var helper=tools.OpenFile("check-workspace-client.py",true)!;
            var scriptId=WindowsInput.Stamp(script,false);
            var helperId=WindowsInput.Stamp(helper,false);
            using var pin=new InputPath(artifacts);
            string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
            using var scratchPin=new InputPath(scratch);
            Guid run=Guid.NewGuid();
            string folder=Path.Combine(scratch,"fresh-apfs-"+run.ToString("N"));
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create a new private test directory.");
            using var folderPin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            var trial=new CycleDriveRun(folder,run,Path.Combine(tools.Folder,"check-cycle-client.py"));
            if(liveScript!=null)
            {
                trial.LiveRun(dispatch?null:Path.Combine(tools.Folder,"check-live-client.py"),queries);
                Require(WindowsInput.Stamp(liveScript,false)==liveId,"unchanged live client");
            }
            else trial.Run();
            Require(WindowsInput.Stamp(guard,false)==guardId && WindowsInput.Stamp(script,false)==scriptId &&
                WindowsInput.Stamp(helper,false)==helperId,
                "test clients unchanged");
            Console.WriteLine(queries?"PASS  Volume queries completed while all four checkpoint barriers still held":
                dispatch?"PASS  Managed callbacks and verified APFS readback without a mounted drive":
                live?"PASS  In-session Windows flushes and durable verified native checkpoints":
                "PASS  Four workspace edits, native checkpoints and independent read-only drive checks");
        }

        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern uint QueryDosDevice(string name,StringBuilder result,int length);

        sealed partial class CycleDriveRun(string folder,Guid run,string client)
        {
            static readonly Guid ContainerId=new("486AE0B0-B2D4-48AA-8AF0-D0EE84286D7B");
            static readonly Guid VolumeId=new("51FDA764-883D-4E07-8D48-C58482CC29F1");
            static readonly string[] Names=["","seed","created","revised","deleted","rebuilt"];
            const string Pin="identity.txt",Report="report.txt",Data="slice.bin",Again="again.txt";
            const string Initial="initial.txt",Renamed="改名 📝.txt";
            readonly string home="Cycle-"+run.ToString("D");
            string Local(string name)=>Path.Combine(folder,name);
            string Original(string name)=>name==Pin || name==home?"/"+name:"/"+home+"/"+name;

            // The application and this independent model both know the exact
            // payloads. A client report cannot supply expected bytes or IDs.
            Dictionary<string,ulong> NativeIds(int xid)
            {
                if(xid==1)return [];
                Dictionary<string,ulong> ids=new()
                    {{Pin,16},{home,17},{Report,18},{Data,19},{xid==2?Initial:Renamed,20}};
                if(xid!=4)ids.Add(Again,xid==5?22UL:21UL);
                return ids;
            }

            Dictionary<string,byte[]> Payloads(int xid)
            {
                if(xid==1)return [];
                var block=new byte[xid==2?65573:4093];
                for(int i=0;i<block.Length;i++)block[i]=(byte)((i*17+9)%251);
                Dictionary<string,byte[]> files=new()
                {
                    {Pin,Encoding.UTF8.GetBytes($"APFS cycle\n{home}\n")},
                    {Report,Encoding.UTF8.GetBytes($"revision {Math.Min(xid-1,3)}\n{home}\n")},
                    {Data,block},{xid==2?Initial:Renamed,"same\n"u8.ToArray()}
                };
                if(xid!=4)files.Add(Again,xid==5?"rebuilt\n"u8.ToArray():"old\n"u8.ToArray());
                return files;
            }

            Dictionary<string,ulong> WorkspaceIds(WorkspaceTree tree,int xid)=>NativeIds(xid).Keys.ToDictionary(
                name=>name,name=>tree.Find(Original(name).Replace('/','\\'))?.Info.Key ??
                    throw new InvalidDataException("Missing workspace entry "+name));

            void CatalogCheck(Catalog c,int xid,bool historical,ulong? actualXid=null)
            {
                var ids=NativeIds(xid);
                var files=Payloads(xid);
                Require(c.Volume.Uuid==VolumeId && c.Volume.Xid==(actualXid??(ulong)xid) && c.Root.ObjectId==2 &&
                    c.Historical==historical && c.NeedsAttention==historical && !c.Partial && c.VolumeSpace.Consistent &&
                    c.Volume.FileCount==(ulong)files.Count && c.Volume.DirectoryCount==(xid==1?0UL:1UL) &&
                    c.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"native volume and allocation "+xid);
                foreach(var e in c.Root.Descendants())
                {
                    string name=e.OriginalName;
                    Require(ids.Remove(name,out var oid) && e.ObjectId==oid && e.OriginalPath==Original(name) &&
                        e.IsFolder==(name==home) && !e.Renamed && !e.UsesCompression && e.Attributes.Count==0,
                        "exact path, type and preserved inode "+e.OriginalPath);
                    if(!e.IsFolder)
                        Require(files.Remove(name,out var bytes) && e.Readable && e.VisibleNames==1 &&
                            e.Length==bytes.Length && c.ComputeHash(e).Equals(Hash(bytes),StringComparison.OrdinalIgnoreCase),
                            "native bytes "+e.OriginalPath);
                }
                Require(ids.Count==0 && files.Count==0,"all expected objects "+xid);
                c.Verify();
            }

            // Check the whole retained window, not just the NXSB chosen by default.
            void History(ISource source,int xid)
            {
                var box=new Container(source);
                int count=Math.Min(3,xid);
                Require(source.Length==Size && box.Uuid==ContainerId && box.Latest.Xid==(ulong)xid &&
                    box.Checkpoints.Select(cp=>checked((int)cp.Xid)).Order().SequenceEqual(
                        Enumerable.Range(xid-count+1,count)),"exact retained checkpoint window");
                foreach(var cp in box.Checkpoints)
                {
                    var view=box.Inspect(cp);
                    var c=view.Read(view.Volumes.Single());
                    Require(view.CheckSpace(c) is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0},
                        "checkpoint allocation "+cp.Xid);
                    CatalogCheck(c,(int)cp.Xid,cp.Xid!=(ulong)xid);
                }
            }

            void Unchanged(FreshReceipt receipt,int xid)
            {
                using var file=new ImageSource(Local(receipt.Image));
                var bytes=new byte[Size];
                file.Read(0,bytes);
                Require(file.Length==Size && file.SameFile && Hash(bytes)==receipt.SHA256,"immutable "+receipt.Image);
                History(file,xid);
            }

            FreshReceipt Save(byte[] bytes,int xid,string expected)
            {
                string file=Names[xid]+".apfs";
                Require(bytes.Length==Size && Hash(bytes)==expected,"planned complete digest");
                using(var fresh=FreshImageFile.Create(Local(file),Size))
                {
                    fresh.Append(bytes);
                    using(var view=fresh.Seal())
                    {
                        var copy=new byte[Size];
                        view.Read(0,copy);
                        Require(fresh.Sha256==expected && copy.AsSpan().SequenceEqual(bytes),"all sealed bytes");
                        History(view,xid);
                    }
                    fresh.Commit();
                }
                var receipt=new FreshReceipt(file,expected,Payloads(xid).Select(p=>
                    new FreshAppFile(Original(p.Key),p.Value.Length,Hash(p.Value))).ToArray());
                Unchanged(receipt,xid);
                Record(file+".json",JsonSerializer.Serialize(receipt));
                Console.WriteLine(file+"  "+expected);
                return receipt;
            }

            string Open(Session session,FreshReceipt source,int xid)
            {
                var view=session.Inspect(session.Layout.Single());
                var c=session.Read(view.Selection.Volumes.Single());
                Require(view.Partition.Start==0 && view.Partition.Length==Size && view.Container.Uuid==ContainerId &&
                    view.Container.Latest.Xid==(ulong)xid && session.Device==null &&
                    session.CheckSpace() is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0},
                    "fixed raw image and current checkpoint");
                CatalogCheck(c,xid,false);
                string identity=session.WorkspaceIdentity();
                Require(session.ImageCheck is {StoredBytes:Size} check &&
                    check.StoredSha256.Equals(source.SHA256,StringComparison.OrdinalIgnoreCase),"complete source digest");
                return identity;
            }

            void Record(string name,string body)
            {
                using var file=new FileStream(Local(name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                file.Write(Encoding.UTF8.GetBytes(body));
                file.Flush(true);
            }

            static string Mapping(char letter)
            {
                var name=new StringBuilder(32768);
                if(QueryDosDevice(letter+":",name,name.Capacity)==0 ||
                    !name.ToString().StartsWith(@"\Device\",StringComparison.Ordinal) || name.ToString().Count(c=>c=='\\')!=2)
                    throw new IOException("Not a direct local mapping.");
                return name.ToString();
            }

            // A one-shot private pipe ties the permit to the process we started.
            // No edit until the client reports the pinned root and old contents
            // and the host rechecks its own pending mount.
            Dictionary<string,ulong> Client(int phase,FreshReceipt source,char letter,uint serial,
                Dictionary<string,ulong> ids,Action check,Action? activate)
            {
                bool readOnly=activate==null;
                string tag=Names[phase]+(readOnly?"-native":"-local");
                check();
                string device=Mapping(letter);
                string nonce=Guid.NewGuid().ToString("D");
                using var host=Process.GetCurrentProcess();
                var info=new ProcessStartInfo("python.exe")
                {
                    UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=folder,
                    RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                    StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,
                    StandardErrorEncoding=Encoding.UTF8,ArgumentList={"-I","-B","-X","utf8",client}
                };
                using var child=Process.Start(info)!;
                var error=child.StandardError.ReadToEndAsync();
                var binding=JsonSerializer.SerializeToElement(new
                {
                    pid=child.Id,host=host.Id,started=host.StartTime.ToFileTimeUtc(),exe=Environment.ProcessPath,
                    nonce,run,readOnly,phase,xid=readOnly?phase:phase-1,letter,serial,device,ids,
                    container=ContainerId,volume=VolumeId,image=source.SHA256
                });
                string body="";
                try
                {
                    child.StandardInput.WriteLine(binding.GetRawText());
                    var ready=child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
                    Require(ready==nonce && !child.HasExited && Mapping(letter)==device,"bound child ready "+tag);
                    check();
                    activate?.Invoke();
                    child.StandardInput.WriteLine(nonce);
                    child.StandardInput.Close();
                    body=child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
                    if(!child.WaitForExit(10000) || child.ExitCode!=0)throw new IOException("Cycle client failed: "+tag);
                }
                finally
                {
                    child.StandardInput.Close();
                    Record(tag+".json",body);
                    if(child.WaitForExit(5000) && error.Wait(5000))
                    {
                        Record(tag+".stderr",error.Result);
                        if(error.Result.Length>0)Console.Error.WriteLine(error.Result);
                    }
                }
                check();
                Require(Mapping(letter)==device,"unchanged drive mapping "+tag);
                using var json=JsonDocument.Parse(body);
                var row=json.RootElement;
                var hashes=Payloads(phase).ToDictionary(p=>p.Key,p=>Hash(p.Value));
                Require(JsonElement.DeepEquals(row.GetProperty("binding"),binding) &&
                    JsonElement.DeepEquals(row.GetProperty("files"),JsonSerializer.SerializeToElement(hashes)),
                    "child, process, serial, run, source and payloads "+tag);
                return row.GetProperty("ids").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetUInt64());
            }

            static void Released(char letter)=>
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),10000),"our mounted drive was released");

            static void CheckIds(Dictionary<string,ulong> actual,Dictionary<string,ulong> expected)=>
                Require(actual.Count==expected.Count && expected.All(p=>actual.GetValueOrDefault(p.Key)==p.Value),
                    "client saw the exact set of mounted object IDs");

            LabCycle Edit(LabCycle? previous,FreshReceipt source,int phase)
            {
                using var session=Session.Image(Local(source.Image));
                string identity=Open(session,source,phase-1);
                string name=Names[phase];
                using var guard=WorkspaceFileGuard.Open(Local(name+".apfswork"),true);
                using var log=new WorkspaceLog(guard.Stream,identity,true);
                log.StartFingerprint();
                var tree=new WorkspaceTree(session.Catalog!,log,guard.AvailableBytes);
                Require(tree.Generation==0 && log.RecoveredTailBytes==0,"new empty workspace");
                var before=WorkspaceIds(tree,phase-1);
                var letter="TUVWXYZ".First(DriveLetters.Free);
                long generation;
                Dictionary<string,ulong> observed;
                try
                {
                    using var drive=WorkspaceMount.Start(tree,letter,pending:true);
                    observed=Client(phase,source,letter,drive.Serial,before,drive.Check,()=>
                    {
                        Require(tree.Generation==0 && drive.Counters.Writes==0,"pending workspace unchanged");
                        drive.Activate();
                    });
                    Require(SpinWait.SpinUntil(drive.TryDrain,10000) &&
                        drive.Counters is {Errors:0,Reads:>0,Writes:>0,BytesWritten:>0},"drained application writes");
                    generation=tree.Generation;
                    Console.WriteLine($"LOCAL  {name} generation {generation}, written {drive.Counters.BytesWritten}");
                }
                finally{Released(letter);}
                Require(generation>0 && generation==tree.Generation && !tree.Failed &&
                    session.WorkspaceIdentity()==identity,"stable source after unmount");
                CheckIds(observed,WorkspaceIds(tree,phase));
                Unchanged(source,phase-1);
                var digest=log.Fingerprint??throw new IOException("No live workspace fingerprint.");
                var receipt=WorkspaceReceipt.Capture(log,guard.Stream,identity,digest);
                Require(receipt.Generation==generation && receipt.Sha256==digest,"live and complete log agree");
                var cycle=previous==null?LabWorkspaceCycle.Start(4,session,tree,guard,expected:digest):
                    LabWorkspaceCycle.Advance(previous,session,tree,guard,expected:digest);
                Require(cycle.Generation==phase && cycle.PreviousSha256==source.SHA256 &&
                    cycle.NextObjectId==(phase==5?23UL:22UL) &&
                    receipt==WorkspaceReceipt.Capture(log,guard.Stream,identity,digest),"bound replay and inode counter");
                logs.Add(name,receipt);
                Record(name+".receipt.json",JsonSerializer.Serialize(receipt));
                return cycle;
            }

            void ReadOnly(FreshReceipt image,int phase)
            {
                using var session=Session.Image(Local(image.Image));
                Open(session,image,phase);
                var letter="TUVWXYZ".First(DriveLetters.Free);
                try
                {
                    using var drive=session.Attach(letter);
                    var ids=NativeIds(phase);
                    CheckIds(Client(phase,image,letter,drive.Current.Serial,ids,drive.Check,null),ids);
                    Require(SpinWait.SpinUntil(drive.Counters.TryDrain,10000) &&
                        drive.Counters is {Errors:0,Writes:0,Reads:>0},"independent native drive reads only");
                }
                finally{Released(letter);}
                Unchanged(image,phase);
                Console.WriteLine($"NATIVE  XID {phase}, {image.Files.Length} files");
            }

            readonly Dictionary<string,WorkspaceReceipt> logs=[];
            internal void Run()
            {
                var blank=LabCycle.Start(4,[]).Snapshot(LabCycleStage.Blank);
                var images=new List<FreshReceipt>{Save(blank,1,LabCycle.BlankSha256(4))};
                LabCycle? cycle=null;
                for(int phase=2;phase<=5;phase++)
                {
                    cycle=Edit(cycle,images[^1],phase);
                    var output=Save(cycle.Snapshot(LabCycleStage.Clean),phase,cycle.FinalSha256);
                    images.Add(output);
                    ReadOnly(output,phase);
                }
                for(int i=0;i<images.Count;i++)Unchanged(images[i],i+1);
                foreach(var (name,receipt) in logs)
                {
                    using var pin=WorkspaceFileGuard.Examine(Local(name+".apfswork"));
                    using var log=new WorkspaceLog(pin.Stream,receipt.SourceId,false);
                    Require(receipt==WorkspaceReceipt.Capture(log,pin.Stream,receipt.SourceId,receipt.Sha256),
                        "unmodified exclusive log "+name);
                }
            }
        }
    }
}
