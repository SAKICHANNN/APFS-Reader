using Apfs.Core;
using Apfs.Reader;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Element=System.Windows.Automation.AutomationElement;

namespace Apfs.DesktopTests;

internal sealed partial class CenterExternal
{
    // The Python parent pins both executables, the package and test directories,
    // the seed, and the actual host process. Only the parent owns failure cleanup.
    static void ImageProbe(string[] args)
    {
        Check(args.Length==12,"expected package, run, letter, session, host, serial, volume, container, seed, generation and bytes");
        string runner=Environment.ProcessPath!;
        string project=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..",".."));
        string package=args[1],releases=Path.Combine(project,"artifacts","releases")+Path.DirectorySeparatorChar;
        Check(new[]{"Debug","Release"}.Any(mode=>runner.Equals(Path.Combine(project,"checks","bin",mode,
            "net10.0-windows","Apfs.DesktopTests.exe"),StringComparison.OrdinalIgnoreCase)) &&
            package.StartsWith(releases,StringComparison.OrdinalIgnoreCase) && Path.GetFullPath(package)==package &&
            package[releases.Length..].Split('\\') is [var tag,var product] && tag.Length!=0 &&
            product.StartsWith("APFS Reader ",StringComparison.Ordinal) &&
            !package.AsSpan(2).ContainsAny(':','/') &&
            package[3..].Split('\\').All(p=>!p.EndsWith('.') && !p.EndsWith(' ')),"expected local project builds");
        Guid run=Guid.ParseExact(args[2],"N");
        string dir=Path.Combine(project,"artifacts","scratch","fresh-apfs-"+run.ToString("N"));
        Check(run!=Guid.Empty && dir.Equals(Environment.CurrentDirectory,StringComparison.OrdinalIgnoreCase),
            "expected the parent's private scratch directory");
        var probe=new CenterExternal(package);
        probe.ImageRun(args,dir,run);
    }

