using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        internal static void JournalRanges(string folder)
        {
            const int length=(12<<20)+911,at=(8<<20)-1;
            const string name="clip.bin";
            var bytes=ExistingBody(4,length);
            int Read(long offset,Span<byte> part)
            {
                bytes.AsSpan((int)offset,part.Length).CopyTo(part);
                return part.Length;
            }
            using var blank=ChunkVolume.Create(192,Guid.NewGuid(),Guid.NewGuid(),"Edits",ExistingStamp-10000);
            using var populated=blank.Next(ExistingStamp,
                [new(16,2,name,length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
            var source=ExistingVolume.InspectGenerated(populated.View);
            string id=source.WorkspaceId(),path=Path.Combine(folder,"ranges.apfswork"),check;
            var target=bytes.ToArray();
            static ulong Written(ExistingVolume image)
            {
                var inode=image.Catalog.Records.Single(r=>ExistingKey(r)==0x3000000000000010);
                return ReadUInt64LittleEndian(inode.Value.AsSpan(^16));
            }
            static long[] Addresses(ExistingVolume image)=>
                ((ExtentData)image.View.Find(name)!.Data!).Parts.ToArray().SelectMany(r=>
                    Enumerable.Range(0,(int)(r.Count/4096)).Select(i=>r.Physical+i*4096L)).ToArray();
            using(var lab=new Lab(source.View,path,barrier:true,identity:id,imageAttributes:true))
            {
                var editor=new ExistingVolume.Editor(source,lab.Tree);
                lab.Barrier=editor.Flush;
                var handle=lab.Open(@"\"+name);
                ExistingVolume Save(ulong xid)
                {
                    int status=lab.Fs.Flush(handle.Node,handle.Desc,out _);
                    Require(status==0 && editor.Xid==xid && lab.Stops==0,"range flush "+lab.Counters.LastError);
                    var state=editor.Current;
                    Require(Contents(state.View,name).SequenceEqual(target),"all saved bytes");
                    return state;
                }
                var initial=Addresses(source);
                byte[] patch=[(byte)~target[at],(byte)~target[at+1]];
                Require(lab.Put(handle,patch,at)==0,"cross two workspace windows");
                patch.CopyTo(target,at);
                var first=Save(3);
                var addresses=Addresses(first);
                Require(initial.Zip(addresses).Count(p=>p.First!=p.Second)==2 &&
                    Written(first)==length+8192,"charge only two physical pages");
                ulong time=(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+ExistingStamp/100+11;
                Require(lab.Fs.SetBasicInfo(handle.Node,handle.Desc,0x20,time,time,time,time,out _)==0,
                    "metadata-only update");
                var second=Save(4);
                Require(Written(second)==Written(first) && addresses.SequenceEqual(Addresses(second)) &&
                    second.View.Find(name)!.Inode!.Modified.Word==ExistingStamp+1100,"retain stream on timestamp update");
                const int shorter=(8<<20)+23;
                Require(lab.Fs.SetFileSize(handle.Node,handle.Desc,shorter,false,out _)==0 &&
                    lab.Fs.SetFileSize(handle.Node,handle.Desc,length,false,out _)==0,"truncate and restore length");
                Array.Clear(target,shorter,length-shorter);
                var third=Save(5);
                Require(Addresses(third).Take(shorter/4096).SequenceEqual(addresses.Take(shorter/4096)) &&
                    Contents(second.View,name).AsSpan(shorter).SequenceEqual(bytes.AsSpan(shorter)),
                    "changed source limit cannot revive discarded bytes");
                Require(lab.Put(handle,[42],length-1)==0,"edit the final page");
                target[^1]=42;
                var fourth=Save(6);
                Require(Addresses(fourth).Zip(Addresses(third)).Count(p=>p.First!=p.Second)==1,"one new final page");
                lab.Close(handle);
                Require(lab.Fs.Drain() && editor.Xid==6,"clean close");
                check=lab.Log.Fingerprint!;
            }
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
            using var log=new WorkspaceLog(input,id,false);
            var receipt=WorkspaceReceipt.Capture(log,input,id,check);
            var rebuilt=ExistingVolume.Editor.Rebuild(source,log,receipt);
            Require(rebuilt.Checkpoint.Xid==3 && Contents(rebuilt.View,name).SequenceEqual(target) &&
                Contents(source.View,name).SequenceEqual(bytes),"one replay equals four incremental saves");
        }
    }
}
