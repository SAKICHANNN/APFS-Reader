using Microsoft.Win32.SafeHandles;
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

// External packaged-app probe. Enter before creating the test runner's WPF Application.
// No desktop search, global input, screenshots, hardware discovery or process termination.
internal sealed partial class CenterExternal
{
    const string Demo="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
    const string Welcome="8B97ABF8D9ECF229907C66E083EB6C596A9A3850D51C62AC2B5E30F8C8EBF042";
    const string Letters="TUVWXYZ";
    const string Title="Windows 盘符管理  ·  APFS Reader";
    readonly string folder,app,cli;
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    sealed record Status(Guid SessionId,char Letter,string Root,int HostPid,uint VolumeSerialNumber,
        string SourceKind,Guid VolumeId,ulong VolumeXid,bool ReadOnly,bool ResourceStreams,
        int ActiveReads,int OpenReadHandles,long Errors);
    static void Check(bool ok,string message)
    {
        if(!ok)throw new InvalidOperationException(message);
    }

    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32",EntryPoint="GetWindowTextW",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetCaption(nint hwnd,StringBuilder text,int size);
    [DllImport("user32",EntryPoint="GetClassNameW",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetWindowClass(nint hwnd,StringBuilder text,int size);
    [DllImport("user32",EntryPoint="PostMessageW")] static extern bool PostMessage(nint hwnd,uint message,nint w,nint l);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(SafeProcessHandle process,int kind,
        [Out] nint[] info,int length,out int used);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint QueryDosDevice(string name,StringBuilder target,int size);
    [DllImport("kernel32",CharSet=CharSet.Unicode)]
    static extern bool GetVolumeInformation(string root,nint label,int size,out uint serial,out uint max,
        out uint flags,StringBuilder name,int capacity);
    [DllImport("kernel32",CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint attributes,uint mode,uint flags,nint template);
    [DllImport("kernel32")]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,[Out] uint[] info);

    CenterExternal(string package)
    {
        folder=Path.GetFullPath(package);
        Check(folder.Length>3 && char.IsAsciiLetter(folder[0]) && char.ToUpperInvariant(folder[0])!='F' &&
              folder[1]==':' && folder[2]=='\\' && !folder.AsSpan(2).Contains(':'),"expected local package directory");
        for(var d=new DirectoryInfo(folder);d!=null;d=d.Parent)
            Check(d.Exists && !d.Attributes.HasFlag(FileAttributes.ReparsePoint),"missing or redirected package directory");
        app=Path.Combine(folder,"APFSReader.exe");
        cli=Path.Combine(folder,"apfs.exe");
        string runtime=Path.Combine(folder,"runtime"),sample=Path.Combine(runtime,"Demo.apfs");
        foreach(string item in new[]{app,cli,runtime,sample})
            Check((File.GetAttributes(item)&(FileAttributes.ReparsePoint|FileAttributes.Offline))==0,"redirected package file");
        using var input=File.OpenRead(sample);
        Check(input.Length==4194304 && Convert.ToHexString(SHA256.HashData(input))==Demo,"fixed packaged demo required");
    }

    static bool Free(char letter)
    {
        Check(Letters.Contains(letter),"letter outside test range");
        var target=new StringBuilder(32768);
        if(QueryDosDevice(letter+":",target,target.Capacity)!=0)return false;
        Check(Marshal.GetLastPInvokeError()==2,"ambiguous DOS device state");
        return true;
    }
    static void Until(Func<bool> condition,string error,int limit=20000)
    {
        var watch=Stopwatch.StartNew();
        do
        {
            try{if(condition())return;}
            catch(ElementNotAvailableException){} // WPF may be replacing the item collection.
            Thread.Sleep(100);
        }while(watch.ElapsedMilliseconds<limit);
        throw new TimeoutException(error);
    }
    string Command(string exe,params string[] args)
    {
        var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=folder,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8};
        foreach(string arg in args)start.ArgumentList.Add(arg);
        using var child=Process.Start(start)??throw new IOException("test client failed to start");
        var stdout=child.StandardOutput.ReadToEndAsync();
        var stderr=child.StandardError.ReadToEndAsync();
        Check(child.WaitForExit(30000) && Task.WaitAll([stdout,stderr],5000),"client or inherited streams did not close");
        Check(child.ExitCode==0,$"{args[0]} exit {child.ExitCode}: {stderr.Result}");
        return stdout.Result;
    }
    Status[] List()
    {
        using var json=JsonDocument.Parse(Command(cli,"drives","--json","--quiet"));
        Check(json.RootElement.GetProperty("type").GetString()=="drives","wrong CLI inventory");
        return json.RootElement.GetProperty("drives").Deserialize<Status[]>(Json)!;
    }
    static bool Same(Status a,Status b)=>a.SessionId==b.SessionId && a.Letter==b.Letter &&
        a.HostPid==b.HostPid && a.VolumeSerialNumber==b.VolumeSerialNumber;

    void Verify(Status status,char letter,int manager,Process host)
    {
        Check(Letters.Contains(letter) && manager>0 && status.Letter==letter && status.Root==letter+@":\" &&
            status.SessionId!=Guid.Empty && status.SourceKind=="demo" && status.ReadOnly && !status.ResourceStreams &&
            status.VolumeId==Guid.Parse("15f1069c-a7a1-4a8d-87a2-e35d22626d64") && status.VolumeXid==20 &&
            status.VolumeSerialNumber!=0 && host.Id==status.HostPid && host.Id!=manager && !host.HasExited &&
            string.Equals(host.MainModule?.FileName,app,StringComparison.OrdinalIgnoreCase),"not the expected packaged demo");
        var basic=new nint[6];
        int size=basic.Length*IntPtr.Size;
        Check(NtQueryInformationProcess(host.SafeHandle,0,basic,size,out int used)==0 && used==size &&
            basic[4]==host.Id && basic[5]==manager,"host was not started by this manager");
        var fs=new StringBuilder(64);
        Check(!Free(letter) && GetVolumeInformation(status.Root,0,0,out var serial,out _,out var flags,fs,fs.Capacity) &&
            fs.ToString()=="APFS-RO" && serial==status.VolumeSerialNumber && (flags&0xc0000)==0x80000,
            "Windows did not confirm this read-only volume");
    }

    void Read(string[] args)
    {
        char letter=args[2].Single();
        int manager=int.Parse(args[3],CultureInfo.InvariantCulture);
        Guid session=Guid.ParseExact(args[4],"D");
        var status=List().Single(s=>s.SessionId==session && s.Letter==letter);
        Check(status.HostPid==int.Parse(args[5],CultureInfo.InvariantCulture) &&
              status.VolumeSerialNumber==uint.Parse(args[6],CultureInfo.InvariantCulture),"reader identity mismatch");
        using var host=Process.GetProcessById(status.HostPid);
        Verify(status,letter,manager,host);
        ReadWelcome(status.Root,status.VolumeSerialNumber);
        Console.WriteLine(Welcome);
    }

    static void ReadWelcome(string root,uint serial)
    {
        using var file=CreateFile(root+"欢迎使用.txt",0x80000000,1,0,3,0x00300000,0);
        var info=new uint[13];
        Check(!file.IsInvalid && GetFileInformationByHandle(file,info) && info[7]==serial &&
              (info[0]&0x1451)==1 && info[8]==0 && info[9]==269 && info[11]==0 && info[12]==40,
              "unexpected welcome file identity");
        var bytes=new byte[270];
        Check(RandomAccess.Read(file,bytes,0)==269 && Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0,269)))==Welcome,
              "new process did not read the demo bytes");
    }

    sealed partial class Manager:IDisposable
    {
        readonly Process owner;
        string captionExpected;
        nint hwnd;
        uint originalThread;
        string? originalClass;
        public int Pid=>owner.Id;
        public Manager(string app,bool direct=false)
        {
            captionExpected=direct?"APFS Reader  ·  我的硬盘":Title;
            var start=new ProcessStartInfo(app){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(app)!};
            if(!direct)start.ArgumentList.Add("--drives");
            owner=Process.Start(start)??throw new IOException("manager did not start");
        }
        bool Bound()
        {
            Check(!owner.HasExited,"unexpected manager exit");
            // Refresh can report the ComboBox popup as MainWindowHandle.
            // Discover once, then require the exact original HWND, thread,
            // WPF class instance, process and caption throughout the test.
            if(hwnd==0)owner.Refresh();
            var candidate=hwnd!=0?hwnd:owner.MainWindowHandle;
            if(candidate==0)return false;
            uint thread=GetWindowThreadProcessId(candidate,out var pid);
            if(thread==0 || pid!=Pid)return false;
            var caption=new StringBuilder(128);
            var name=new StringBuilder(256);
            if(GetCaption(candidate,caption,caption.Capacity)!=captionExpected.Length || caption.ToString()!=captionExpected ||
                GetWindowClass(candidate,name,name.Capacity)<=0)return false;
            string windowClass=name.ToString();
            if(hwnd==0)
            {
                if(!windowClass.StartsWith("HwndWrapper[",StringComparison.Ordinal))return false;
                hwnd=candidate;
                originalThread=thread;
                originalClass=windowClass;
            }
            return thread==originalThread && windowClass==originalClass && !owner.HasExited &&
                GetWindowThreadProcessId(hwnd,out var current)==originalThread && current==Pid;
        }
        Element Root()
        {
            Check(Bound(),"manager HWND changed");
            var root=Element.FromHandle(hwnd);
            Check(root.Current.ProcessId==Pid && root.Current.NativeWindowHandle==(int)hwnd &&
                  root.Current.AutomationId=="DriveCenter" && root.Current.Name==captionExpected,"unexpected manager window");
            return root;
        }
        Element? Find(string id)
        {
            var matches=Root().FindAll(TreeScope.Descendants,new PropertyCondition(Element.AutomationIdProperty,id));
            if(matches.Count==0)return null;
            Check(matches.Count==1 && matches[0].Current.ProcessId==Pid,"ambiguous element "+id);
            return matches[0];
        }
        Element Get(string id)=>Find(id)??throw new IOException("missing manager control "+id);
        public void Ready()
        {
            Until(()=>Bound(),"no manager window");
            Until(()=>Find("RefreshList")?.Current.IsEnabled==true &&
                Find("RefreshStamp")?.Current.Name.StartsWith("更新于 ",StringComparison.Ordinal)==true,
                "manager did not finish loading");
            Console.WriteLine($"Manager PID {Pid} HWND 0x{hwnd:X}");
        }
        static T Pattern<T>(Element element,AutomationPattern key)=>(T)element.GetCurrentPattern(key);
        static string Selected(Element combo)=>Pattern<SelectionPattern>(combo,SelectionPattern.Pattern)
            .Current.GetSelection().Single().Current.Name;
        public void BrowserEntry()
        {
            var open=Get("ExploreFiles").Current;
            Check(open.IsEnabled && !open.IsOffscreen && open.Name=="浏览与核对","missing browser entry on default launch");
            var find=Get("FindDisks").Current;
            var more=Get("DriveMode");
            Check(find.Name=="查找硬盘" && !find.IsOffscreen && more.Current.Name=="高级工具" &&
                more.Current.IsEnabled && Bound(),"everyday disk chooser first");
            Pattern<InvokePattern>(more,InvokePattern.Pattern).Invoke();
            captionExpected=Title;
            Until(()=>Bound() && Get("DriveMode").Current.Name=="返回首页" && Find("Letters")?.Current.IsOffscreen==false,
                "advanced drive selection unavailable");
        }
        public void Choose(char letter)
        {
            var combo=Get("Letters");
            var expand=Pattern<ExpandCollapsePattern>(combo,ExpandCollapsePattern.Pattern);
            expand.Expand();
            try
            {
                Element? item=null;
                Until(()=>
                {
                    item=combo.FindFirst(TreeScope.Descendants,new AndCondition(
                        new PropertyCondition(Element.ControlTypeProperty,ControlType.ListItem),
                        new PropertyCondition(Element.NameProperty,letter+":")));
                    if(item==null && combo.TryGetCurrentPattern(ItemContainerPattern.Pattern,out var container))
                        item=((ItemContainerPattern)container).FindItemByProperty(null,Element.NameProperty,letter+":");
                    return item!=null;
                },"test letter missing");
                Check(Bound() && item!.Current.ProcessId==Pid,"foreign letter picker");
                Console.WriteLine($"Verified manager and open picker for {letter}: PID {Pid} HWND 0x{hwnd:X}");
                Pattern<SelectionItemPattern>(item!,SelectionItemPattern.Pattern).Select();
            }
            finally
            {
                if(Bound() && expand.Current.ExpandCollapseState==ExpandCollapseState.Expanded)expand.Collapse();
            }
            Until(()=>Find("Letters") is {} selected && Selected(selected)==letter+":" &&
                Find("Connect")?.Current.IsEnabled==true,"letter was not selected");
        }
        public void Connect(char letter)
        {
            Check(Selected(Get("Letters"))==letter+":" &&
                  Get("SourceHint").Current.Name=="不需要连接硬盘。可用示例试读文件、复制文件和卸载盘符。" &&
                  Pattern<TogglePattern>(Get("Streams"),TogglePattern.Pattern).Current.ToggleState==ToggleState.Off,
                  "unexpected source or options");
            var button=Get("Connect");
            Check(button.Current.ControlType==ControlType.Button && button.Current.IsEnabled &&
                  Free(letter) && Bound(),"connect preflight failed");
            Pattern<InvokePattern>(button,InvokePattern.Pattern).Invoke();
        }
        public void Mounted(char letter)=>Until(()=>Find("RefreshList")?.Current.IsEnabled==true &&
            Find("Notice")?.Current.Name.StartsWith($"{letter}: 已挂载。",StringComparison.Ordinal)==true,
            "manager did not acknowledge attach",55000);
        public void Card(Status status,bool invoke)
        {
            string id=status.SessionId.ToString("D");
            Until(()=>Find(id)?.Current.IsEnabled==true,"session card missing");
            var button=Get(id);
            Check(button.Current.ControlType==ControlType.Button && button.Current.Name=="卸载 "+status.Letter+":" &&
                  button.Current.IsEnabled && Bound(),"wrong session button");
            if(!invoke)return;
            Pattern<InvokePattern>(button,InvokePattern.Pattern).Invoke();
            Until(()=>Find("RefreshList")?.Current.IsEnabled==true && Find(id)==null &&
                Find("Notice")?.Current.Name.StartsWith($"{status.Letter}: 已卸载。",StringComparison.Ordinal)==true,
                "manager did not confirm detach",30000);
        }
        public void Dispose()
        {
            try
            {
                if(!owner.HasExited)
                {
                    Check(Bound() && PostMessage(hwnd,0x10,0,0),"cannot close owned manager window");
                    Check(owner.WaitForExit(30000),"manager did not close");
                }
                Check(owner.ExitCode==0,"manager exit "+owner.ExitCode);
                Console.WriteLine($"Closed manager PID {Pid}");
            }
            finally{owner.Dispose();}
        }
    }

    void Exercise()
    {
        var before=List();
        char letter=Letters.First(c=>before.All(row=>row.Letter!=c) && Free(c));
        int manager=0;
        bool requested=false,completed=false;
        Status? expected=null;
        Process? host=null;
        Status? Current()
        {
            var row=List().SingleOrDefault(item=>item.Letter==letter);
            if(row==null)return null;
            Check(before.All(s=>s.SessionId!=row.SessionId) && (expected==null || Same(row,expected)),
                "letter reused or existing session");
            Check(row.SourceKind=="demo" && row.ReadOnly && row.VolumeXid==20 && row.HostPid>0,"unrelated drive");
            host??=Process.GetProcessById(row.HostPid);
            Verify(row,letter,manager,host);
            expected??=row;
            return row;
        }
        Status Idle()
        {
            Status? state=null;
            Until(()=>(state=Current()) is {ActiveReads:0,OpenReadHandles:0},"busy or missing drive, no forced detach",8000);
            return state!;
        }
        void Released()
        {
            Check(host!=null && host.WaitForExit(5000) && host.ExitCode==0,"host exit unconfirmed");
            Until(()=>Free(letter),"letter not released",5000);
            Check(List().All(s=>s.SessionId!=expected!.SessionId),"expired session still listed");
        }
        try
        {
            string runner=Environment.ProcessPath!;
            Check(Path.GetFileName(runner).Equals("Apfs.DesktopTests.exe",StringComparison.OrdinalIgnoreCase),
                "launch the desktop test executable directly");
            using(var first=new Manager(app,direct:true))
            {
                manager=first.Pid;
                first.Ready();
                first.BrowserEntry();
                first.Choose(letter);
                requested=true;
                first.Connect(letter);
                first.Mounted(letter);
                var mounted=Current()??throw new IOException("missing new CLI entry");
                first.Card(mounted,false);
                Console.WriteLine($"Verified {letter}: session {mounted.SessionId:D}, host {mounted.HostPid}, serial {mounted.VolumeSerialNumber}");
            }
            var drive=Current()??throw new IOException("drive did not survive manager exit");
            string read=Command(runner,"--center-read",folder,letter.ToString(),manager.ToString(CultureInfo.InvariantCulture),
                drive.SessionId.ToString("D"),drive.HostPid.ToString(CultureInfo.InvariantCulture),
                drive.VolumeSerialNumber.ToString(CultureInfo.InvariantCulture));
            Check(read.Trim()==Welcome,"wrong external reader digest");
            Console.WriteLine("PASS  independent process after UI exit, SHA-256 "+Welcome);
            using(var second=new Manager(app))
            {
                second.Ready();
                var live=Idle();
                Check(live.Errors==0,"unexpected host error");
                second.Card(live,true);
                Released();
                completed=true;
            }
            Console.WriteLine("PASS  second window found exact session, UI detach, host exit and letter release");
        }
        finally
        {
            try
            {
                if(requested && !completed && Current()!=null)
                {
                    var owned=Idle();
                    Console.WriteLine($"Cleanup {letter}: {owned.SessionId:D}");
                    string reply=Command(cli,"detach","--drive",letter.ToString(),"--session",owned.SessionId.ToString("D"),
                        "--json","--quiet");
                    using var result=JsonDocument.Parse(reply);
                    Check(result.RootElement.GetProperty("type").GetString()=="detached" &&
                        Same(result.RootElement.GetProperty("drive").Deserialize<Status>(Json)!,owned),"cleanup receipt mismatch");
                    Released();
                }
                else if(requested && !completed)
                {
                    Check(Free(letter) && (host==null || host.WaitForExit(5000)),
                        "no verified session available for cleanup, process or letter release unconfirmed");
                }
            }
            finally{host?.Dispose();}
        }
    }
    internal static int Run(string[] args)
    {
        try
        {
            Task.Run(()=>
            {
                if(args is ["--center-image",..]){ImageProbe(args);return;}
                Check(args is ["--center-external",_] or ["--center-read",_,_,_,_,_,_],"expected packaged directory");
                var probe=new CenterExternal(args[1]);
                if(args[0]=="--center-external")probe.Exercise();
                else probe.Read(args);
            }).GetAwaiter().GetResult();
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
