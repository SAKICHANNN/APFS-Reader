using System.IO;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Real shell parsing of synthetic filesystem items only. The final call is
    // always an in-memory observer, including failure and cancellation cases.
    static async Task ExplorerSelectionChecks()
    {
        static async Task Reject<T>(Func<Task> attempt,string reason,string? detail=null) where T:Exception
        {
            try{await attempt();}
            catch(T ex)when(detail==null || ex.Message.Contains(detail,StringComparison.Ordinal)){return;}
            throw new InvalidOperationException(reason);
        }
        static Task Select(ExplorerSelection selection,CancellationToken token=default)=>
            selection.SelectAsync(token,()=>true);
        foreach(string bad in new[]{"","R:",@"R:\",@"r:\file",@"T:\file",@"R:file",@"R:/file",@"R:\a/b",
            @"\\server\share\file",@"\\?\R:\file",@"\\.\R:\file",@"R:\a\\b",@"R:\a\",@"R:\.\a",@"R:\a\..\b",
            @"R:\a.\b",@"R:\a \b",@"R:\file:stream",@"R:\NUL.txt",@"R:\COM².x\b",@"R:\a*b",@"R:\a?b",
            "R:\\a\0b","R:\\a\u202eb","R:\\a\ud800","R:\\\udc00b",@"R:\a.LnK\b",@"R:\a.url",@"R:\a.WeBsItE",
            @"R:\a.pif",@"R:\a.scf",@"R:\a.library-ms",@"R:\a.search-ms",@"R:\a.searchConnector-ms",@"R:\a.appref-ms",
            @"R:\foo.{00000000-0000-0000-0000-000000000000}\child",@"R:\"+new string('a',256),
            @"R:\a\"+new string('a',255)})
            Need(!ExplorerSelection.IsSafe('R',bad),"unsafe shell path admitted");
        Need(!ExplorerSelection.IsSafe('r',@"r:\a") && !ExplorerSelection.IsSafe('É',@"É:\a") &&
            !ExplorerSelection.IsSafe('0',@"0:\a") && ExplorerSelection.IsSafe('R',@"R:\a\"+new string('a',254)) &&
            ExplorerSelection.IsSafe('R',@"R:\样片 🌊\a,b & c.raw"),"drive, UTF-16 and MAX_PATH boundaries");

        const string prefix=@"C:\Example\APFS Reader 0123456789abcdef0123456789abcdef";
        Need(ExplorerSelection.WithinMount(prefix,prefix+@"\Album\Travel 🌊.jpg") &&
            ExplorerSelection.WithinMount("R:",@"R:\Music") &&
            ExplorerSelection.WithinMount(prefix,prefix+"\\"+new string('x',258-prefix.Length)),
            "complete shell prefixes including the final permitted character");
        foreach(var invalid in new[]{prefix,prefix+"\\",prefix+"2\\sample",prefix+"\\..\\other",
            prefix+"\\Link.lnk\\file",prefix+"\\file:stream",prefix.ToUpperInvariant()+"\\test",
            prefix+"\\"+new string('x',259-prefix.Length),@"C:\Example\Album\Travel.jpg",@"R:\Album\Travel.jpg"})
            Need(!ExplorerSelection.WithinMount(prefix,invalid),"outside the exact shell folder");
        var dir=Directory.CreateDirectory(Path.Combine(Root,"selection-checks",Guid.NewGuid().ToString("N"),"样片 🌊")).FullName;
        var file=Path.Combine(dir,"a,b & c.txt");
        File.WriteAllText(file,"Synthetic shell selection fixture");
        char letter=dir[0];
        var owner=Thread.CurrentThread;
        var selected=new List<string>();
        int Record(string path)
        {
            if(Thread.CurrentThread==owner || Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA)
                throw new InvalidOperationException("selection requires an independent STA");
            selected.Add(path);
            return 0;
        }
        Task<ExplorerSelection> Prepare(string path,CancellationToken token=default,System.Action? prepared=null)=>
            ExplorerSelection.PrepareForCheckAsync(letter,path,token,Record,prepared);
        await Reject<ArgumentNullException>(()=>ExplorerSelection.PrepareForCheckAsync(letter,file,default,null!),"missing mock");
        await Reject<IOException>(()=>Prepare(file+":ads"),"invalid path reached shell","歧义");
        await Reject<IOException>(()=>Prepare(file+@"\child"),"regular file treated as directory","无效目录");
        await Reject<FileNotFoundException>(()=>Prepare(file+".missing"),"missing item accepted");
        await Reject<InvalidOperationException>(()=>Task.Run(()=>Prepare(file)),"MTA preparation accepted","窗口");
        foreach(var path in new[]{file,dir})
        {
            using var item=await Prepare(path);
            await Select(item);
            await Reject<ObjectDisposedException>(()=>Select(item),"reused selection");
        }
        Need(selected.SequenceEqual([file,dir]),"exact Unicode file/folder PIDL round trip");
        using(var item=await Prepare(file))
        {
            item.Dispose();
            await Reject<ObjectDisposedException>(()=>Select(item),"disposed selection");
        }
        using(var item=await Prepare(file))
            await Reject<InvalidOperationException>(()=>Task.Run(()=>Select(item)),"cross-thread selection","窗口");
        using(var item=await ExplorerSelection.PrepareForCheckAsync(letter,file,default,_=>unchecked((int)0x80070005)))
            await Reject<IOException>(()=>Select(item),"selection failure lost","0x80070005");
        using(var source=new CancellationTokenSource())
        {
            using var item=await Prepare(file,source.Token);
            source.Cancel();
            await Reject<OperationCanceledException>(()=>Select(item),"original cancellation ignored");
            await Reject<OperationCanceledException>(()=>Prepare(file,source.Token),"pre-cancel ignored");
            using var next=await Prepare(file);
            await Reject<OperationCanceledException>(()=>Select(next,source.Token),"confirmation cancellation ignored");
        }
        using(var source=new CancellationTokenSource())
        using(var release=new ManualResetEventSlim())
        {
            var started=new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending=Prepare(dir,source.Token,()=>
            {
                started.SetResult(Thread.CurrentThread);
                if(!release.Wait(10000))throw new TimeoutException();
            });
            var worker=await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Need(worker!=owner && worker.IsBackground && worker.GetApartmentState()==ApartmentState.STA,"background STA");
                source.Cancel();
                await Reject<OperationCanceledException>(()=>pending.WaitAsync(TimeSpan.FromSeconds(2)),"late PIDL returned");
                await Reject<IOException>(()=>Prepare(file),"second worker entered during cancellation","上一项");
            }
            finally{release.Set();}
            Need(await Task.Run(()=>worker.Join(5000)),"canceled STA did not exit");
        }
        using(var item=await Prepare(file))
            await Reject<IOException>(()=>item.SelectAsync(default,()=>false),"stale mount sent to Shell","挂载已变化");
        using(var release=new ManualResetEventSlim())
        {
            var entered=new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var item=await ExplorerSelection.PrepareForCheckAsync(letter,file,default,_=>
            {
                entered.SetResult(Thread.CurrentThread);
                return release.Wait(5000)?0:unchecked((int)0x80004005);
            });
            var sending=Select(item);
            try
            {
                var worker=await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await System.Windows.Threading.Dispatcher.Yield();
                Need(worker!=owner && !sending.IsCompleted && ExplorerSelection.Busy,"responsive dispatcher during blocked submission");
                await Reject<IOException>(()=>Prepare(file),"second worker admitted during Shell handoff","上一项");
            }
            finally{release.Set();}
            await sending;
        }
        Need(selected.SequenceEqual([file,dir]),"unconfirmed item selected");
        using(var item=await Prepare(file))await Select(item);
        Need(selected.SequenceEqual([file,dir,file]),"worker slot unavailable after cancellation");
        Console.WriteLine("PASS  Explorer PIDL file/folder round trips, validation, single-use STA and cancellation, mock selection only");
    }
}
