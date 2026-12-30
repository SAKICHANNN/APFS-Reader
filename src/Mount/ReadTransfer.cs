using System.Runtime.InteropServices;

namespace Apfs.Mount;

internal static class ReadTransfer
{
    internal const int Window=1<<20;

    // An interrupted callback reports no bytes. Undo only the copies that
    // reached its caller, including when the last source check fails. Use
    // the existing scratch array so cleanup needs no new read-sized buffer.
    internal static void Discard(IntPtr buffer,byte[] scratch,int copied)
    {
        if(copied==0)return;
        scratch.AsSpan(0,Math.Min(copied,scratch.Length)).Clear();
        while(copied>0)
        {
            int size=Math.Min(copied,scratch.Length);
            copied-=size;
            Marshal.Copy(scratch,0,IntPtr.Add(buffer,copied),size);
        }
    }
}
