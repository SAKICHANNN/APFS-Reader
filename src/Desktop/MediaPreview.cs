using Apfs.Core;
using Apfs.Mount;
using Apfs.Export;
using Apfs.Reader;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Apfs.Desktop;

public partial class MainWindow
{
    internal Task PendingThumbnail {get;private set;}=Task.CompletedTask;
    Task<string?>? mediaDialog;
    CancellationTokenSource? mediaRequest;
    int extracting;

    void DismissMedia()
    {
        mediaRequest?.Cancel();
        if(mediaDialog!=null && question?.Task==mediaDialog)Answer(null);
    }

    static bool MediaExtension(Entry e)=>!e.IsFolder &&
        Path.GetExtension(e.Name).ToUpperInvariant() is ".JPEG" or ".JPG" or ".MP4";
    static bool MediaAllowed(DriveMount drive,Entry entry)=>entry is {Readable:true,IsFolder:false,Length:>=16} &&
        SafeDrivePath(entry,drive.Root.Length-1) && ShellThumbnail.IsSafe(drive,drive.Root[..^1]+entry.Path);

    void UpdateMediaMenu(bool ready)
    {
        var entry=Listing.SelectedItems.Count==1?(Listing.SelectedItems[0] as FileRow)?.Entry:null;
        ThumbnailMenu.Visibility=VisibleIf(entry!=null && MediaExtension(entry));
        var group=Reader?.Mount;
        bool available=ready && group is {Ready:true,Reference:null} && entry!=null &&
            MediaAllowed(group.Current,entry) && PathCapture==null && RevealCapture==null;
        bool busy=Volatile.Read(ref extracting)!=0 || !PendingThumbnail.IsCompleted || revealRequest!=null;
        ThumbnailMenu.IsEnabled=available && !busy;
        ThumbnailMenu.ToolTip=busy?"上一项仍在处理中。":group?.Reference!=null?
            "为避免混用两个版本的缩略图，请只挂载一个卷。":group?.Ready!=true?
            "先只读挂载当前卷，再从所选文件重新提取。":!available?
            "仅限路径明确、正文可读的 JPEG 和 MP4。":
            "从当前文件重新提取一张缩略图。Windows 可能缓存这张图。";
    }

    void RequestThumbnail(object sender,RoutedEventArgs e)
    {
        if(PendingThumbnail.IsCompleted && Volatile.Read(ref extracting)==0 && revealRequest==null)
            PendingThumbnail=Protect(ShowThumbnail);
    }

    async Task<string?> MediaCard(string title,IEnumerable<UIElement> lines,(string,string)[] actions,bool warning=false)
    {
        var prompt=Ask(title,warning?"\uE7BA":"\uE91B",lines,actions,warning);
        mediaDialog=prompt;
        try{return await prompt;}
        finally{if(mediaDialog==prompt)mediaDialog=null;}
    }

    internal Task<string?> MediaProblem(string full,string origin,ShellThumbnail.ExtractionFailure failure)=>
        MediaCard("未能提取缩略图",[
            Body(failure.Message),
            Facts(("所选文件",DirectoryIndex.Label(full)),("来源",origin),
                ("系统返回值",$"0x{failure.HResult:X8}")),
            Body("没有用旧图替代。仅凭此结果无法判断文件是否损坏。需要核对内容时，请使用校验复制并对照可信摘要。")],
            failure.CanRetry?[("back","关闭"),("again","再试一次")]:[("back","关闭")],true);

