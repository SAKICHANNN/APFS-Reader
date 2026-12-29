using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Apfs.Reader;

internal static class DriveProcess
{
    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved,Desktop,Title;
        internal int X,Y,Width,Height,Columns,Rows,Fill,Flags;
        internal short Show,ReservedCount;
        internal IntPtr ReservedBytes,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo
    {
        internal IntPtr Process,Thread;
        internal int Pid,Tid;
    }
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateProcessW(string application,StringBuilder command,IntPtr processAttributes,
        IntPtr threadAttributes,bool inheritHandles,uint flags,IntPtr environment,string directory,
        ref StartupInfo startup,out ProcessInfo result);
    [DllImport("kernel32")]
    static extern bool CloseHandle(IntPtr handle);

    // Redirecting the child's standard streams alone can still leak the parent's
    // inherited write ends. Suppress ALL handle inheritance, including a shell's
    // redirected stdout/stderr, so output consumers observe EOF on manager exit.
    internal static Process Start(Guid nonce)
    {
        const uint CreateNoWindow=0x08000000;
        string exe=DrivePipe.Executable;
        if(!DrivePipe.SameInstall(exe) || exe.Contains('"') || !Path.IsPathFullyQualified(exe))
            throw new IOException("无法确认本次程序的路径。");
        // No user input, file name, device identifier or shell on this command line.
        string command="\""+exe+"\" "+DriveController.WorkerArguments(nonce,Environment.ProcessId,Apfs.Mount.MountRuntime.EnglishLabels);
        var startup=new StartupInfo{Size=Marshal.SizeOf<StartupInfo>()};
        if(!CreateProcessW(exe,new StringBuilder(command),0,0,false,CreateNoWindow,0,
            Path.GetDirectoryName(exe)!,ref startup,out var result))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var process=Process.GetProcessById(result.Pid);
            try{_=process.SafeHandle;return process;}
            catch{process.Dispose();throw;}
        }
        finally{CloseHandle(result.Thread);CloseHandle(result.Process);}
    }
}
