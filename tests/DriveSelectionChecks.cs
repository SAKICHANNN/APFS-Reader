using Apfs.Core;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void DriveSelectionChecks(string root,bool mount)
    {
        BufferSource Sample(string name,string digest)
        {
            var bytes=File.ReadAllBytes(Path.Combine(root,"sample",name+".apfs"));
            Require(Convert.ToHexString(SHA256.HashData(bytes))==digest,"selection fixture "+name);
            return new(bytes);
        }
        using var source=Sample("Metadata","30551A94D9B85029301C85797088D26A024FD929A9C79BAD10F67511D48E59FA");
        using var warnings=Sample("IdentityWarnings","51395429E282DE3553735F0C9B3129300012A6E47080A1941D560DEFEEAEF4B8");
        using var damaged=Sample("Adversarial","7FFD23A4348F745B4E8C89186E335BEF5E4DB28C5204B135FB2499258BFDF8C5");
        var tree=Open(source);
        var alternate=Open(source);
        var uncertain=Open(warnings);
        var boundary=Open(damaged);
        var file=tree.Find(@"精选\入选.raw")!;
        var alias=tree.Find(@"拍摄\母片.raw")!;
        var folder=tree.Find("精选")!;
        var other=tree.Find("相同内容.raw")!;
        var foreign=alternate.Find(file.Path)!;
        var large=boundary.Find(@"边界\空白大文件.bin")!;
        Require(file.ObjectId==alias.ObjectId && file.Path!=alias.Path && file.ObjectId!=other.ObjectId &&
            file.Length==other.Length && file.ObjectId==foreign.ObjectId && file.Path==foreign.Path,
            "same ID with distinct paths, same bytes with distinct IDs, identical path in independent tree");
        foreach(var entry in new[]{file,alias,folder,other,tree.Find("观察.txt")!})DriveMount.RequireSelection(tree,entry);
        Reject<IOException>(()=>DriveMount.RequireSelection(tree,foreign),"wrong tree despite same path and object ID");
        var detached=new Entry(file.Parent,file.Name,file.OriginalName,file.ObjectId,file.Kind,file.Length,
            file.CreatedUtc,file.ModifiedUtc,file.Data,null);
        Reject<IOException>(()=>DriveMount.RequireSelection(tree,detached),"unlisted object with the same parent and ID");
        Reject<IOException>(()=>DriveMount.RequireSelection(tree,tree.Root),"volume root");
        var notice=uncertain.Find("待核对.txt")!;
        Require(notice.Readable && notice.IdentityNotice!=null,"readable but warned fixture");
        Reject<IOException>(()=>DriveMount.RequireSelection(uncertain,notice),"identity notice");
        Reject<IOException>(()=>DriveMount.RequireSelection(uncertain,uncertain.Find("冲突甲.txt")!),"ambiguous record");
        var renamed=boundary.Root.Descendants().First(e=>e.Renamed && e.Readable);
        Reject<IOException>(()=>DriveMount.RequireSelection(boundary,renamed),"transformed name");
        Reject<IOException>(()=>DriveMount.RequireSelection(boundary,boundary.Find(@"边界\缺失记录")!),"missing record");
        DriveMount.RequireSelection(boundary,large);
        const FileAttributes readOnly=FileAttributes.ReadOnly;
        const uint serial=0x12ABCDEF;
        void Compare(Entry entry,FileAttributes flags=readOnly,uint observed=serial,ulong? id=null,ulong? length=null)=>
            DriveMount.RequireSelectionInfo(entry,serial,observed,id??entry.ObjectId,flags,length??(ulong)entry.Length);
        Compare(file);
        Compare(folder,readOnly|FileAttributes.Directory);
        Compare(large);
        Reject<IOException>(()=>Compare(file,observed:serial+1),"wrong volume");
        Reject<IOException>(()=>Compare(file,id:other.ObjectId),"different object, same size");
        Reject<IOException>(()=>Compare(file,id:file.ObjectId^(1UL<<40)),"file ID high bits");
        Reject<IOException>(()=>Compare(large,length:(uint)large.Length),"length high bits");
        Reject<IOException>(()=>Compare(folder),"expected directory");
        Reject<IOException>(()=>Compare(file,0),"missing read-only flag");
        foreach(var flag in new[]{FileAttributes.ReparsePoint,FileAttributes.Device,FileAttributes.Offline,FileAttributes.Directory})
            Reject<IOException>(()=>Compare(file,readOnly|flag),"invalid file flag "+flag);
        Console.WriteLine("PASS  offline selection checks, exact catalog entry, warnings, serial, ID, attributes and 64-bit size");
        DriveStopChecks(root);
        if(!mount)return;

        char letter=TemporaryLetter();
        var drive=DriveMount.Start(tree,letter);
        using(drive)
        {
            drive.Check();
            Require(drive.Ready && drive.IsMounted,"live selection drive ready");
            Reject<OperationCanceledException>(()=>drive.PinSelection(file,new(true)).Dispose(),"pre-canceled pin");
            Reject<IOException>(()=>drive.PinSelection(foreign).Dispose(),"independent catalog");
            Reject<IOException>(()=>drive.PinSelection(tree.Root).Dispose(),"mounted root");
            foreach(var entry in new[]{file,alias,folder,other})
            {
                var handle=(SafeFileHandle)drive.PinSelection(entry);
                using(handle)
                {
                    Require(!handle.IsInvalid && !handle.IsClosed,"live attribute handle");
                    Require(WinIdentity(handle,out var actual),"Windows handle query");
                    ulong size=((ulong)actual.LengthHi<<32)|actual.LengthLo;
                    Console.WriteLine($"  {entry.Path} serial={actual.Volume}/{drive.Serial} id={actual.Identity}/{entry.ObjectId} flags=0x{actual.Flags:X} size={size}");
                    Require(actual.Volume==drive.Serial && actual.Identity==entry.ObjectId &&
                        ((actual.Flags&0x10)!=0)==entry.IsFolder && (entry.IsFolder || size==(ulong)entry.Length),
                        "Windows identity and type agree with the mounted catalog");
                }
                Require(handle.IsClosed,"attribute handle released");
            }
            drive.Check();
            Require(drive.Counters.Errors==0,"no mount errors");
            Console.WriteLine($"  mount-wide observation: {drive.Counters.Reads} data reads, {drive.Counters.BytesRead} bytes");
            Reject<OperationCanceledException>(()=>drive.OpenSelectedFile(file,new(true)).Dispose(),"pre-canceled read");
            Reject<IOException>(()=>drive.OpenSelectedFile(foreign).Dispose(),"independent file cannot be read");
            Reject<IOException>(()=>drive.OpenSelectedFile(folder).Dispose(),"no data handle for a directory");
            foreach(var entry in new[]{file,alias,other})
            {
                using var pinned=drive.OpenSelectedFile(entry);
                Require(WinIdentity(pinned,out var pinnedInfo) && pinnedInfo.Volume==drive.Serial &&
                    pinnedInfo.Identity==entry.ObjectId && RandomAccess.GetLength(pinned)==entry.Length,
                    "same selected handle exposes expected file identity and size");
                var expected=new byte[(int)Math.Min(256,entry.Length)];
                tree.Read(entry,0,expected);
                var actual=new byte[expected.Length];
                Require(RandomAccess.Read(pinned,actual,0)==expected.Length && actual.SequenceEqual(expected),
                    "read header on verified handle");
            }
            Console.WriteLine("PASS  selected read handles on three files including an alias");
            // Use this same owned fixture handle. Inject only an observed
            // serial mismatch, never a replacement drive or a device change.
            using(var held=(SafeFileHandle)drive.PinSelection(file))
            {
                Require(WinIdentity(held,out var actual) && actual.Volume==drive.Serial,"live serial before fault injection");
                Reject<IOException>(()=>drive.ConfirmSelection(file,actual.Volume^1,actual.Identity,
                    (FileAttributes)actual.Flags,((ulong)actual.LengthHi<<32)|actual.LengthLo),"injected volume mismatch");
                Require(!drive.Ready && drive.StopRequested.IsCompleted && drive.Counters.Errors>=1,
                    "identity failure prevents new selection before handle release");
            }
            Require(SpinWait.SpinUntil(()=>!drive.IsMounted,5000),"automatic stop after releasing the real attribute handle");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"selection drive released");
        Require(!drive.Ready && !drive.IsMounted,"stopped selection drive inactive");
        Reject<ObjectDisposedException>(()=>drive.PinSelection(file).Dispose(),"stale mount");
        Reject<ObjectDisposedException>(()=>drive.OpenSelectedFile(file).Dispose(),"stale file selection");
        Console.WriteLine("PASS  WinFsp selection handles, injected serial mismatch, automatic release and stale mount rejection");
    }
}