    static string HashFile(string path,long length)
    {
        using var source=new ImageSource(path);
        Check(length is >0 and <=67108864 && source.Length==length,"unexpected synthetic file size");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[65536];
        for(long at=0;at<length;at+=buffer.Length)
        {
            var part=buffer.AsSpan(0,(int)Math.Min(buffer.Length,length-at));
            source.Read(at,part);
            hash.AppendData(part);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    static void Absent(string target)
    {
        try{File.GetAttributes(target);}
        catch(FileNotFoundException){return;}
        throw new IOException("expected an unused image target");
    }

    void ImageRun(string[] args,string dir,Guid run)
    {
        const int size=4<<20;
        char letter=args[3].Single();
        Guid session=Guid.ParseExact(args[4],"D"),volume=Guid.ParseExact(args[7],"D"),container=Guid.ParseExact(args[8],"D");
        int pid=int.Parse(args[5],CultureInfo.InvariantCulture);
        uint serial=uint.Parse(args[6],CultureInfo.InvariantCulture);
        string hash=args[9],label="Fresh-"+run.ToString("N")[..20];
        long generation=long.Parse(args[10],CultureInfo.InvariantCulture),bytes=long.Parse(args[11],CultureInfo.InvariantCulture);
        string seed=Path.Combine(dir,"seed.apfs"),work=Path.Combine(dir,"first.apfswork"),target=Path.Combine(dir,"first.apfs");
        Check(Letters.Contains(letter) && session!=Guid.Empty && volume!=Guid.Empty && container!=Guid.Empty &&
            container!=volume && pid>0 && serial>0 && generation>0 && bytes is >4096 and <=67108864 &&
            hash.Length==64 && HashFile(seed,size)==hash,"unverified synthetic inputs");
        using var source=new ImageSource(seed);
        var blank=new Container(source);
        var selection=blank.OpenBest();
        var initial=selection.Read(selection.Volumes.Single());
        Check(blank.Uuid==container && blank.Latest.Xid==1 && initial.Volume.Uuid==volume &&
            initial.Volume.Name==label && initial.Root.Children.Count==0 && selection.CheckSpace(initial).Consistent,
            "not the private blank source");

        DriveStatus StatusNow()
        {
            using var list=JsonDocument.Parse(Command(cli,"drives","--json","--quiet"));
            var root=list.RootElement;
            Check(root.GetProperty("type").GetString()=="drives","invalid manager inventory");
            var s=root.GetProperty("drives").Deserialize<DriveStatus[]>(Json)!
                .Single(row=>row.SessionId==session || row.Letter==letter || row.HostPid==pid);
            Check(s.SessionId==session && s.Letter==letter && s.HostPid==pid && s.VolumeSerialNumber==serial &&
                s is {SourceKind:"image",SourceName:"seed.apfs",WorkspaceName:"first.apfswork",ReadOnly:false,
                    ResourceStreams:false,NeedsAttention:false,RecoveredTailBytes:0,ActiveReads:0,OpenReadHandles:0,
                    Errors:0,WorkspaceSha256:null,BytesWritten:>0,Partition:1,Snapshot:null,VolumeXid:1,Checkpoint:1} &&
                s.ContainerId==container && s.VolumeId==volume && s.VolumeName==label && s.Capacity==size &&
                s.WorkspaceGeneration==generation && s.WorkspaceBytes==bytes,"not the exact idle workspace");
            return s;
        }

        var first=StatusNow();
        using var host=Process.GetProcessById(first.HostPid);
        // Retain the exact kernel process before asking the application to
        // close it. ExitCode cannot be looked up by PID after process exit.
        _=host.SafeHandle;
        void VerifyOwner()
        {
            Absent(target);
            var live=StatusNow();
            Check(live.StartedUtc==first.StartedUtc && !host.HasExited &&
                string.Equals(host.MainModule?.FileName,cli,StringComparison.OrdinalIgnoreCase) &&
                HashFile(seed,size)==hash,"workspace host or image changed");
            var fs=new StringBuilder(64);
            Check(!Free(letter) && GetVolumeInformation(live.Root,0,0,out var actual,out _,out var flags,fs,fs.Capacity) &&
                fs.ToString()=="APFS-LOCAL" && actual==serial && (flags&0xc0000)==0,"wrong Windows mapping");
        }
        VerifyOwner();
        string digest;
        int manager;
        using(var window=new Manager(app))
        {
            manager=window.Pid;
            window.Ready();
            digest=window.SaveImage(app,session,target,VerifyOwner);
        }
        Check(host.WaitForExit(5000) && host.ExitCode==0 && Free(letter) &&
            List().All(s=>s.SessionId!=session && s.Letter!=letter),"host or session release unconfirmed");
        Check(HashFile(seed,size)==hash && HashFile(target,size)==digest,"source or saved image digest mismatch");
        string logHash=HashFile(work,bytes);
        using var output=new ImageSource(target);
        var saved=new Container(output);
        var view=saved.OpenBest();
        var catalog=view.Read(view.Volumes.Single());
        Check(saved.Uuid!=container && saved.Latest.Xid==1 && catalog.Volume.Uuid!=volume &&
            catalog.Volume.Name==label && !catalog.NeedsAttention && view.CheckSpace(catalog).Consistent,"invalid saved volume");
        var entries=catalog.Root.Descendants().ToArray();
        Check(entries.Length==6 && entries.All(e=>!e.Renamed && (e.IsFolder || e.Readable && e.VisibleNames==1)),
            "unexpected saved namespace");
        var files=entries.Where(e=>!e.IsFolder).Select(e=>new{e.OriginalPath,Size=e.Length,Sha256=catalog.ComputeHash(e)}).ToArray();
        Check(files.Length==4,"missing saved files");
        var result=new{Path=target,Label=label,Bytes=size,Sha256=digest,ContainerId=saved.Uuid,VolumeId=catalog.Volume.Uuid,
            Files=files.Length,Folders=entries.Length-files.Length,DataBytes=files.Sum(f=>f.Size),WorkspaceSha256=logHash};
        Console.WriteLine("IMAGE "+JsonSerializer.Serialize(new{manager,session,pid,serial,hash,generation,bytes,result,files},Json));
    }

    sealed partial class Manager
    {
        delegate bool WindowCallback(nint handle,nint data);
        [DllImport("user32")] static extern bool EnumThreadWindows(uint thread,WindowCallback visit,nint data);
        [DllImport("user32")] static extern nint GetWindow(nint handle,uint command);
        [DllImport("user32")] static extern bool IsWindowVisible(nint handle);

        public string SaveImage(string app,Guid session,string target,Action verify)
        {
            Check(Bound() && string.Equals(owner.MainModule?.FileName,app,StringComparison.OrdinalIgnoreCase),
                "foreign manager");
            uint thread=GetWindowThreadProcessId(hwnd,out uint managerPid);
            Check(thread!=0 && managerPid==Pid,"lost manager window");
            string id="Save-"+session.ToString("D");
            Until(()=>Find(id)?.Current.IsEnabled==true,"missing save button for the pinned workspace");
            nint dialog=0;
            bool Owned(nint h)=>h!=0 && !owner.HasExited && GetWindowThreadProcessId(h,out uint pid)==thread &&
                pid==Pid && GetWindow(h,4)==hwnd && GetWindowThreadProcessId(hwnd,out uint parent)==thread && parent==pid;
            Element? Dialog()
            {
                if(dialog==0)
                {
                    var found=new List<nint>();
                    // Inspect only visible windows on this exact process thread, directly owned by our manager.
                    EnumThreadWindows(thread,(h,_)=>{if(IsWindowVisible(h) && Owned(h))found.Add(h);return true;},0);
                    foreach(var h in found)
                    {
                        if(!Owned(h))continue;
                        var info=Element.FromHandle(h).Current;
                        if(info.ProcessId!=Pid || info.AutomationId!="ImageDialog")continue;
                        Check(dialog==0,"ambiguous image dialog");
                        dialog=h;
                    }
                }
                if(dialog==0)return null;
                Check(Owned(dialog),"dialog identity lost");
                var window=Element.FromHandle(dialog);
                Check(window.Current.ProcessId==Pid && window.Current.NativeWindowHandle==(int)dialog &&
                    window.Current.AutomationId=="ImageDialog","unexpected owned dialog");
                return window;
            }
            Element? Field(string name,ControlType kind)
            {
                var window=Dialog();
                if(window==null)return null;
                var matches=window.FindAll(TreeScope.Descendants,new PropertyCondition(Element.AutomationIdProperty,name));
                if(matches.Count==0)return null;
                Check(matches.Count==1 && matches[0].Current.ProcessId==Pid && matches[0].Current.ControlType==kind,
                    "ambiguous dialog control "+name);
                return matches[0];
            }
            verify();
            var save=Get(id);
            Check(save.Current.ControlType==ControlType.Button && save.Current.IsEnabled && Bound(),"wrong session action");
            Pattern<InvokePattern>(save,InvokePattern.Pattern).Invoke();
            try
            {
                Until(()=>Field("Destination",ControlType.Edit)?.Current.IsEnabled==true,"missing editable destination");
                ValuePattern Value(string name)=>Pattern<ValuePattern>(Field(name,ControlType.Edit)!,ValuePattern.Pattern);
                var path=Value("Destination");
                Check(!path.Current.IsReadOnly && Owned(dialog),"destination is locked");
                path.SetValue(target);
                Until(()=>Value("Destination").Current.Value==target && Field("Apply",ControlType.Button)?.Current.IsEnabled==true,
                    "destination did not round-trip");
                verify();
                var apply=Field("Apply",ControlType.Button)!;
                Check(apply.Current.IsEnabled && Value("Destination").Current.Value==target && Owned(dialog),"destination changed");
                Pattern<InvokePattern>(apply,InvokePattern.Pattern).Invoke();
                string digest="";
                Until(()=>
                {
                    if(Field("Digest",ControlType.Edit) is not {} box || !box.Current.IsEnabled)return false;
                    var text=Pattern<ValuePattern>(box,ValuePattern.Pattern).Current;
                    digest=text.Value;
                    return text.IsReadOnly && digest.Length==64 && digest.All(char.IsAsciiHexDigit) &&
                        Field("Apply",ControlType.Button)?.Current.IsEnabled==true;
                },"no verified image digest in the result dialog",90000);
                return digest.ToUpperInvariant();
            }
            finally
            {
                if(Owned(dialog))
                {
                    Check(Dialog()!=null && PostMessage(dialog,0x10,0,0),"cannot close the owned dialog");
                    Until(()=>!Owned(dialog) && Bound() && Get("RefreshList").Current.IsEnabled,"manager still busy",30000);
                }
            }
        }
    }
}
