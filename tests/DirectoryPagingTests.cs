using Apfs.Core;
using Apfs.Mount;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void DirectoryPagingTests(string root,bool mount)
    {
        CatalogLookupChecks();
        var bytes=File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs"));
        MountRuntime.Prepare();
        Paging.Disconnect(bytes);
        Paging.Run(bytes,mount);
    }

    static class Paging
    {
        // Trip only after WinFsp or Marshal.Copy has written this request's
        // actual output buffer. No timer races, test hook or physical device.
        sealed class Signal(byte[] bytes):ISource,ISourceInterruption
        {
            public long Length=>bytes.Length;
            public void Read(long offset,Span<byte> data)=>bytes.AsSpan(checked((int)offset),data.Length).CopyTo(data);
            public nint Output;
            string? reason;
            public string? InterruptionReason
            {
                get
                {
                    if(Output!=0 && Marshal.ReadInt16(Output)!=0)reason="simulated suspend";
                    return reason;
                }
            }
            public void Dispose(){}
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Disconnect(byte[] bytes)
        {
            const int disconnected=unchecked((int)0xC000009D);
            foreach(bool page in new[]{true,false})
            {
                using var source=new Signal(bytes);
                var selection=new Container(source).OpenBest();
                var tree=selection.Read(selection.Volumes.Single());
                var stats=new MountCounters();
                var fs=new ReadOnlyFileSystem(tree,1,stats,MountRole.Single);
                var entry=tree.Find(page?"读取测试":"欢迎使用.txt")!;
                Require(fs.Open(entry.Path,0,1,out var node,out var desc,out _,out _)==0,"open before interruption");
                var output=Marshal.AllocHGlobal(4096);
                try
                {
                    Marshal.WriteInt16(output,0);
                    source.Output=output;
                    int Request(out uint n)=>page?
                        fs.ReadDirectory(node,desc,null!,null!,output,4096,out n):fs.Read(node,desc,output,0,8,out n);
                    int status=Request(out var count);
                    Require(Marshal.ReadInt16(output)!=0 && tree.Faulted && status==disconnected && count==0,
                        $"interrupted {(page?"directory":"file")} after fill: 0x{status:X8}, {count} bytes");
                    Require(Request(out count)==disconnected && count==0 && stats.BytesRead==0 && stats.Reads==0 &&
                        stats.Activity.ActiveReads==0,"subsequent request refused and no successful transfer");
                }
                finally
                {
                    source.Output=0;
                    Marshal.FreeHGlobal(output);
                    fs.Close(node,desc);
                }
            }
            Console.WriteLine("PASS  interruption after filling directory and data buffers returns zero bytes");
        }

        const int Count=100_000;
        static readonly string[] special=[
            "!start","001.JPG","001.jpg","é.jpg","e\u0301.jpg","文件名.jpg","Σ.txt","ς.txt","σ.txt",
            "日本語📷.jpg","👩\u200D💻.jpg","كلمة.jpg","a:b","a~003Ab","a\\b","AUX.txt","LPT¹.dng",
            "x\u202Ey","end.","trailing ",new string('a',231)+"📷"+new string('b',23)+".jpg","𐐀.txt","𐐨.txt"
        ];

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(byte[] bytes,bool mount)
        {
            using var source=new BufferSource(bytes);
            var volume=Open(source).Volume with {FileCount=Count,DirectoryCount=1};
            var root=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
            var dir=new Entry(root,"图集","图集",30,EntryKind.Folder,0,null,null,null,null);
            root.Populate([dir]);
            var names=new WinNames();
            var rows=new List<Entry>(Count);
            for(int i=0;i<Count;i++)
            {
                string raw=i<special.Length?special[i]:$"IMG_{i:D6}.dng";
                ulong id=1000+(ulong)i;
                rows.Add(new(dir,names.Assign(raw,id),raw,id,EntryKind.File,8,null,null,
                    new Inline(BitConverter.GetBytes(id),"synthetic id"),null));
            }
            var expected=rows.OrderBy(e=>e.Name,StringComparer.OrdinalIgnoreCase).ToArray();
            rows.Reverse();
            dir.Populate(rows);
            var tree=new Catalog(new Blocks(source,4096,source.Length/4096),volume,new(),root,
                new(0,0,0,Count,0,Count,Count,1,0,Count*8),false,ct=>ct.ThrowIfCancellationRequested(),
                new(true,0,0,0,0,0,0,"synthetic"),DetachedIndex.Empty,[]);
            var stats=new MountCounters();
            var fs=new ReadOnlyFileSystem(tree,2,stats,MountRole.Single);
            long reads=source.Reads;
            CursorChecks(fs,root,dir,expected);
            // Simulate even a one-entry page. Neither dot entry nor a renamed
            // child may be repeated when the next call has no cursor object.
            string? marker=null;
            for(int i=-2;i<expected.Length;i++)
            {
                object cursor=null!;
                string want=i switch {-2=>".",-1=>"..",_=>expected[i].Name};
                var target=i switch {-2=>dir,-1=>root,_=>expected[i]};
                if(!fs.ReadDirectoryEntry(dir,null!,null!,marker!,ref cursor,out var name,out var info) ||
                    name!=want || info.IndexNumber!=target.ObjectId)
                    throw new IOException($"wrong successor at {i}");
                marker=name;
            }
            object lastCursor=null!;
            Require(!fs.ReadDirectoryEntry(dir,null!,null!,marker!,ref lastCursor,out _,out _),"last child has no successor");
            var watch=Stopwatch.StartNew();
            var first=Walk(fs,dir,expected,4096).GetEnumerator();
            using(first)
            using(var second=Walk(fs,dir,expected,16384).GetEnumerator())
            {
                Require(first.MoveNext() && second.MoveNext(),"two independent first pages");
                using(var restart=Walk(fs,dir,expected,4096).GetEnumerator())
                    Require(restart.MoveNext() && restart.Current==first.Current,"restart while both walks are active");
                while(first.MoveNext() | second.MoveNext()){}
            }
            long listing=watch.ElapsedMilliseconds;
            watch.Restart();
            foreach(var e in expected)
            {
                if(fs.GetDirInfoByName(dir,null!,e.Name,out string name,out var info)!=0 ||
                    name!=e.Name || info.IndexNumber!=e.ObjectId || info.FileSize!=8 || tree.Find(e.Path)!=e)
                    throw new IOException("wrong item for "+e.Name);
            }
            Require(fs.GetDirInfoByName(dir,null!,"img_099999.DNG",out var last,out var hit)==0 &&
                last=="IMG_099999.dng" && hit.IndexNumber==100999 &&
                fs.GetDirInfoByName(dir,null!,"IMG_100000.dng",out _,out _)<0,"case variant and missing child");
            Require(source.Reads==reads && stats.Errors==0,"list and lookup need no file contents");
            Console.WriteLine($"PASS  {Count} nested entries, two paged walks in {listing} ms, exact lookups in {watch.ElapsedMilliseconds} ms");
            if(mount)Windows(tree,dir,expected);
        }

        static void CursorChecks(ReadOnlyFileSystem fs,Entry root,Entry dir,Entry[] expected)
        {
            void Next(Entry folder,string? marker,ref object cursor,string name,Entry item)
            {
                Require(fs.ReadDirectoryEntry(folder,null!,null!,marker!,ref cursor,out var got,out var info) &&
                    got==name && info.IndexNumber==item.ObjectId && info.FileSize==(ulong)item.Length,
                    "directory cursor returns the expected name, ID and length");
            }
            object first=null!,second=null!,restart=null!;
            Next(dir,null,ref first,".",dir);
            object original=first;
            Next(dir,null,ref first,"..",root);
            Next(dir,"..",ref second,expected[0].Name,expected[0]);
            Require(ReferenceEquals(first,original) && !ReferenceEquals(first,second),
                "reuse one cursor per page, never across independent enumerations");
            Next(dir,null,ref first,expected[0].Name,expected[0]);
            Next(dir,"..",ref second,expected[1].Name,expected[1]);

            // The provider fetched a record that did not fit. The fresh request
            // resumes from the last emitted marker, not the attempted record.
            Next(dir,expected[0].Name,ref restart,expected[1].Name,expected[1]);
            Next(dir,null,ref first,expected[1].Name,expected[1]);
            Next(dir,"..",ref second,expected[2].Name,expected[2]);
            int mid=expected.Length/2;
            object seek=null!;
            Next(dir,expected[mid].Name.ToLowerInvariant(),ref seek,expected[mid+1].Name,expected[mid+1]);
            object top=null!;
            Next(root,null,ref top,dir.Name,dir);
            Require(!fs.ReadDirectoryEntry(root,null!,null!,null!,ref top,out _,out _),"root has no dot entries");
            object eof=null!;
            Require(!fs.ReadDirectoryEntry(dir,null!,null!,expected[^1].Name,ref eof,out _,out _) &&
                eof==null,"empty page needs no cursor");
        }

        // Walk actual SeekableReadDirectory pages without a drive letter.
        // Each FSP_FSCTL_DIR_INFO starts with a byte size and ends in UTF-16.
        // Records are 8-byte aligned and a zero size signals end of directory.
        static IEnumerable<int> Walk(ReadOnlyFileSystem fs,Entry dir,Entry[] expected,int length)
        {
            var buffer=Marshal.AllocHGlobal(length);
            var bytes=new byte[length];
            string? marker=null;
            int pos=-2,header=0;
            try
            {
                for(;;)
                {
                    int status=fs.ReadDirectory(dir,null!,null!,marker!,buffer,(uint)length,out var count);
                    Require(status==0 && count>=2 && count<=length,"complete directory page");
                    Marshal.Copy(buffer,bytes,0,(int)count);
                    int offset=0;
                    while(offset<count)
                    {
                        if(count-offset<2)throw new IOException("truncated directory size");
                        int size=ReadUInt16LittleEndian(bytes.AsSpan(offset));
                        if(size==0)
                        {
                            Require(pos==expected.Length && offset+2==count,"end marker after all children");
                            yield break;
                        }
                        if(pos>=expected.Length || offset+size>count)throw new IOException("unexpected directory record");
                        string want=pos switch {-2=>".",-1=>"..",_=>expected[pos].Name};
                        if(pos==-2)header=size-2;
                        if(header<2 || size!=header+2*want.Length ||
                            !MemoryMarshal.Cast<byte,char>(bytes.AsSpan(offset+header,size-header)).SequenceEqual(want))
                            throw new IOException($"directory record {pos} differs, size {size}, header {header}");
                        marker=want;
                        offset+=(size+7)&~7;
                        pos++;
                    }
                    Require(offset==count,"aligned directory records");
                    yield return pos;
                }
            }
            finally{Marshal.FreeHGlobal(buffer);}
        }

        static void Windows(Catalog tree,Entry dir,Entry[] expected)
        {
            char letter=TemporaryLetter();
            using(var drive=DriveMount.Start(tree,letter))
            {
                drive.Check();
                string path=Path.Combine(drive.Root,dir.Name);
                IEnumerable<string> Names(int size)=>Directory.EnumerateFileSystemEntries(path,"*",
                    new EnumerationOptions{AttributesToSkip=0,IgnoreInaccessible=false,BufferSize=size});
                using var second=Names(16384).GetEnumerator();
                int index=0;
                foreach(string name in Names(4096))
                {
                    if(index>=expected.Length || !second.MoveNext() || second.Current!=name ||
                        Path.GetFileName(name)!=expected[index].Name)throw new IOException("Windows directory order at "+index);
                    if(index++==1000)Require(Path.GetFileName(Names(4096).First())==expected[0].Name,"Windows restart");
                }
                Require(index==Count && !second.MoveNext(),"both Windows walks complete");
                foreach(var e in expected.Where(e=>e.ObjectId<1000+(ulong)special.Length || e.ObjectId==100999))
                {
                    var bytes=File.ReadAllBytes(Path.Combine(path,e.Name));
                    Require(bytes.Length==8 && ReadUInt64LittleEndian(bytes)==e.ObjectId,"Windows name maps to original id");
                }
                Require(drive.Counters.Errors==0,"no provider errors");
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"release paging mount");
            Console.WriteLine("PASS  Windows interleaved walks, restart and independent per-name contents");
        }
    }
}