    async Task ShowThumbnail()
    {
        if(!ListingAvailable || PathCapture!=null || RevealCapture!=null ||
            Listing.SelectedItems.Count!=1 || Listing.SelectedItem is not FileRow row ||
            Reader is not {Catalog:{} tree,Mount:{Ready:true,Reference:null} group} session ||
            !MediaAllowed(group.Current,row.Entry))return;
        var entry=row.Entry;
        var drive=group.Current;
        var listing=PendingListing;
        string full=drive.Root[..^1]+entry.Path;
        string view=tree.Snapshot is {} snapshot?$"快照 {snapshot.Xid}":$"卷版本 {tree.Volume.Xid}";
        string origin=$"{DirectoryIndex.Label(tree.Volume.Name)}  ·  {view}";
        bool Mounted()=>group.Ready && !tree.Faulted && !session.Failed && session.Mount==group;
        bool Active()=>Mounted() && session==Reader && tree==Current && listing==PendingListing &&
            ListingAvailable && Listing.SelectedItems.Count==1 && ReferenceEquals(row,Listing.SelectedItem);

        // Do not open the item or initialize codecs merely to enable a menu.
        var answer=await MediaCard("从当前文件提取缩略图",[
            Body("换卷后，资源管理器可能仍显示之前的图片。这里会让 Windows 忽略旧缩略图，重新读取所选文件。"),
            Facts(("所选文件",DirectoryIndex.Label(full)),("来源",origin),("大小",Display.Size(entry.Length))),
            Body("只处理这一项。Windows 可能将缩略图保存在本机缓存，卸载后也可能保留。仅在信任此媒体来源时继续。")],
            [("back","取消"),("read","提取这一张")]);
        if(answer!="read" || !Active())return;

        async Task<BitmapSource> Extract(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            tree.Verify(true,token);
            group.Check();
            BitmapSource image;
            using(var file=drive.OpenSelectedFile(entry,token))
            {
                image=await ShellThumbnail.ExtractAsync(drive,full,file,Mounted,token).ConfigureAwait(false);
            }
            // A Shell extraction is not a content verification. Only confirm
            // that the same item and session still exist before display.
            token.ThrowIfCancellationRequested();
            tree.Verify(true,token);
            group.Check();
            using var verified=drive.PinSelection(entry,token);
            token.ThrowIfCancellationRequested();
            return image;
        }

        async Task<BitmapSource> Request(CancellationToken ct,IProgress<ScanProgress> _progress)
        {
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
            mediaRequest=stop;
            var token=stop.Token;
            try
            {
                if(Interlocked.Exchange(ref extracting,1)!=0)throw new IOException("上一张缩略图尚未处理完毕。");
                var operation=Task.Run(async ()=>
                {
                    try{return await Extract(token).ConfigureAwait(false);}
                    finally{Volatile.Write(ref extracting,0);}
                });
                // The OS call is synchronous. On cancellation dismiss the UI,
                // but keep the verified handle and single-worker guard alive
                // until COM and the file handle are released by the worker.
                try{return await operation.WaitAsync(token);}
                catch(OperationCanceledException)
                {
                    _=operation.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
                    throw;
                }
            }
            finally{if(mediaRequest==stop)mediaRequest=null;}
        }

        BitmapSource result;
        while(true)
        {
            try
            {
                result=await Work("正在提取缩略图","正在核实盘符与文件编号。已提交给 Windows 的提取可能在取消后继续完成。",Request);
                break;
            }
            catch(OperationCanceledException)
            {
                Toast("已停止等待。Windows 可能仍在处理这张图。");return;
            }
            catch(ShellThumbnail.ExtractionFailure failure)
            {
                if(!Active() || await MediaProblem(full,origin,failure)!="again" || !failure.CanRetry || !Active())return;
            }
        }
        if(!Active())return;
        var picture=new Image{Source=result,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,
            MaxHeight=256,MaxWidth=320,HorizontalAlignment=HorizontalAlignment.Center};
        AutomationProperties.SetAutomationId(picture,"CurrentMediaThumbnail");
        AutomationProperties.SetName(picture,"本次提取的缩略图  "+DirectoryIndex.Label(entry.Name));
        var frame=new Border{Background=Brush("#F1F5FB"),CornerRadius=new CornerRadius(9),Child=picture,
            Padding=new Thickness(10),Margin=new Thickness(0,0,0,10)};
        var action=await MediaCard("本次提取的缩略图",[
            frame,Facts(("文件",DirectoryIndex.Label(full)),("来源",origin),
                ("缩略图尺寸",$"{result.PixelWidth} × {result.PixelHeight} 像素")),
            Body("预览不能证明原文件完整。资源管理器中已打开的窗口可能仍显示旧图。")],
            [("back","关闭"),("locate","在资源管理器中定位")]);
        if(action=="locate" && Active())
        {
            PendingReveal=Reveal();
            await PendingReveal;
        }
    }
}
