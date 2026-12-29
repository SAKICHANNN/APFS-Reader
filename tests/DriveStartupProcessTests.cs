using System.Diagnostics;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // A dedicated copy of the test executable, never a drive host or an
    // elevated process. Exercise Windows pipe EOF and 32-bit process exit codes.
    public static async Task<int> StartupFixtureWorker(string mode)
    {
        if(!Console.IsInputRedirected || !Console.IsOutputRedirected ||
            mode is not ("normal" or "uncertain" or "late"))return 2;
        Console.WriteLine("READY");
        Console.Out.Flush();
        if(Console.In.Read()!=-1)return 2;
        var signal=new ExitSignal(grace:mode=="uncertain"?50:5000);
        var failure=new OperationCanceledException();
        signal.Watch.Close(failure);
        var task=DriveController.CloseStartupAsync(new HostedDrive(),true,failure);
        if(mode!="uncertain")
        {
            await Task.Delay(mode=="late"?480:35);
            signal.Fire();
        }
        try{return await task;}
        catch(IOException){return 1;}
    }

    public static async Task DriveStartupProcesses()
    {
        var exe=Path.Combine(AppContext.BaseDirectory,"Apfs.Tests.exe");
        Require(Path.IsPathFullyQualified(exe) && File.Exists(exe) &&
            (File.GetAttributes(exe)&FileAttributes.ReparsePoint)==0,"local fixture executable");
        foreach(string mode in new[]{"normal","uncertain","late"})
        {
            var start=new ProcessStartInfo(exe)
            {
                WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                ArgumentList={"startup-fixture",mode}
            };
            using var child=Process.Start(start)??throw new IOException("No fixture worker");
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var errors=child.StandardError.ReadToEndAsync();
            var pipe=child.StandardInput.BaseStream;
            bool warning=false;
            try
            {
                Require(await child.StandardOutput.ReadLineAsync(budget.Token)=="READY","test worker entry");
                var lifecycle=new DriveStartup(pipe,async cancel=>
                {
                    await child.WaitForExitAsync(cancel);
                    return child.ExitCode;
                });
                lifecycle.SendingProof();
                try
                {
                    await lifecycle.CheckFailureAsync(new OperationCanceledException(),new(true),
                        TimeSpan.FromMilliseconds(mode=="late"?30:8000));
                }
                catch(IOException error) when(error.Message.Contains("勿拔线")){warning=true;}
                Require(!pipe.CanWrite && warning==(mode!="normal"),"real worker result after pipe close "+mode);
            }
            finally
            {
                pipe.Dispose();
                await child.WaitForExitAsync(budget.Token);
            }
            Require(string.IsNullOrEmpty(await errors) && await child.StandardOutput.ReadToEndAsync()=="" &&
                child.ExitCode==(mode=="uncertain"?1:DriveStartup.ClosedCode(false,null)),"observed process exit "+mode);
            Console.WriteLine($"{mode}  independent process {child.Id}  code {child.ExitCode:X8}  warning {warning}");
        }
        Console.WriteLine("PASS  independent cancellation worker, real pipe EOF, late and unconfirmed exits");
    }
}
