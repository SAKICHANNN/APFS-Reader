using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ChunkContinuationTests(bool large,bool wide=false,bool huge=false,bool review64=false)
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(root) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local multi-chunk continuation tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("MULTI HISTORY  "+folder.Folder);
        if(review64)ChunkVolumeCases.History(folder.Folder,65536,10);
        else if(huge)ChunkVolumeCases.History(folder.Folder,16384,10);
        else if(wide)
        {
            ChunkVolumeCases.History(folder.Folder,4096,7);
            ChunkVolumeCases.History(folder.Folder,4096,10);
        }
        else if(large)
        {
            ChunkVolumeCases.History(folder.Folder,512,4);
            ChunkVolumeCases.History(folder.Folder,1024,7);
            ChunkVolumeCases.History(folder.Folder,512,18);
            ChunkVolumeCases.History(folder.Folder,1024,23);
        }
        else
        {
            ChunkVolumeCases.History(folder.Folder,192,2);
            ChunkVolumeCases.History(folder.Folder,192,7);
            ChunkVolumeCases.History(folder.Folder,192,10,true);
            foreach(int xid in new[]{8,9,10,11,13,16,17,26,81})
                ChunkVolumeCases.History(folder.Folder,192,xid);
        }
        Console.WriteLine($"PASS  {count-before} multi-chunk continuation checks");
    }

    static partial class ChunkVolumeCases
    {
        // Exercise actual ImageSource leases without spending a GiB on each
        // synthetic input. These fixture files never serve as writable stages.
        static string ImageFixture(string path,ChunkVolume plan,Action<long,byte[]>? inject=null,
            NativeDiskLayout? disk=null)
        {
            const uint SetSparse=0x900c4;
            using var h=File.OpenHandle(path,FileMode.CreateNew,FileAccess.ReadWrite,
                FileShare.None,FileOptions.RandomAccess);
            if(!DeviceIoControl(h,SetSparse,IntPtr.Zero,0,IntPtr.Zero,0,out _,IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Require(File.GetAttributes(h).HasFlag(FileAttributes.SparseFile),"sparse before extension");
            Require(disk==null || disk.PartitionBytes==plan.View.Length,"fixture geometry");
            var frame=disk==null?null:new GptEnvelope(disk);
            long start=disk?.PartitionStart??0,total=disk?.DiskBytes??plan.View.Length;
            RandomAccess.SetLength(h,total);
            int written=0;
            var window=new byte[MiB];
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if(frame!=null)
            {
                RandomAccess.Write(h,frame.Leading,0);
                hash.AppendData(frame.Leading);
            }
            for(long offset=0;offset<plan.View.Length;offset+=window.Length)
            {
                plan.View.Read(offset,window);
                inject?.Invoke(offset,window);
                hash.AppendData(window);
                const int stride=65536;
                for(int i=0;i<window.Length;i+=stride)
                {
                    var piece=window.AsSpan(i,stride);
                    if(!piece.ContainsAnyExcept((byte)0))continue;
                    if((written+=stride)>32*MiB)throw new IOException("sparse fixture write limit");
                    RandomAccess.Write(h,piece,start+offset+i);
                }
            }
            if(frame!=null)
            {
                RandomAccess.Write(h,frame.Trailing,start+plan.View.Length);
                hash.AppendData(frame.Trailing);
            }
            RandomAccess.FlushToDisk(h);
            Require(RandomAccess.GetLength(h)==total,"sparse lease length");
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        // Multi-page catalogs, high IDs with gaps, an old deleted maximum,
        // a replacement inode and extents crossing a 128 MiB bitmap boundary.
        static ChunkVolume Complex(ChunkVolume plan,int xid)
        {
            ulong stamp=T+(ulong)xid*1000;
            var rows=new List<ChunkItem>
            {
                new(330,2,"图片",0,null,T,stamp,stamp,T),
                new(125,2,"目录",0,null,T,T,T,T),
                new(19,xid%2==0?330UL:125UL,"持久文件.bin",2*MiB+33,
                    (at,b)=>Pattern(xid,at,b),T,stamp,stamp,T)
            };
            for(int i=0;i<87;i++)
            {
                int n=i;
                rows.Add(new((ulong)(500+n*2),330,$"照片-{n:000}.jpg",1031+n,(at,b)=>Pattern(n,at,b),
                    T,T,T,T));
            }
            if(xid<=4)rows.Add(new(998,125,"删除.bin",0,(at,b)=>0,T,T,T,T));
            if(xid>=11)rows.Add(new(1020,125,"删除.bin",0,(at,b)=>0,stamp,stamp,stamp,T));
            return plan.Next(stamp,rows);
        }

        static string ChangeReceipt(string key,Action<byte[]> edit)
        {
            var b=Convert.FromBase64String(key.Replace('-','+').Replace('_','/'));
            edit(b);
            SHA256.HashData(b.AsSpan(0,124),b.AsSpan(124));
            return Convert.ToBase64String(b).Replace('+','-').Replace('/','_');
        }

        // Deliberately cross the 16-bit slot boundary, including the
        // highest nibble of both halves in the packed length pair. Actual
        // APFS data is nonempty at both ends. Keep NTFS test input sparse.
        static int WidePages(int mib,int xid)=>mib==65536?ReviewPages(xid):mib==16384?xid switch
        {
            // Mix both halves of an 8 x 20-bit receipt. Last two retained
            // files cross signed 32-bit offsets, and XID 10 fills the quota.
            3=>1,4=>65536,5=>3,6=>131072,7=>2,8=>262144,9=>524289,10=>690248,_=>3
        }:xid switch
        {
            3=>65529,4=>131073,5=>131080,6=>65528,
            7=>3,8=>65536,9=>65535,10=>131071,_=>1
        };

        static ChunkVolume WideNext(ChunkVolume prior,int xid,int? pages=null)
        {
            ulong stamp=T+(ulong)xid*1000;
            long bytes=(pages??WidePages(prior.Layout.MiB,xid))*4096L-17;
            int Body(long at,Span<byte> data)
            {
                data.Clear();
                if(at==0)data[0]=(byte)(13*xid);
                if(at+data.Length==bytes)data[^1]=(byte)(9*xid);
                if(bytes>int.MaxValue)
                {
                    for(long pos=(1L<<31)-1;pos<=(1L<<31)+1;pos++)
                        if(pos>=at && pos<at+data.Length)data[(int)(pos-at)]=(byte)(xid*7+pos-(1L<<31));
                }
                if(bytes>uint.MaxValue)
                {
                    for(long boundary=1L<<32;boundary<bytes;boundary+=1L<<32)
                        for(long pos=boundary-1;pos<=boundary+1;pos++)
                            if(pos>=at && pos<at+data.Length)data[(int)(pos-at)]=(byte)(xid*9+pos-boundary);
                }
                return data.Length;
            }
            return prior.Next(stamp,[new(16,2,"large.bin",bytes,Body,T,stamp,stamp,T)]);
        }

        static void WideReceipt(ReopenSource original,ReopenReceipt r,string key)
        {
            byte[] b=Convert.FromBase64String(key.Replace('-','+').Replace('_','/'));
            Require(b.AsSpan(0,8).SequenceEqual("APFSHK03"u8),"wide receipt discriminator");
            for(int i=0;i<8;i++)
            {
                int n=0;
                for(int bit=0;bit<20;bit++)
                {
                    int pos=i*20+bit;
                    n|=((b[48+pos/8]>>(pos%8))&1)<<bit;
                }
                Require(n==WidePages((int)(r.Bytes>>20),r.Xid-7+i)+7,"independently decoded extent and seven metadata blocks");
            }
            foreach(var changed in new[]{ChangeReceipt(key,a=>a[7]=(byte)'2'),
                ChangeReceipt(key,a=>a[50]|=0x0f),ChangeReceipt(key,a=>a[67]|=0xf0)})
                Require(!ChunkVolume.MatchesHistoryKey(changed,r.Xid,r.Bytes,r.Sha256),
                    "wrong key format or geometry rejected despite a correct checksum");
            if(r.Bytes==4096L<<20)
                Require(!ChunkVolume.MatchesHistoryKey(ChangeReceipt(key,a=>a[55]^=1),r.Xid,r.Bytes,r.Sha256),
                    "one changed high bit exceeds the 4 GiB allocation limit");
            else
                Require(!ChunkVolume.MatchesHistoryKey(ChangeReceipt(key,a=>a[55]|=15),r.Xid,r.Bytes,r.Sha256),
                    "out-of-bounds high nibble exceeds the 16 GiB allocation limit");
            string stale=ChangeReceipt(key,a=>a[53]^=1);
            Require(ChunkVolume.MatchesHistoryKey(stale,r.Xid,r.Bytes,r.Sha256),"bounded but stale frame width");
            Reject<InvalidDataException>(()=>original.PrepareChunks(stale),"mismatched wide frame");
        }

        static void RejectReviewWrites(string stem,ReopenSource source,ReopenSource.ChunkContinuation replay)
        {
            string target=stem+"-prohibited.apfs";
            string[] Contents()=>Directory.GetFileSystemEntries(Path.GetDirectoryName(stem)!).Order().ToArray();
            var before=Contents();
            void Refused(Action action,string name)
            {
                try{action();}
                catch(InvalidDataException e) when(e.Message.Contains("review-only",StringComparison.Ordinal))
                {
                    Require(before.SequenceEqual(Contents()) && !File.Exists(target),
                        "review blocked before "+name);
                    return;
                }
                throw new Exception("Unexpected admission of review-only "+name);
            }
            // No writable inputs are passed. The mode check must run before
            // there is any need to inspect an edit session or destination.
            Refused(()=>source.ImportInto(null!,null!,null!),"workspace import");
            Refused(()=>source.PrepareContinuation(),"single-chunk continuation");
            Refused(()=>ChunkWorkspace.CaptureHistory(replay,null!,null!,null!,null,default,false),
                "workspace capture");
            Refused(()=>{using var active=new ChunkActiveImage(target,null!,null!,null!,replay,default);},
                "editable admission");
            Refused(()=>{using var file=FreshImageFile.StartChunkContinuation(target,replay,out _,default);},
                "stage creation");
            Reject<OperationCanceledException>(()=>FreshImageFile.StartChunkContinuation(target,replay,out _,new(true)),
                "cancellation still takes precedence");
            Require(before.SequenceEqual(Contents()) && source.Catalog.Volume.Xid==(ulong)replay.Previous.Xid,
                "review still readable with no new output");
        }

        internal static void History(string dir,int mib,int xid,bool complex=false)
        {
            ChunkVolume Make(ChunkVolume prior,int n)=>mib is 4096 or 16384 or 65536?WideNext(prior,n):
                complex?Complex(prior,n):Next(prior,n);
            var current=Create(mib);
            try
            {
                for(int step=2;step<=xid;step++)
                {
                    var next=Make(current,step);
                    current.Dispose();
                    current=next;
                }
                string stem=Path.Combine(dir,$"multi-{mib}-{xid}")+(complex?"-tree":"");
                string source=stem+".apfs";
                if(mib==65536)Console.WriteLine($"REVIEW  bytes={current.View.Length} file={ReviewPages(xid)*4096L-17}");
                string sha=ImageFixture(source,current);
                Require(sha==current.View.Sha256(),"digest of the complete test volume");
                long allocated=Allocated(source);
                Require(allocated is >0 and <=16*MiB,$"bounded synthetic volume, allocated {allocated}");
                var r=new ReopenReceipt(current.View.Length,new Guid("b0ecb916-a21e-44c8-bea7-70fb017384d0"),
                    new Guid("659e52c7-c67d-48ab-89bd-3496aa1237cd"),"相册 Lab",xid,sha);
                if(mib==192 && xid==2)
                {
                    using var readOnly=ReopenSource.ReviewHistory(source,r);
                    using var replay=readOnly.PrepareChunks();
                    RejectReviewWrites(stem,readOnly,replay);
                }
                if(mib==65536)
                {
                    foreach(long delta in new[]{-4096L,4096L})
                        Reject<InvalidDataException>(()=>ReopenSource.Open(source,r with{Bytes=r.Bytes+delta}),
                            "nearby unsupported image capacity");
                    using var editable=ReopenSource.Open(source,r);
                    editable.RequireEditableCopy();
                    var row=ReopenEntries.Extract(editable.Selection,editable.Catalog).Single();
                    byte[] tail=new byte[1];
                    Require(row.Name=="large.bin" && row.Length==11_318_484_975 &&
                        row.Read!(row.Length-1,tail)==1 && tail[0]==90,
                        "verified 64 GiB import source including the final unaligned byte");
                    Console.WriteLine($"REVIEW  sparseBytes={allocated} sha256={sha}");
                }
                using(var original=mib==65536?ReopenSource.ReviewHistory(source,r):ReopenSource.Open(source,r))
                {
                    Reject<OperationCanceledException>(()=>original.PrepareChunks(cancel:new(true)),
                        "cancel before any continuation");
                    Reject<InvalidDataException>(()=>original.PrepareChunks("unused"),"unexpected key");
                    string? key=xid<=7?null:current.HistoryKey(sha);
                    if(key!=null)
                    {
                        Require(key.Length==208 && ChunkVolume.MatchesHistoryKey(key,xid,current.View.Length,sha) &&
                            !ChunkVolume.MatchesHistoryKey(key,xid-1,current.View.Length,sha) &&
                            !ChunkVolume.MatchesHistoryKey(key,xid,current.View.Length,sha[..63]+"h") &&
                            !VolumeTransaction.MatchesHistoryKey(key,xid,current.View.Length,sha),
                            "multi-chunk publication key version, digest and generation");
                        Reject<InvalidDataException>(()=>original.PrepareChunks(),"missing late key");
                        if(mib is 4096 or 16384)WideReceipt(original,r,key);
                        if(mib==65536)ReviewReceipt(original,r,key);
                    }
                    if(xid==8 && key!=null)
                    {
                        foreach(int at in new[]{50,52,56,60,68,76,84,92,100})
                        {
                            var stale=ChangeReceipt(key,b=>b[at]++);
                            Require(ChunkVolume.MatchesHistoryKey(stale,xid,r.Bytes,r.Sha256),
                                "well-formed stale publication field "+at);
                            Reject<InvalidDataException>(()=>original.PrepareChunks(stale),"false publication history "+at);
                        }
                    }
                    if(mib==65536)Console.WriteLine("REVIEW  restore and compare successor");
                    using var restored=original.PrepareChunks(key);
                    if(mib==65536)RejectReviewWrites(stem,original,restored);
                    Require(restored.Receipt==r && restored.Lease==original && restored.InputHistoryKey==key &&
                        restored.Previous.NextObjectId==current.NextObjectId &&
                        restored.Previous.Verification==current.Verification,"identity, ID high water and file contents");
                    using var next=Make(current,xid+1);
                    using var resumed=Make(restored.Previous,xid+1);
                    Require(resumed.View.Sha256()==next.View.Sha256() && resumed.Verification==next.Verification,
                        "exact successor, including overwritten slot, queues and counters");
                    if(complex)
                    {
                        var layout=current.Layout;
                        Require(current.NextObjectId==999 && resumed.NextObjectId==1021 &&
                            Enumerable.Range(5,6).Any(i=>layout.VolumeStart(i)<ChunkLayout.ChunkSize &&
                                layout.VolumeStart(i)+512>=ChunkLayout.ChunkSize),"retired high IDs and bitmap crossing");
                    }
                    original.Verify();
                    Console.WriteLine($"MATCH  {mib} MiB  {xid} -> {xid+1}  {sha}");
                }
                if(mib!=192 || xid is not (7 or 8))return;
                void Bad(string label,Action<long,byte[]> inject,string expected)
                {
                    string target=stem+"-"+label+".apfs";
                    var changed=ImageFixture(target,current,inject);
                    Require(changed!=sha,"applied "+label);
                    Reject<InvalidDataException>(()=>ReopenSource.Open(target,r),"original receipt rejects "+label);
                    // Even with a recomputed hash matching the modified image,
                    // validation must stop before staging a single new byte.
                    using var original=ReopenSource.Open(target,r with{Sha256=changed});
                    try
                    {
                        using var rejected=original.PrepareChunks(xid>7?current.HistoryKey(changed):null);
                        throw new Exception("wrongly accepted "+label);
                    }
                    catch(InvalidDataException ex)
                    {
                        Require(ex.Message.Contains(expected,StringComparison.Ordinal),"rejection reason: "+ex.Message);
                    }
                }
                Bad("tail",(at,bytes)=>
                {
                    if(at==current.View.Length-MiB)bytes[^1]=1;
                },xid==7?"does not reproduce":"nonzero reserved tail");
                var g=current.Layout;
                int start=g.VolumeStart(xid-5),end=start+g.VolumeWidth;
                if(xid==8)
                    Bad("padding",(at,bytes)=>
                    {
                        long off=(long)start*B+17-at;
                        if(off>=0 && off<MiB)bytes[(int)off]=44;
                    },"historical stream padding");
                var apsb=Enumerable.Range(start+4,128).Select(current.View.Page)
                    .Single(page=>page.AsSpan(32,4).SequenceEqual("APSB"u8));
                foreach(int slot in new[]{start+4+256,end-3})
                    Bad("ambiguous-"+slot,(at,bytes)=>
                    {
                        long off=(long)slot*B-at;
                        if(off>=0 && off<MiB)apsb.CopyTo(bytes,(int)off);
                    },"ambiguous retired volume header");
            }
            finally{current.Dispose();}
        }
    }
}
