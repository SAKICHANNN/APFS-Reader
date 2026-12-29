using Apfs.Core;
using Apfs.Reader;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Element=System.Windows.Automation.AutomationElement;

namespace Apfs.DesktopTests;

internal sealed partial class CenterExternal
{
    // One probe retains the host's kernel handle through both manager windows.
    // The parent supplies no arbitrary file names, session ids or detach targets.
    internal static int RunNative(string[] args)
    {
        try
        {
            Task.Run(()=>
            {
                Check((args is ["--center-native",_,_,_] or ["--center-native",_,_,_,_] or
                    ["--center-native",_,_,_,_,_]) &&
                    Console.IsInputRedirected && Console.IsOutputRedirected,
                    "expected the packaged native-drive test and its private pipes");
                string project=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..",".."));
                string package=args[1],releases=Path.Combine(project,"artifacts","releases")+@"\";
                Check(DriverLabLocation.Allowed(project) &&
                    new[]{"Debug","Release"}.Any(mode=>string.Equals(Environment.ProcessPath,
                        Path.Combine(project,"checks","bin",mode,"net10.0-windows","Apfs.DesktopTests.exe"),
                        StringComparison.OrdinalIgnoreCase)) &&
                    package.StartsWith(releases,StringComparison.OrdinalIgnoreCase) && Path.GetFullPath(package)==package &&
                    package[releases.Length..].Split('\\') is [var tag,var product] && tag.Length!=0 &&
                    product.StartsWith("APFS Reader ",StringComparison.Ordinal) && !package.AsSpan(2).ContainsAny(':','/') &&
                    package[3..].Split('\\').All(p=>!p.EndsWith('.') && !p.EndsWith(' ')),"expected local project builds");
                Guid run=Guid.ParseExact(args[2],"N");
                string dir=Path.Combine(project,"artifacts","scratch","fresh-apfs-"+run.ToString("N"));
                char letter=args[3].Single();
                Check(Letters.Contains(letter) && run!=Guid.Empty &&
                    dir.Equals(Environment.CurrentDirectory,StringComparison.OrdinalIgnoreCase),"unexpected run directory or letter");
                for(var d=new DirectoryInfo(dir);d!=null;d=d.Parent)
                    Check(d.Exists && (d.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Offline))==0,
                        "missing or redirected scratch directory");
                bool whole=args is [_,_,_,_,"--disk-image"];
                string? digest=!whole && args.Length>=5?args[4]:null,key=args.Length==6?args[5]:null;
                string[] contents=digest==null?["events.jsonl"]:
                    ["events.jsonl","first.apfs","first.apfs.apfswork","first.apfs.base.apfs"];
                Check(Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal)
                    .SequenceEqual(contents),"unexpected scratch directory contents");
                if(digest!=null)Check(digest.Length==64 && digest.All(char.IsAsciiHexDigit) &&
                    HashFile(Path.Combine(dir,"first.apfs"),4<<20)==digest,"wrong independently retained digest");
                int? start=null;
                if(key!=null)
                {
                    var prior=NativeVolumes.InspectPrevious(Path.Combine(dir,"first.apfs"),digest!);
                    Check(prior.NeedsHistoryKey && prior.CanContinueWith(key),"wrong private continuation proof");
                    start=prior.Xid;
                }
                new CenterExternal(package).NativeRun(dir,run,letter,digest,key,start,whole);
            }).GetAwaiter().GetResult();
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }

    sealed record NativeIdentity(Guid Session,int Pid,uint Serial,DateTimeOffset Started,Guid Container,Guid Volume,
        Guid NativeContainer,Guid NativeVolume,long Capacity,string Device,string Hash);
    sealed record NativeSnapshot(DriveStatus Drive,NativeIdentity Identity,long Xid,long Generation);

    void NativeRun(string dir,Guid run,char letter,string? previous,string? key,int? startXid,bool whole)
    {
        const int size=4<<20;
        Check(!whole || previous==null && key==null && startXid==null,"only new disk here");
        string name=whole?"native.img":"native.apfs";
        int diskBytes=whole?size+(2<<20):size;
        NativeDiskLayout? disk=null;
        string target=Path.Combine(dir,name),seed=target+".base.apfs",work=target+".apfswork";
        string label="Fresh-"+run.ToString("N")[..20];
        string? original=previous==null?null:Path.Combine(dir,"first.apfs");
        bool history=key!=null;
        string backing=history?original!:seed;
        var before=List();
        int manager=0;
        Process? host=null;
        NativeIdentity? bound=null;
        bool requested=false,released=false;
        void Unused()
        {
            if(original!=null)Check(HashFile(original,size)==previous,"wrong previous version");
            Absent(target);
            Absent(seed);
            Absent(work);
            Check(List().All(s=>s.Letter!=letter) && Free(letter),"selected test letter in use");
        }
        NativeSnapshot Current()
        {
            using var list=JsonDocument.Parse(Command(cli,"drives","--json","--quiet"));
            var root=list.RootElement;
            Check(root.GetProperty("type").GetString()=="drives","invalid inventory");
            var row=root.GetProperty("drives").EnumerateArray().Single(r=>r.GetProperty("letter").GetString()==letter.ToString()
                || bound!=null && (r.GetProperty("sessionId").GetGuid()==bound.Session || r.GetProperty("hostPid").GetInt32()==bound.Pid));
            var s=row.Deserialize<DriveStatus>(Json)!;
            var container=row.GetProperty("nativeContainerId").GetGuid();
            var volume=row.GetProperty("nativeVolumeId").GetGuid();
            var ids=new HashSet<Guid>{container,volume,s.ContainerId,s.VolumeId};
            long capacity=row.GetProperty("nativeCapacityBytes").GetInt64(),free=row.GetProperty("nativeFreeBytes").GetInt64();
            long xid=row.GetProperty("nativeXid").GetInt64(),generation=row.GetProperty("nativeGeneration").GetInt64();
            if(whole && bound==null)disk=s.NativeDisk;
            Check(s.NativeDisk==disk && s.NativeDiskSha256==null && (!whole?disk==null:
                disk is {SectorBytes:512,PartitionBytes:size} && disk.DiskBytes==diskBytes &&
                disk.DiskId!=Guid.Empty && disk.PartitionId!=Guid.Empty && disk.PartitionId!=disk.DiskId &&
                !ids.Contains(disk.DiskId) && !ids.Contains(disk.PartitionId)),"unexpected disk identity");
            Check(s.WorkspaceName==name+".apfswork" && s is {SourceKind:"image",
                    ReadOnly:false,ResourceStreams:false,NeedsAttention:false,RecoveredTailBytes:0,WorkspaceSha256:null,
                    Partition:1,Snapshot:null,WorkspaceBytes:>=4096 and <=67108864} &&
                s.Letter==letter && s.VolumeName==label && s.Capacity==size && s.SessionId!=Guid.Empty &&
                s.SourceName==Path.GetFileName(backing) && s.NativePreviousSha256==previous &&
                s.VolumeXid==(ulong)(startXid??1) && s.Checkpoint==s.VolumeXid &&
                s.NativeHistoryStartXid==startXid && s.NativeHistoryKey==null &&
                s.HostPid>0 && s.HostPid!=manager && manager>0 && s.VolumeSerialNumber!=0 &&
                before.All(old=>old.SessionId!=s.SessionId && old.HostPid!=s.HostPid) &&
                (history?ids.Count==2 && s.ContainerId==container && s.VolumeId==volume:ids.Count==4) &&
                !ids.Contains(Guid.Empty) && row.GetProperty("nativeTargetName").GetString()==name &&
                capacity is >0 and <size && capacity%4096==0 && free>=0 && free<=capacity && xid>0 &&
                generation>=0 && generation<=s.WorkspaceGeneration &&
                (!row.TryGetProperty("nativeSha256",out var sha) || sha.ValueKind==JsonValueKind.Null),"wrong native session");
            host??=Process.GetProcessById(s.HostPid);
            var info=new nint[6];
            int bytes=info.Length*IntPtr.Size;
            Check(host.Id==s.HostPid && !host.HasExited &&
                string.Equals(host.MainModule?.FileName,app,StringComparison.OrdinalIgnoreCase) &&
                NtQueryInformationProcess(host.SafeHandle,0,info,bytes,out int used)==0 && used==bytes &&
                info[4]==s.HostPid && info[5]==manager,"host was not started by our first manager");
            Absent(target);
            string hash=HashFile(backing,size);
            if(history){Absent(seed);Check(hash==previous,"previous digest changed");}
            if(bound==null)
            {
                using var source=new ImageSource(backing);
                var input=new Container(source);
                var view=input.OpenBest();
                var initial=view.Read(view.Volumes.Single());
                Check(input.Latest.Xid==(ulong)(startXid??1) && input.Uuid==s.ContainerId && initial.Volume.Uuid==s.VolumeId &&
                    initial.Volume.Name==label && (history?initial.Root.Descendants().Count()==6:initial.Root.Children.Count==0) &&
                    !initial.NeedsAttention && view.CheckSpace(initial).Consistent,"wrong private test source");
            }
            var device=new StringBuilder(32768);
            Check(QueryDosDevice(letter+":",device,device.Capacity)!=0 &&
                device.ToString().Split('\\') is ["","Device",{Length:>0}],"not a direct volume");
            var identity=new NativeIdentity(s.SessionId,s.HostPid,s.VolumeSerialNumber,s.StartedUtc,s.ContainerId,
                s.VolumeId,container,volume,capacity,device.ToString(),hash);
            Check(bound==null || bound==identity,"native binding changed");
            var fs=new StringBuilder(64);
            Check(GetVolumeInformation(s.Root,0,0,out var serial,out _,out var flags,fs,fs.Capacity) &&
                fs.ToString()=="APFS-LOCAL" && serial==s.VolumeSerialNumber && (flags&0xc0000)==0 &&
                QueryDosDevice(letter+":",device,device.Capacity)!=0 && device.ToString()==identity.Device,
                "wrong Windows volume");
            bound??=identity;
            return new(s,identity,xid,generation);
        }
        void Released()
        {
            Check(host!=null && host.WaitForExit(5000) && host.ExitCode==0,"host exit unconfirmed");
            Until(()=>Free(letter),"letter not released",5000);
            Check(List().All(s=>s.SessionId!=bound!.Session && s.Letter!=letter),"session still published");
            released=true;
        }
        try
        {
            Unused();
            using(var first=new Manager(app))
            {
                manager=first.Pid;
                first.Ready();
                first.NewNative(app,target,label,letter,()=>{Unused();requested=true;},original,previous,key,whole);
                var mounted=Current();
                first.NativeCard(mounted.Drive,null);
            }
            var start=Current();
            Check(start.Drive is {BytesWritten:0,Errors:0} && (previous==null || history?
                start.Drive is {WorkspaceGeneration:0,WorkspaceBytes:4096} && start.Xid==(startXid??1) && start.Generation==0:
                start.Drive is {WorkspaceGeneration:1,WorkspaceBytes:>=12288,NativeFreeBytes:491520} &&
                    start.Xid==2 && start.Generation==1),"unexpected initial generation and free space");
            var id=start.Identity;
            Console.WriteLine("MOUNTED "+JsonSerializer.Serialize(new{manager,id},Json));
            Console.Out.Flush();
            // The parent holds its own handle, runs the pinned client and sends
            // the final counters. EOF, timeout or malformed replies fail closed.
            string? reply=Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromMinutes(8)).GetAwaiter().GetResult();
            var final=Current();
            var drive=final.Drive;
            Check(reply==FormattableString.Invariant($"STOP {id.Session:D} {drive.WorkspaceGeneration} {drive.WorkspaceBytes} {final.Xid}") &&
                drive is {WorkspaceGeneration:>0,WorkspaceBytes:>4096,BytesWritten:>0,Errors:0,ActiveReads:0,OpenReadHandles:0} &&
                final.Xid>1,"missing or stale idle client authorization");
            int secondPid;
            string? successor=null;
            using(var second=new Manager(app))
            {
                secondPid=second.Pid;
                second.Ready();
                second.NativeCard(drive,()=>
                {
                    var now=Current();
                    Check(now.Drive is {Errors:0,OpenReadHandles:0,ActiveReads:0} && now.Xid==final.Xid &&
                        now.Drive.WorkspaceBytes==drive.WorkspaceBytes && now.Drive.BytesWritten==drive.BytesWritten &&
                        now.Drive.WorkspaceGeneration==drive.WorkspaceGeneration,"changed or busy before UI detach");
                });
                Released();
                second.NativeReceipt(HashFile(target,diskBytes),name);
                if(history)successor=second.ContinuationReceipt(HashFile(target,size));
                second.CloseAfterNative(name);
            }
            if(original!=null)Check(HashFile(original,size)==previous,"old version changed");
            Check(HashFile(backing,size)==id.Hash,"source changed");
            if(history)
            {
                Absent(seed);
                var next=NativeVolumes.InspectPrevious(target,HashFile(target,size));
                Check(next.Xid>startXid && next.NeedsHistoryKey && successor!=key &&
                    next.CanContinueWith(successor) && !next.CanContinueWith(key),"wrong continuation receipt");
            }
            string hash=HashFile(target,diskBytes),log=HashFile(work,drive.WorkspaceBytes);
            using var output=new ImageSource(target);
            var plan=whole?NativeVolumes.InspectPreviousDisk(target,hash):null;
            Check(plan?.Disk==disk && (!whole || plan!.Files==4 && plan.Folders==2 &&
                plan.Sha256==hash && plan.PartitionSha256!=hash && !plan.CanContinueWith(null)),
                "output does not match mounted layout");
            using var partition=new Slice(output,disk?.PartitionStart??0,size);
            var saved=new Container(partition);
            var selection=saved.OpenBest();
            var catalog=selection.Read(selection.Volumes.Single());
            ulong xid=saved.Latest.Xid;
            Check(saved.Uuid==id.NativeContainer && xid>=(ulong)final.Xid && catalog.Volume.Uuid==id.NativeVolume &&
                catalog.Volume.Name==label && !catalog.NeedsAttention && selection.CheckSpace(catalog).Consistent,
                "wrong saved native volume");
            var entries=catalog.Root.Descendants().ToArray();
            Check(entries.Length==6 && entries.Count(e=>e.IsFolder)==2 &&
                entries.All(e=>!e.Renamed && (e.IsFolder || e.Readable && e.VisibleNames==1)),"unexpected namespace");
            var files=entries.Where(e=>!e.IsFolder).Select(e=>new{e.OriginalPath,Size=e.Length,Sha256=catalog.ComputeHash(e)}).ToArray();
            Console.WriteLine("SAVED "+JsonSerializer.Serialize(new{secondPid,id,xid,hash,log,files,continued=history,disk,partitionSha256=plan?.PartitionSha256},Json));
        }
        finally
        {
            try
            {
                if(requested && !released && host?.HasExited!=true && !Free(letter))
                {
                    var live=Current().Drive;
                    Check(live is {OpenReadHandles:0,ActiveReads:0},"busy, no forced cleanup");
                    using var receipt=JsonDocument.Parse(Command(cli,"detach","--drive",letter.ToString(),"--session",
                        live.SessionId.ToString("D"),"--json","--quiet"));
                    var result=receipt.RootElement;
                    var ended=result.GetProperty("drive").Deserialize<DriveStatus>(Json)!;
                    Check(result.GetProperty("type").GetString()=="detached" && ended.SessionId==live.SessionId &&
                        ended.Letter==letter && ended.HostPid==live.HostPid && ended.VolumeSerialNumber==live.VolumeSerialNumber,
                        "cleanup receipt mismatch");
                    Released();
                }
            }
            finally{host?.Dispose();}
        }
    }

    sealed partial class Manager
    {
        public void NativeCard(DriveStatus drive,Action? authorize)
        {
            string id=drive.SessionId.ToString("D");
            Until(()=>Find(id)?.Current.IsEnabled==true,"missing native drive card");
            authorize?.Invoke();
            var button=Get(id);
            string name=button.Current.Name;
            Check(button.Current.ControlType==ControlType.Button && button.Current.IsEnabled && Bound() &&
                name=="卸载并保存 "+drive.Letter+":","wrong native drive action: "+name);
            if(authorize==null)return;
            Pattern<InvokePattern>(button,InvokePattern.Pattern).Invoke();
            Until(()=>Find("RefreshList")?.Current.IsEnabled==true && Find(id)==null,"native detach incomplete",90000);
        }

        public void NativeReceipt(string digest,string name)
        {
            Until(()=>Find("CopyNativeDigest")?.Current.IsEnabled==true,"no digest copy control");
            var receipt=Get("Notice").Current;
            Check(receipt.ControlType==ControlType.Text && receipt.Name.Contains("已生成 "+name) &&
                (name!="native.img" || receipt.Name.Contains("整份 .img 文件 SHA-256")) &&
                receipt.Name.EndsWith("SHA-256  "+digest,StringComparison.Ordinal),"visible receipt not bound to output");
        }

        public void CloseAfterNative(string name)
        {
            // The output and history were already independently captured for
            // this private fixture. Confirm only our own second manager.
            Check(Bound() && PostMessage(hwnd,0x10,0,0),"close request did not reach owned window");
            Until(()=>Find("CloseWithoutReceipts")?.Current is {IsEnabled:true,IsOffscreen:false},
                "no reminder for unsaved edit receipt");
            string prompt=Get("ExitTitle").Current.Name;
            var back=Get("ReturnToDrives");
            Check(prompt=="还有 1 份编辑凭证未保存" && Get("SaveReceiptsAndClose").Current.IsEnabled &&
                back.Current.ControlType==ControlType.Button && back.Current.IsEnabled && Bound(),"unexpected receipt prompt");
            Pattern<InvokePattern>(back,InvokePattern.Pattern).Invoke();
            Until(()=>Find("CopyNativeDigest")?.Current is {IsEnabled:true,IsOffscreen:false} &&
                Find("Notice")?.Current.Name.Contains("已生成 "+name)==true,"receipt lost on return");
            Check(Bound() && PostMessage(hwnd,0x10,0,0),"second close request");
            Until(()=>Find("CloseWithoutReceipts")?.Current is {IsEnabled:true,IsOffscreen:false},
                "no second reminder");
            var action=Get("CloseWithoutReceipts");
            Check(action.Current.ControlType==ControlType.Button && action.Current.Name=="不保存凭证，关闭" &&
                action.Current.IsEnabled && Get("ExitTitle").Current.Name==prompt && Bound(),
                "unexpected close action");
            Pattern<InvokePattern>(action,InvokePattern.Pattern).Invoke();
            Check(owner.WaitForExit(10000) && owner.ExitCode==0,"explicit close did not finish");
            Console.WriteLine("CONFIRMED unsaved receipt, return and explicit close for "+name);
        }

        public string ContinuationReceipt(string digest)
        {
            var panel=Pattern<ExpandCollapsePattern>(Get("HistoryPanel"),ExpandCollapsePattern.Pattern);
            Check(panel.Current.ExpandCollapseState==ExpandCollapseState.Collapsed,"unexpected receipt state");
            panel.Expand();
            Until(()=>Find("CopyHistoryKey")?.Current.IsEnabled==true,"missing history receipt");
            var saved=Pattern<ValuePattern>(Get("SavedDigest"),ValuePattern.Pattern).Current;
            var proof=Pattern<ValuePattern>(Get("SavedHistoryKey"),ValuePattern.Pattern).Current;
            Check(Bound() && saved.IsReadOnly && saved.Value==digest && proof.IsReadOnly && proof.Value.Length==208,
                "receipt is not bound to the private output");
            return proof.Value;
        }

        public void NewNative(string app,string target,string label,char letter,Action authorize,
            string? previous,string? digest,string? key,bool whole)
        {
            Check(Bound() && string.Equals(owner.MainModule?.FileName,app,StringComparison.OrdinalIgnoreCase),"foreign manager");
            uint thread=GetWindowThreadProcessId(hwnd,out uint managerPid);
            Check(thread!=0 && managerPid==Pid,"lost manager window");
            nint dialog=0;
            bool Owned(nint h)=>h!=0 && !owner.HasExited && GetWindowThreadProcessId(h,out uint pid)==thread &&
                pid==Pid && GetWindow(h,4)==hwnd && GetWindowThreadProcessId(hwnd,out uint parent)==thread && parent==pid;
            Element? Dialog()
            {
                if(dialog==0)
                {
                    var handles=new List<nint>();
                    EnumThreadWindows(thread,(h,_)=>{if(IsWindowVisible(h) && Owned(h))handles.Add(h);return true;},0);
                    foreach(var h in handles)
                    {
                        if(!Owned(h))continue;
                        var info=Element.FromHandle(h).Current;
                        if(info.ProcessId!=Pid || info.AutomationId!="NewVolumeDialog")continue;
                        Check(dialog==0,"ambiguous new volume dialog");
                        dialog=h;
                    }
                }
                if(dialog==0)return null;
                Check(Owned(dialog),"lost dialog ownership");
                var window=Element.FromHandle(dialog);
                var state=window.Current;
                Check(state.ProcessId==Pid && state.NativeWindowHandle==(int)dialog &&
                    state.AutomationId=="NewVolumeDialog" && state.Name==(previous==null?"新建可写盘":"继续编辑 APFS 镜像"),
                    "unexpected dialog");
                return window;
            }
            Element Field(string id,ControlType kind)
            {
                var matches=Dialog()!.FindAll(TreeScope.Descendants,new PropertyCondition(Element.AutomationIdProperty,id));
                // WPF can transiently withdraw peers while closing its ComboBox popup.
                // Only an absent peer can be retried by Until. Wrong types and duplicates fail closed.
                if(matches.Count==0)throw new ElementNotAvailableException("missing control "+id);
                if(matches.Count!=1 || matches[0].Current.ProcessId!=Pid || matches[0].Current.ControlType!=kind)
                {
                    var seen=string.Join(", ",matches.Cast<Element>().Take(8).Select(x=>
                        $"{x.Current.ControlType.ProgrammaticName} {x.Current.ProcessId} {x.Current.AutomationId}"));
                    throw new InvalidOperationException($"unexpected control {id}, {matches.Count} candidates [{seen}], expected {kind.ProgrammaticName} {Pid}");
                }
                return matches[0];
            }
            ValuePattern Text(string id)=>Pattern<ValuePattern>(Field(id,ControlType.Edit),ValuePattern.Pattern);
            Element Box(string id)=>Field(id,ControlType.ComboBox);
            void Pick(string id,string value)
            {
                var box=Box(id);
                var expand=Pattern<ExpandCollapsePattern>(box,ExpandCollapsePattern.Pattern);
                expand.Expand();
                try
                {
                    Element? choice=null;
                    Until(()=>
                    {
                        choice=box.FindFirst(TreeScope.Descendants,new AndCondition(
                            new PropertyCondition(Element.ControlTypeProperty,ControlType.ListItem),
                            new PropertyCondition(Element.NameProperty,value)));
                        if(choice==null && box.TryGetCurrentPattern(ItemContainerPattern.Pattern,out var container))
                            choice=((ItemContainerPattern)container).FindItemByProperty(null,Element.NameProperty,value);
                        return choice!=null;
                    },"missing option "+value);
                    Check(Owned(dialog) && choice!.Current.ProcessId==Pid && choice.Current.Name==value,"foreign picker");
                    Pattern<SelectionItemPattern>(choice!,SelectionItemPattern.Pattern).Select();
                }
                finally
                {
                    if(Owned(dialog) && expand.Current.ExpandCollapseState==ExpandCollapseState.Expanded)expand.Collapse();
                }
                Until(()=>Selected(Box(id))==value,"selection failed "+id);
            }
            void Inputs()
            {
                if(previous!=null)
                {
                    Check(Text("CheckedPreviousPath").Current is {IsReadOnly:true} path && path.Value==previous &&
                        Text("VolumeLabel").Current.IsReadOnly && !Box("Capacity").Current.IsEnabled &&
                        Field("Apply",ControlType.Button).Current.Name==(key==null?"挂载新版本":"接续并挂载"),
                        "resumed source identity changed");
                    var mode=Pattern<TogglePattern>(Field("KeepHistory",ControlType.CheckBox),TogglePattern.Pattern);
                    Check(mode.Current.ToggleState==(key==null?ToggleState.Off:ToggleState.On) &&
                        (key==null || Text("HistoryKey").Current.Value==key),"continuation choice changed");
                }
                if(previous==null)Check(Pattern<TogglePattern>(Field("DiskImage",ControlType.CheckBox),TogglePattern.Pattern)
                    .Current.ToggleState==(whole?ToggleState.On:ToggleState.Off),"format changed before approval");
                Check(Text("Destination").Current.Value==target && Text("VolumeLabel").Current.Value==label &&
                    Text("BasePath").Current is {IsReadOnly:true} seed && seed.Value==(key==null?target+".base.apfs":previous) &&
                    Text("WorkspacePath").Current is {IsReadOnly:true} log && log.Value==target+".apfswork" &&
                    Selected(Box("DriveLetter"))==letter+":" && Selected(Box("Capacity"))=="4 MiB","dialog inputs changed");
            }
            var create=Get(previous==null?"CreateNative":"ContinueNative");
            Check(create.Current.ControlType==ControlType.Button &&
                create.Current.Name==(previous==null?"新建可写盘":"继续编辑") &&
                create.Current.IsEnabled && Bound(),"cannot create native drive");
            Pattern<InvokePattern>(create,InvokePattern.Pattern).Invoke();
            try
            {
                bool Enabled(string name)=>Dialog()?.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(Element.AutomationIdProperty,name))?.Current is {IsEnabled:true,IsOffscreen:false};
                if(previous!=null)
                {
                    Until(()=>Enabled("PreviousPath"),"missing verified source fields");
                    Text("PreviousPath").SetValue(previous);
                    Text("PreviousHash").SetValue(digest!);
                    var inspect=Field("Apply",ControlType.Button);
                    Check(inspect.Current is {Name:"核对镜像",IsEnabled:true} && Owned(dialog) &&
                        Text("PreviousPath").Current.Value==previous && Text("PreviousHash").Current.Value==digest,
                        "wrong requested version");
                    Pattern<InvokePattern>(inspect,InvokePattern.Pattern).Invoke();
                }
                Until(()=>Enabled("Destination"),"missing new volume dialog");
                if(whole)
                {
                    Until(()=>Enabled("DiskImage"),"disk option not available");
                    var mode=Pattern<TogglePattern>(Field("DiskImage",ControlType.CheckBox),TogglePattern.Pattern);
                    Check(mode.Current.ToggleState==ToggleState.Off && Owned(dialog),"unexpected disk default");
                    mode.Toggle();
                    Until(()=>mode.Current.ToggleState==ToggleState.On,"format did not change");
                }
                Text("Destination").SetValue(target);
                if(previous==null)Text("VolumeLabel").SetValue(label);
                if(key!=null)
                {
                    Until(()=>Field("KeepHistory",ControlType.CheckBox).Current.IsEnabled,"missing continuity option");
                    var mode=Pattern<TogglePattern>(Field("KeepHistory",ControlType.CheckBox),TogglePattern.Pattern);
                    Check(mode.Current.ToggleState==ToggleState.Off,"implicit continuity");
                    mode.Toggle();
                    Until(()=>Text("HistoryKey").Current is {Value:"",IsReadOnly:false},"missing independent proof field");
                    Check(!Field("Apply",ControlType.Button).Current.IsEnabled,"missing proof accepted");
                    Text("HistoryKey").SetValue(key);
                }
                Pick("DriveLetter",letter+":");
                if(previous==null)Pick("Capacity","4 MiB");
                Until(()=>{Inputs();return true;},"dialog peers unavailable after drive selection");
                var confirm=Pattern<TogglePattern>(Field("Confirm",ControlType.CheckBox),TogglePattern.Pattern);
                Check(confirm.Current.ToggleState==ToggleState.Off && !Field("Apply",ControlType.Button).Current.IsEnabled,
                    "unexpected implicit confirmation");
                confirm.Toggle();
                Until(()=>Field("Apply",ControlType.Button).Current.IsEnabled,"new volume never became eligible");
                authorize();
                Inputs();
                var apply=Field("Apply",ControlType.Button);
                Check(confirm.Current.ToggleState==ToggleState.On && apply.Current.IsEnabled && Owned(dialog),"confirmation changed");
                Pattern<InvokePattern>(apply,InvokePattern.Pattern).Invoke();
                Until(()=>
                {
                    if(!Owned(dialog))return Bound() && Get("RefreshList").Current.IsEnabled;
                    if(confirm.Current.ToggleState==ToggleState.Off && Owned(dialog))
                        throw new IOException("preflight refused: "+Field("Status",ControlType.Text).Current.Name);
                    return false;
                },"new drive incomplete",90000);
            }
            finally
            {
                if(Owned(dialog))
                {
                    Check(Dialog()!=null && PostMessage(dialog,0x10,0,0),"cannot close owned dialog");
                    Until(()=>!Owned(dialog) && Bound(),"owned dialog did not close",30000);
                }
            }
        }
    }
}
