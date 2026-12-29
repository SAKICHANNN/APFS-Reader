using System.IO;
using System.Windows;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class App:Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if(DriveController.IsWorker(e.Args))
        {
            ShutdownMode=ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(()=>DriveController.RunWorkerAsync(e.Args)));
            return;
        }
        var args=UiLanguage.Start(e.Args,System.Globalization.CultureInfo.CurrentUICulture);
        Apfs.Mount.MountRuntime.UseEnglishLabels(UiLanguage.English);
        if(DesktopWindows.Handles(args))
        {
            ShutdownMode=ShutdownMode.OnLastWindowClose;
            new DesktopWindows(this,()=>new DriveCenter(),()=>new MainWindow()).Start(args);
            return;
        }
        if(e.Args is ["--self-test"])
        {
            ShutdownMode=ShutdownMode.OnExplicitShutdown;
            int result=1;
            try{result=await new MainWindow().CheckWindow();}
            catch(Exception ex){Console.Error.WriteLine(ex);}
            Shutdown(result);return;
        }
        var w=new MainWindow();
        MainWindow=w;
        w.Loaded+=async (_,_)=>await w.InitializeAsync(args);
        w.Show();
    }
}
