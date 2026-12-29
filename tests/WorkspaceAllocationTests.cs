using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        // Call the managed WinFsp boundary, including independent queries.
        // No FileSystemHost, drive letter or physical device is needed.
        static void AllocationCases(Action<string,Action<Lab>,string?,bool> run)
        {
            static void Info(Lab lab,FileContext h,ulong bytes,ulong allocated,string stage)
            {
                Require(lab.Fs.GetFileInfo(h.Node,h.Desc,out var current)==0 &&
                    current.FileSize==bytes && current.AllocationSize==allocated,
                    $"{stage}: expected {bytes}/{allocated}, got {current.FileSize}/{current.AllocationSize}");
                Require(allocated>=bytes && allocated%4096==0,"allocation boundary");
            }

            run("allocation-before-overwrite",lab=>
            {
                const ulong full=(ulong)Apfs.Mount.WorkspaceData.Page*Apfs.Mount.WorkspaceData.MaxBlocks;
                lab.Space=64L<<30;
                var h=lab.New(@"\original");
                Require(lab.Put(h,[3,1,4,1])==0 &&
                    lab.Fs.SetFileSize(h.Node,h.Desc,8192,true,out _)==0,"seed existing data and hint");
                long before=lab.Log.FileBytes,generation=lab.Tree.Generation;
                Require(lab.Fs.Overwrite(h.Node,h.Desc,0,true,full+4096,out _)==STATUS_FILE_TOO_LARGE,
                    "never truncate before rejecting an impossible allocation");
                Require(lab.Fs.Create(@"\too-large",0,Edit,0,[],full+4096,out _,out _,out _,out _)==
                    STATUS_FILE_TOO_LARGE && lab.Tree.Find(@"\too-large")==null,"no phantom entry on a rejected copy");
                Info(lab,h,4,8192,"refused overwrite preserves old allocation");
                Require(lab.Tree.Generation==generation && lab.Log.FileBytes==before &&
                    lab.Bytes(h) is [3,1,4,1] && lab.Stops==0,"original and log unchanged");
                Require(lab.Fs.Create(@"\limit",0,Edit,0,[],full,out var node,out var desc,out var accepted,out _)==0 &&
                    accepted.AllocationSize==full && accepted.FileSize==0,"exact dense limit, no data written");
                Require(lab.Fs.SetFileSize(node,desc,full+4096,true,out _)==STATUS_FILE_TOO_LARGE,
                    "cannot promise a larger dense allocation on the new file");
                Info(lab,new(node,desc),0,full,"failed growth preserves the smaller hint");
                Require(lab.Fs.SetFileSize(node,desc,full+4096,false,out var sparse)==0 &&
                    sparse.FileSize==full+4096 && lab.Put(new(node,desc),[42],full)==0,
                    "a logical hole and a single distant page still fit");
                lab.Close(new(node,desc),CleanupSetAllocationSize);
                lab.Close(h);
            },null,false);

            run("allocation-framing",lab=>
            {
                var h=lab.Open(@"\dir\file");
                var alias=lab.Open(@"\hardlink");
                byte[] original=lab.Bytes(h);
                long before=lab.Log.FileBytes,generation=lab.Tree.Generation;
                const ulong page=65536;
                lab.Space-=lab.Tree.FreeBytes-(long)page;
                Require(lab.Tree.FreeBytes==(long)page,"space for payload but missing a journal record");
                Require(lab.Fs.Overwrite(h.Node,h.Desc,0,false,page,out _)==STATUS_DISK_FULL &&
                    lab.Fs.Create(@"\copy",0,Edit,0,[],page,out _,out _,out _,out _)==STATUS_DISK_FULL,
                    "framing is included before replacing or creating a file");
                Require(lab.Tree.Find(@"\copy")==null && lab.Tree.Generation==generation && lab.Log.FileBytes==before &&
                    lab.Bytes(h).SequenceEqual(original) && lab.Bytes(alias).SequenceEqual(original),
                    "both names and journal remain unchanged");
                lab.Space+=4096;
                Require(lab.Fs.Create(@"\copy",0,Edit,0,[],page,out var node,out var desc,out _,out _)==0 &&
                    lab.Put(new(node,desc),new byte[page])==0,"one full page fits with all 17 records");
                lab.Close(new(node,desc));
                lab.Close(h);lab.Close(alias);
            },null,false);

            run("allocation-grow-existing",lab=>
            {
                const ulong limit=16UL<<30;
                lab.Space=64L<<30;
                var h=lab.New(@"\part");
                Require(lab.Put(h,[11,22])==0,"partial first page");
                long before=lab.Log.FileBytes,generation=lab.Tree.Generation;
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,limit+4096,true,out _)==STATUS_FILE_TOO_LARGE,
                    "existing bytes cannot bypass the dense page limit");
                Info(lab,h,2,4096,"allocation refused");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,limit,true,out _)==0 &&
                    lab.Bytes(h) is [11,22] && lab.Log.FileBytes==before && lab.Tree.Generation==generation,
                    "the already present last row is reused");
                Info(lab,h,2,limit,"exact limit");
                lab.Close(h,CleanupSetAllocationSize);
            },null,false);

            run("allocation-grow-tail",lab=>
            {
                var h=lab.New(@"\tail");
                Require(lab.Put(h,[8],65531)==0,"almost full page");
                long before=lab.Log.FileBytes,generation=lab.Tree.Generation;
                lab.Space-=lab.Tree.FreeBytes-18*4096;
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,65537,true,out _)==STATUS_DISK_FULL,
                    "charge both the rewritten partial page and the new aligned tail");
                Info(lab,h,65532,65536,"framing refusal");
                lab.Space+=4096;
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,65537,true,out _)==0 &&
                    lab.Tree.Generation==generation && lab.Log.FileBytes==before && lab.Stops==0,
                    "enough for all 19 records");
                Info(lab,h,65532,69632,"two-page allocation");
                Require(lab.Put(h,new byte[4100],end:true)==0 && lab.Bytes(h)[65531]==8,
                    "the exact append fits with previous data intact");
                lab.Close(h);
            },null,false);

            run("allocation-grow-sparse",lab=>
            {
                const ulong hole=23UL<<30,limit=16UL<<30;
                lab.Space=64L<<30;
                var h=lab.New(@"\distant");
                Require(lab.Put(h,[55])==0 && lab.Fs.SetFileSize(h.Node,h.Desc,hole,false,out _)==0,
                    "one page followed by a large logical hole");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,hole+limit,true,out _)==STATUS_FILE_TOO_LARGE,
                    "a distant existing page still consumes one row");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,hole+limit-65536,true,out _)==0,
                    "charge the appended suffix and do not fill the existing hole");
                Info(lab,h,hole,hole+limit-65536,"distant suffix");
                byte[] actual=[0];
                Require(lab.Get(h,actual,out uint got)==0 && got==1 && actual[0]==55,"preserve first byte");
                lab.Close(h);
            },null,false);

            run("allocation-create",lab=>
            {
                Require(lab.Fs.Create(@"\new",0,Edit,0,[],12288,out var n,out var d,out var created,out _)==0 &&
                    created.FileSize==0 && created.AllocationSize==12288,"initial allocation");
                var h=new FileContext(n,d);
                Info(lab,h,0,12288,"repeated create query");
                var other=lab.Open(@"\new",R);
                long revision=lab.Tree.Generation;
                Require(lab.Fs.SetFileSize(n,d,16384,true,out var a)==0 && a.FileSize==0 && a.AllocationSize==16384 &&
                    lab.Tree.Generation==revision,"an advisory allocation never writes content");
                Info(lab,other,0,16384,"another handle");
                lab.Close(other);
                Require(lab.Put(h,[8,9,10])==0 && lab.Fs.Flush(n,d,out var flushed)==0 &&
                    flushed.FileSize==3 && flushed.AllocationSize==16384,"write and flush within allocation");
                Require(lab.Fs.SetBasicInfo(n,d,0x20,0,0,0,0,out var basic)==0 &&
                    basic.AllocationSize==16384 && lab.Fs.Rename(n,d,@"\new",@"\renamed",false)==0,
                    "metadata and rename retain allocation");
                var root=lab.Open(@"\",R,Directory);
                Require(lab.Fs.GetDirInfoByName(root.Node,root.Desc,"renamed",out _,out var dir)==0 &&
                    dir.FileSize==3 && dir.AllocationSize==16384,"directory information");
                lab.Close(root);
                revision=lab.Tree.Generation;
                lab.Close(h,CleanupSetAllocationSize);
                var read=lab.Open(@"\renamed",R);
                Info(lab,read,3,4096,"cleanup returns unused units");
                Require(lab.Tree.Generation==revision && lab.Bytes(read) is [8,9,10],"cleanup does not journal a reservation");
                lab.Close(read);
            },null,false);

            run("allocation-shared",lab=>
            {
                var h=lab.Open(@"\hardlink");
                var other=lab.Open(@"\dir\file");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,12288,true,out _)==0,"reserve through hard link");
                Info(lab,other,16,12288,"same data through a second name");
                Require(lab.Fs.SetFileSize(other.Node,other.Desc,4100,false,out var grown)==0 &&
                    grown.FileSize==4100 && grown.AllocationSize==12288,"growth within reservation");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,2,false,out var shorter)==0 &&
                    shorter.FileSize==2 && shorter.AllocationSize==12288,"EOF and allocation are independent");
                Require(lab.Put(other,[17],12288)==0,"write past allocation");
                Info(lab,h,12289,16384,"next allocation unit");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,4096,true,out var cut)==0 &&
                    cut.FileSize==4096 && cut.AllocationSize==4096,"allocation smaller than EOF");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,12289,false,out _)==0 &&
                    lab.Bytes(other).AsSpan(2).IndexOfAnyExcept((byte)0)<0,"old bytes never reappear");
                Require(lab.Fs.Overwrite(other.Node,other.Desc,0,false,8192,out var empty)==0 &&
                    empty.FileSize==0 && empty.AllocationSize==8192,"overwrite replaces prior allocation");
                Info(lab,h,0,8192,"overwrite is visible to both names");
                lab.Close(other);lab.Close(h,CleanupSetAllocationSize);
            },null,false);

            run("allocation-replace",lab=>
            {
                var previous=lab.New(@"\save");
                var pending=lab.New(@"\save.tmp");
                Require(lab.Put(previous,[10])==0 && lab.Put(pending,[20,30])==0 &&
                    lab.Fs.SetFileSize(previous.Node,previous.Desc,8192,true,out _)==0 &&
                    lab.Fs.SetFileSize(pending.Node,pending.Desc,16384,true,out _)==0 &&
                    lab.Fs.Rename(pending.Node,pending.Desc,@"\save.tmp",@"\save",true)==0,"app save with rename");
                Info(lab,previous,1,8192,"retired file and handle");
                lab.Close(previous,CleanupDelete|CleanupSetAllocationSize);
                var current=lab.Open(@"\save",R);
                Info(lab,current,2,16384,"retired cleanup leaves replacement intact");
                var root=lab.Open(@"\",R,Directory);
                object cursor=null!;
                bool seen=false;
                while(lab.Fs.ReadDirectoryEntry(root.Node,root.Desc,"*","",ref cursor,out string name,out var entry))
                {
                    if(name!="save")continue;
                    Require(!seen && entry.AllocationSize==16384 && entry.FileSize==2,"directory enumeration");
                    seen=true;
                }
                Require(seen && lab.Bytes(current) is [20,30],"visible replacement data");
                lab.Close(root);lab.Close(current);lab.Close(pending,CleanupSetAllocationSize);
            },null,false);

            run("allocation-refusal",lab=>
            {
                var h=lab.New(@"\kept");
                Require(lab.Put(h,[77])==0 && lab.Fs.SetFileSize(h.Node,h.Desc,8192,true,out _)==0,"establish allocation");
                var read=lab.Open(@"\kept",R);
                long generation=lab.Tree.Generation;
                Require(lab.Fs.SetFileSize(read.Node,read.Desc,0,true,out _)==STATUS_ACCESS_DENIED &&
                    lab.Fs.SetFileSize(h.Node,h.Desc,ulong.MaxValue,true,out _)==STATUS_FILE_TOO_LARGE,
                    "refused changes");
                lab.Space=0;
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,16384,true,out _)==STATUS_DISK_FULL &&
                    lab.Fs.Overwrite(h.Node,h.Desc,0,false,4096,out _)==STATUS_DISK_FULL &&
                    lab.Fs.SetFileSize(h.Node,h.Desc,4096,false,out _)==STATUS_DISK_FULL,
                    "reservation cannot bypass limits on actual edits");
                Info(lab,read,1,8192,"refusals do not mutate allocation");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,4096,true,out _)==0,"can release allocation without growth");
                Info(lab,read,1,4096,"release on a full backing store");
                lab.Space=1L<<30;
                Require(lab.Tree.Generation==generation && lab.Stops==0 && lab.Bytes(read) is [77] &&
                    lab.Fs.SetFileSize(h.Node,h.Desc,16384,true,out _)==0,"reusable after refusal");
                lab.Close(read);lab.Close(h);
            },null,false);
            run("allocation-reopen",lab=>
            {
                var h=lab.Open(@"\kept",R);
                Info(lab,h,1,4096,"advisory allocation is never replayed");
                Require(lab.Bytes(h) is [77],"committed bytes survive replay");
                lab.Close(h);
            },"allocation-refusal",false);
        }
    }
}
