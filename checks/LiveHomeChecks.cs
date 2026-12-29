using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

// The test runner is deliberately not a trusted drive host. The unmodified
// CLI owns every pipe conversation. This WPF window uses only its public
// commands and replaces Explorer with an identity-bound read on Windows.
internal sealed partial class CenterExternal
{
    internal static async Task LiveHome()
    {
        string project=Environment.CurrentDirectory;
        Check(DriverLabLocation.Allowed(project,dedicated:true),"driver lab checkout");
        var bin=new DirectoryInfo(AppContext.BaseDirectory);
        Check(bin.Parent?.Name=="Release" && bin.Parent.Parent?.Parent?.FullName==Path.Combine(project,"checks"),
            "test runner location");
        string dir=Path.Combine(project,"src","Cli","bin","Release",bin.Name);
        string tool=Path.Combine(dir,"apfs.exe"),fixture=Path.Combine(dir,"Demo.apfs");
        for(DirectoryInfo? p=new(dir);p!=null;p=p.Parent)
            Check(p.Exists && (p.Attributes&FileAttributes.ReparsePoint)==0,"invalid CLI directory");
        foreach(string file in new[]{tool,fixture})
            Check((File.GetAttributes(file)&(FileAttributes.Offline|FileAttributes.ReparsePoint))==0,"invalid CLI input");
        using var sample=File.OpenRead(fixture);
        Check(sample.Length==4194304 && Convert.ToHexString(SHA256.HashData(sample))==Demo,"demo pin");
        int parent=0,opens=0,starts=0;
        DriveStatus? claim=null;
        Process? worker=null;
        JsonElement Call(string type,params string[] arguments)
        {
            var start=new ProcessStartInfo(tool){WorkingDirectory=dir,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,
                StandardErrorEncoding=Encoding.UTF8};
            foreach(var argument in arguments)start.ArgumentList.Add(argument);
            start.ArgumentList.Add("--quiet");
            start.ArgumentList.Add("--json");
            using var client=Process.Start(start)??throw new IOException("missing drive client");
            if(type=="drive")parent=client.Id;
            var output=client.StandardOutput.ReadToEndAsync();
            var errors=client.StandardError.ReadToEndAsync();
            Check(client.WaitForExit(30000) && Task.WaitAll([output,errors],5000),"CLI command timeout");
            Check(client.ExitCode==0,"CLI failed "+errors.Result);
            var reply=JsonSerializer.Deserialize<JsonElement>(output.Result);
            Check(reply.GetProperty("type").GetString()==type,"unexpected CLI reply");
            return reply;
        }
        DriveStatus[] Inventory()
        {
            var data=Call("drives","drives");
            Check(data.GetProperty("issues").GetArrayLength()==0,"unverified drive");
            return data.GetProperty("drives").Deserialize<DriveStatus[]>(Json)!;
        }
        Check(Inventory().Length==0 && Letters.All(Free),"laboratory already in use");
        char selected=Letters[0];
        DriveStatus Owned()
        {
            var live=Inventory().Single(v=>v.Letter==selected);
            Check(starts==1 && parent>0 && (claim==null || DriveController.SameConnection(claim,live)) &&
                live.SourceKind=="demo" && live.ReadOnly && live.ResourceStreams==false &&
                live.VolumeId==Guid.Parse("15f1069c-a7a1-4a8d-87a2-e35d22626d64") && live.VolumeXid==20 &&
                live.NativeTargetName==null && live.WorkspaceName==null && live.SessionId!=Guid.Empty &&
                live.HostPid>0 && live.VolumeSerialNumber!=0,"foreign drive");
            worker??=Process.GetProcessById(live.HostPid);
            Check(worker.Id==live.HostPid && !worker.HasExited &&
                string.Equals(worker.MainModule?.FileName,tool,StringComparison.OrdinalIgnoreCase),"worker identity");
            var basic=new nint[6];
            int size=basic.Length*IntPtr.Size;
            Check(NtQueryInformationProcess(worker.SafeHandle,0,basic,size,out int used)==0 && used==size &&
                basic[4]==worker.Id && basic[5]==parent,"worker parent");
            var fs=new StringBuilder(64);
            Check(!Free(selected) && GetVolumeInformation(live.Root,0,0,out uint serial,out _,out uint flags,fs,64) &&
                fs.ToString()=="APFS-RO" && serial==live.VolumeSerialNumber && (flags&0xc0000)==0x80000,
                "Windows read-only identity");
            return live;
        }
        void ReadRoot(string root)
        {
            var live=Owned();
            Check(root==live.Root,"wrong root");
            ReadWelcome(root,live.VolumeSerialNumber);
            opens++;
        }
        DriveStatus Connect(DriveRequest request)
        {
            Check(starts==0 && request is {Demo:true,Images.Length:0,Device:null,Workspace:null,
                ResourceStreams:false,AllowPartial:false,CheckSpace:false,Snapshot:null,Volume:null,Checkpoint:null} &&
                request.Letter==selected && Inventory().Length==0 && Free(selected),"unexpected automatic request");
            starts++;
            claim=Call("drive","attach","--demo","--drive",selected.ToString()).GetProperty("drive").Deserialize<DriveStatus>(Json)!;
            Check(DriveController.SameConnection(claim,Owned()),"published demo identity");
            return claim;
        }
        var ops=new DriveHomeOperations(_=>throw new IOException("device enumeration forbidden"),
            (r,t,_,_)=>Task.Run(()=>Connect(r),t),(expected,t)=>Task.Run(()=>
            {
                var live=Owned();
                Check(DriveController.SameConnection(expected,live),"connection changed before handoff");
                return live;
            },t),ReadRoot);
        DriveCenter Window()
        {
            var window=new DriveCenter(list:t=>Task.Run<IReadOnlyList<DriveStatus>>(Inventory,t),
                letters:()=>Letters.Where(Free).ToArray())
            {
                HomeOps=ops,ShowActivated=false,ShowInTaskbar=false,Opacity=0,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
            };
            window.EnableBrowser(()=>throw new IOException("browser not requested"));
            window.ShowHome(true);
            window.Show();
            return window;
        }
        static async Task Ready(DriveCenter window)
        {
            var clock=Stopwatch.StartNew();
            while((!window.Actions.IsEnabled || window.RefreshStamp.Text.Length==0) && clock.ElapsedMilliseconds<60000)
                await Task.Delay(40);
            Check(window.Actions.IsEnabled && window.Everyday && window.OpenSample.IsVisible &&
                  !window.Letters.IsVisible,"home did not finish "+window.Notice.Text);
        }
        void Release()
        {
            DriveStatus state;
            var watch=Stopwatch.StartNew();
            while((state=Owned()) is not {ActiveReads:0,OpenReadHandles:0})
            {
                Check(watch.ElapsedMilliseconds<8000,"demo still in use");
                Thread.Sleep(100);
            }
            var end=Call("detached","detach","--drive",selected.ToString(),"--session",state.SessionId.ToString("D"))
                .GetProperty("drive").Deserialize<DriveStatus>(Json)!;
            Check(DriveController.SameConnection(state,end) && worker!.WaitForExit(5000) && worker.ExitCode==0,
                "final identity and worker exit");
            Until(()=>Free(selected),"test drive not released");
            Check(Inventory().Length==0,"test session still present");
        }
        DriveCenter? first=null,second=null;
        bool stopped=false;
        try
        {
            first=Window();
            await Ready(first);
            Check(first.Empty.IsVisible && first.OpenSample.IsEnabled,"missing sample button");
            for(int i=1;i<=2;i++)
            {
                first.OpenSample.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ready(first);
                Check(starts==1 && opens==i && first.Cards.Items.Count==1 &&
                    first.Notice.Text.Contains("资源管理器"),"one verified handoff per click "+first.Notice.Text);
            }
            first.Close();
            first=null;
            second=Window();
            await Ready(second);
            var card=second.Cards.Items.Cast<DriveCard>().Single();
            Check(DriveController.SameConnection(claim!,card.Status) && card.StopLabel=="安全卸载" &&
                card.Mode=="只读" && !card.Details.Contains("版本"),"window did not recover the drive");
            ReadRoot(card.Status.Root);
            await Task.Run(Release);
            stopped=true;
            await second.Reload();
            Check(second.Cards.Items.Count==0 && second.Empty.IsVisible && opens==3,"drive still visible");
            Console.WriteLine($"PASS  Windows {selected}: sample opened twice, one host, reopened window, 3 reads, " +
                $"safe release, host exited. Session {claim!.SessionId:D} PID {claim.HostPid} SHA-256 {Welcome}");
        }
        finally
        {
            try
            {
                first?.Close();
                second?.Close();
                if(starts==1 && !stopped && !Free(selected))await Task.Run(Release);
            }
            finally{worker?.Dispose();}
        }
    }
}
