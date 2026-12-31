using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Tests;

internal static partial class Suite
{
    static string CopyHash(string path)
    {
        using var file=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    public static void ExistingSparseCopy()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"checkout-local copies");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch("sparse-copy-"));
        int start=count;
        string root=folder.Folder;
        string name=Path.Combine(root,"result.apfs");
        Require(Path.GetDirectoryName(root)==scratch.Folder && !Directory.EnumerateFileSystemEntries(root).Any(),
            "new sparse test folder");
        const int unit=CopyLayout.Unit;
        var g=ChunkLayout.For(192);
        int inside=10*unit/Bs,last=g.Blocks-1;
        using var seed=GeneratedBase(g);
        byte[] a=new byte[Bs],b=new byte[Bs];
        a[33]=20;b[^1]=70;
        using var source=seed.Overlay(new Dictionary<int,byte[]>{{inside,a},{last,b}});
        var image=ExistingVolume.InspectGenerated(source);
        Require(image.Available(inside) && image.Available(last),"both test bytes are outside the live filesystem");
        using(var stop=new CancellationTokenSource())
            Reject<OperationCanceledException>(()=>new CopyLayout(image,stop.Token,(at,_)=>
            {
                if(at==16L*MiB)stop.Cancel();
            }),"cancellation while hashing");
        var plan=new CopyLayout(image);
        Require(plan.Length==g.Length && plan.RequiredBytes==3L*unit && plan.Digest==source.Sha256() &&
            plan.Holes().SequenceEqual(new[]{((long)unit,9L*unit),(11L*unit,g.Length-12L*unit)}),
            "charge the first band and both distant markers");
        FreshImageFile.RequireRoom(plan.RequiredBytes+FreshImageFile.ReserveBytes,plan.RequiredBytes);
        Reject<IOException>(()=>FreshImageFile.RequireRoom(plan.RequiredBytes+FreshImageFile.ReserveBytes-1,
            plan.RequiredBytes),"one byte short");
        Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(name,plan.Length,
            ImageAllocation.SparseCopy),"copy plan required");
        Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(name,plan.Length-unit,
            ImageAllocation.SparseCopy,copy:plan),"wrong capacity");
        Reject<InvalidOperationException>(()=>WorkspaceFileGuard.StageSparse(name,plan.Length,
            ImageAllocation.SparseStage,copy:plan),"cannot attach copy map to live stage");
        Require(!Directory.EnumerateFileSystemEntries(root).Any(),"invalid plans leave no file");

        var bytes=new byte[unit];
        source.Read(0,bytes);
        Reject<InvalidDataException>(()=>plan.Match(1,bytes),"unbound position");
        Reject<InvalidDataException>(()=>plan.Match(0,bytes.AsSpan(0,unit-1)),"short band");
        Reject<InvalidDataException>(()=>plan.Match(plan.Length,bytes),"end of file");
        Reject<InvalidDataException>(()=>plan.Match(10L*unit,bytes),"misdirected data");
        using(var stage=FreshImageFile.CreateCopy(name,plan))
        {
            bytes[^1]^=1;
            Reject<InvalidDataException>(()=>stage.Append(bytes),"changed data before append");
            Reject<InvalidOperationException>(()=>stage.Commit(),"changed data cannot publish");
            Require(stage.Written==0 && File.Exists(stage.PartialPath) && !File.Exists(name),"first band not accepted");
        }
        using(var stage=FreshImageFile.CreateCopy(name,plan))
        {
            source.Read(0,bytes);
            stage.Append(bytes);
            Array.Clear(bytes);bytes[^1]=1;
            Reject<InvalidDataException>(()=>stage.Append(bytes),"a zero band became nonzero");
            Reject<InvalidOperationException>(()=>stage.Commit(),"unplanned data cannot publish");
            Require(stage.Written==unit && !File.Exists(name),"second band not accepted");
        }
        using(var stage=FreshImageFile.CreateCopy(name,plan))
        {
            for(long at=0;at<g.Length;at+=unit)
            {
                image.CopyTo(at,bytes);
                var band=plan.Match(at,bytes);
                long remaining=at==0?3L*unit:at<=10L*unit?2L*unit:unit;
                Require(band.Bytes==remaining && band.Skip==(at!=0 && at!=10L*unit && at!=g.Length-unit),
                    "reserve all remaining data at "+at);
                stage.Append(bytes);
            }
            using(var file=stage.Seal())
            {
                Require(stage.Sha256==plan.Digest && file.Length==plan.Length,"complete logical digest");
                file.Read((long)inside*Bs,bytes.AsSpan(0,Bs));
                Require(bytes.AsSpan(0,Bs).SequenceEqual(a),"preserved free-space data");
                file.Read(plan.Length-Bs,bytes.AsSpan(0,Bs));
                Require(bytes.AsSpan(0,Bs).SequenceEqual(b),"preserved final byte");
                var box=new Container(file);
                var view=box.Inspect(box.Latest);
                Require(view.CheckSpace(view.Read(view.Volumes.Single())).Consistent,"reopen staged APFS");
            }
            Require(!File.Exists(name),"publish separately");
            stage.Commit();
        }
        Reject<IOException>(()=>FreshImageFile.CreateCopy(name,plan).Dispose(),"existing name");
        long allocated=Allocated(name);
        Require(File.GetAttributes(name).HasFlag(FileAttributes.SparseFile) &&
            allocated>0 && allocated<=plan.RequiredBytes && CopyHash(name)==plan.Digest,"sparse copy and digest");
        Console.WriteLine($"SPARSE  {Path.GetFileName(root)} {plan.Length} {allocated} {plan.Digest}");
        Console.WriteLine($"PASS  {count-start} existing sparse copy checks");
    }
}
