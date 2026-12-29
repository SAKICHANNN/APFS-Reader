using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ReopenSlotTests()
    {
        int before=count;
        const ulong t=FreshTime+1000;
        const long capacity=32907264;
        const long length=capacity-4*4096-7;
        static int Data(long at,Span<byte> bytes)
        {
            bytes.Fill(0x54);
            return bytes.Length;
        }
        using var seed=ChunkVolume.Create(192,Guid.NewGuid(),Guid.NewGuid(),"Sample",t);
        using var filled=seed.Next(t+200,[
            new(16,2,"folder",0,null,t,t,t,t),
            new(17,16,"clip.bin",length,Data,t,t,t,t),
            new(18,2,"tag",1,Data,t,t,t,t)]);
        Require(NativeVolumes.CapacityBytes(192)==capacity &&
            NativeVolumes.MinimumImageMiB([length,1],1)==192 &&
            NativeVolumes.MinimumImageMiB([length+8,1],1)==512,"all file and name pages charged");
        var box=new Container(filled.View);
        var view=box.OpenBest();
        var catalog=view.Read(view.Volumes.Single());
        view.CheckSpace(catalog);
        var rows=ReopenEntries.Extract(view,catalog);
        Require(rows is [{Name:"folder",Read:null},{Name:"clip.bin",Parent:16,Length:length},{Name:"tag",Length:1}],
            "reopen at exact slot budget");
        byte[] last=new byte[1];
        Require(rows[1].Read!(length-1,last)==1 && last[0]==0x54,"reopened final unaligned byte");
        Reject<ArgumentOutOfRangeException>(()=>rows[1].Read!(length,last),"past logical end");
        Require(last[0]==0,"invalid reads clear the buffer");
        Reject<OperationCanceledException>(()=>ReopenEntries.Extract(view,catalog,new(true)),
            "cancel before extracting");
        Reject<InvalidDataException>(()=>ReopenEntries.Extract(box.Inspect(box.Checkpoints[1]),catalog),
            "older selection paired with the current catalog");
        var other=new Container(filled.View).OpenBest();
        Reject<InvalidDataException>(()=>ReopenEntries.Extract(other,catalog),
            "same bytes, different selection owner");
        Require(ReopenEntries.ExtractHistory(view,catalog,default).Select(r=>r.Length).SequenceEqual(rows.Select(r=>r.Length)),
            "independent history limit preserves the admitted catalog");
        Console.WriteLine($"PASS  {count-before} reopened slot checks");
    }
}
