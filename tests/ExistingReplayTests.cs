using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        internal static void ReplayExisting(ExistingVolume source,byte[] bytes,string root)
        {
            var prefix=Path.Combine(root,source.Names+"-replay");
            string flat=prefix+".apfs",journal=prefix+".apfswork";
            using(var file=new FileStream(flat,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }

            string id=source.WorkspaceId();
            using(var session=Session.Image(flat))
            {
                var selected=session.Inspect(session.Layout.Single());
                session.Read(selected.Selection.Volumes.Single());
                session.CheckSpace();
                Require(id==session.WorkspaceIdentity(),"detached workspace and ordinary image session agree");
                Require(session.ImageCheck!.StoredSha256.Equals(source.Digest,StringComparison.OrdinalIgnoreCase),
                    "same raw bytes in both views");
            }
            string expected,planned;
            var payload=ExistingBody(12,135009);
            using(var lab=new Lab(source.View,journal,identity:id,imageAttributes:true))
            {
                lab.Log.StartFingerprint();
                var h=lab.Open(@"\dir\file");
                var moved=lab.Open(@"\empty");
                var dir=lab.New(@"\Projects",options:Directory);
                var doc=lab.New(@"\Projects\draft");
                Require(lab.Put(h,[3,2,1],5)==0 && lab.Put(doc,payload)==0 &&
                    lab.Fs.Rename(moved.Node,moved.Desc,@"\empty",@"\Projects\previous",false)==0,
                    "shared data and namespace committed together");
                lab.Close(h);lab.Close(doc);lab.Close(moved);lab.Close(dir);
                Require(lab.Fs.Drain() && lab.Stops==0,"clean close before offline save");
                expected=lab.Log.Fingerprint!;
                var receipt=WorkspaceReceipt.Capture(lab.Log,lab.File,id,expected);
                Reject<InvalidDataException>(()=>ExistingVolume.Editor.Rebuild(source,lab.Log,receipt),
                    "a writable journal cannot be used for offline save");
                Reject<InvalidDataException>(()=>new ExistingVolume.Editor(source,lab.Tree),
                    "a live editor cannot adopt a populated journal");
            }
            ExistingVolume independent,borrowed;
            long warm;
            using(var input=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None))
            using(var log=new WorkspaceLog(input,id,false))
            {
                var receipt=WorkspaceReceipt.Capture(log,input,id,expected);
                ExistingVolume Rebuild(WorkspaceReceipt r)=>ExistingVolume.Editor.Rebuild(source,log,r);
                Reject<InvalidDataException>(()=>Rebuild(receipt with{Sha256=new string('B',64)}),"wrong log check");
                Reject<InvalidDataException>(()=>Rebuild(receipt with{Generation=receipt.Generation-1}),"old generation");
                Reject<InvalidDataException>(()=>Rebuild(receipt with{SourceId=source.Digest}),"image hash is not a source ID");
                Reject<InvalidDataException>(()=>Rebuild(receipt with{Bytes=receipt.Bytes-1}),"wrong byte length");
                Reject<OperationCanceledException>(()=>ExistingVolume.Editor.Rebuild(source,log,receipt,new(true)),
                    "canceled before restoring");
                var other=bytes.ToArray();
                other[4096*Enumerable.Range(0,source.BlockCount).Last(source.Available)]^=1;
                var different=new ExistingVolume(other);
                Reject<InvalidDataException>(()=>ExistingVolume.Editor.Rebuild(different,log,receipt),
                    "changed byte in unused space rejects the binding");
                var first=Rebuild(receipt);
                planned=first.Digest;
                independent=Rebuild(receipt);
                var pin=new ExistingVolume.SourceBinding(source,default);
                borrowed=ExistingVolume.Editor.BorrowReplay(pin,log,receipt,default);
                Require(independent.JournalPages==0 && first.JournalPages==0 && borrowed.JournalPages==34 &&
                    borrowed.Digest==planned && Contents(borrowed.View,"Projects/draft").SequenceEqual(payload),
                    "pinned and independent replays have the same bytes");
                Require(first.Checkpoint.Xid==5 && first.PreviousXid==4 && first.Digest==independent.Digest &&
                    first.Volume.Uuid==source.Volume.Uuid && first.View.Find("empty")==null &&
                    first.View.Find("Projects/previous")!.ObjectId==18 &&
                    Contents(first.View,"Projects/draft").SequenceEqual(payload),"deterministic offline projection");
                var linked=Contents(source.View,"dir/file");
                new byte[]{3,2,1}.CopyTo(linked,5);
                Require(Contents(first.View,"hardlink").SequenceEqual(linked) &&
                    Contents(first.View,"dir/file").SequenceEqual(linked),"restored linked data");
                Require(receipt==WorkspaceReceipt.Capture(log,input,id,expected),"journal intact");
                warm=((ExtentData)borrowed.View.Find("Projects/draft")!.Data!).Parts[0].Physical;
                byte[] prefixBytes=new byte[7];
                borrowed.CopyTo(warm,prefixBytes);
                Require(prefixBytes.SequenceEqual(payload.Take(7)),"warm journal window");
            }
            Require(independent.Digest==planned && Contents(independent.View,"Projects/draft").SequenceEqual(payload),
                "independent replay outlives the journal");
            Reject<InvalidDataException>(()=>borrowed.CopyTo(warm,new byte[7]),"cache expires with the journal");
            Reject<InvalidDataException>(()=>_ = borrowed.Digest,"borrowed data expires with the journal");
            SaveExistingCopy(source,prefix,flat,journal,expected,planned,payload);
            Console.WriteLine($"REVISION-INPUTS  {Path.GetFileName(root)} {source.Names} {expected} {planned}");
            Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(flat)))==source.Digest &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(journal)))==expected,"both inputs intact");
        }
    }
}
