using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceCallbackTests(string root)
    {
        WorkspaceCutoffTests(root);
        WorkspaceCalls.Run(root);
    }

    static string DecodeVolumeLabel(Fsp.Interop.VolumeInfo value)
    {
        var data=MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value,1));
        int field=(int)Marshal.OffsetOf<Fsp.Interop.VolumeInfo>("VolumeLabelLength");
        int text=(int)Marshal.OffsetOf<Fsp.Interop.VolumeInfo>("VolumeLabel");
        int bytes=System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[field..]);
        Require(bytes is >0 and <=60 && bytes%2==0,"Windows label uses its UTF-16 byte count");
        return System.Text.Encoding.Unicode.GetString(data.Slice(text,bytes));
    }

    // Call managed callbacks without assigning or querying any drive letter.
    static partial class WorkspaceCalls
    {
        const uint R=1,W=2,Append=4,Delete=0x10000,Attr=0x100,ReadAttrs=0x80,
            Edit=R|W|Append|Delete|Attr|ReadAttrs,Directory=1,OnClose=0x1000;
        const string Pin="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        readonly record struct FileContext(object Node,object Desc);

        sealed class FaultFile(string path,bool create):FileStream(path,create?FileMode.CreateNew:FileMode.Open,
            FileAccess.ReadWrite,FileShare.None,1)
        {
            internal bool FailFlush,FailRead;
            internal long DamageRecord=-1;
            internal int Damaged;
            internal Action? AfterFlush,BeforeRead;
            internal Action<bool>? AfterRecord;
            public override void Write(ReadOnlySpan<byte> data)
            {
                base.Write(data);
                if(data.StartsWith("SNAP0001"u8))AfterRecord?.Invoke(false);
                if(data.StartsWith("COMMIT01"u8))AfterRecord?.Invoke(true);
            }
            public override int Read(Span<byte> target)
            {
                BeforeRead?.Invoke();
                if(FailRead)throw new IOException("synthetic local read failure");
                long at=Position;
                int count=base.Read(target);
                if(at==DamageRecord && count>=4096 && target.StartsWith("BLOCK001"u8))
                {
                    target[52]^=1;
                    Damaged++;
                }
                return count;
            }
            public override void Flush(bool disk)
            {
                if(disk && FailFlush)throw new IOException("synthetic local flush failure");
                base.Flush(disk);
                if(disk)AfterFlush?.Invoke();
            }
        }

        sealed class Lab:IDisposable
        {
            internal readonly WorkspaceFileSystem Fs;
            internal readonly WorkspaceTree Tree;
            internal readonly WorkspaceLog Log;
            internal readonly FaultFile File;
            internal readonly MountCounters Counters=new();
            internal long Space=1024L*1024*1024,FullAfter=long.MaxValue;
            internal long? InitialBytes;
            internal int Stops;
            internal Action<bool>? Barrier;
            internal Action? SpaceProbe;
            internal Lab(Catalog source,string path,bool create=true,bool barrier=false,string identity=Pin,
                IWorkspaceAdmission? policy=null,bool imageAttributes=false)
            {
                File=new FaultFile(path,create);
                Log=new WorkspaceLog(File,identity,create);
                Tree=new WorkspaceTree(source,Log,()=>
                {
                    SpaceProbe?.Invoke();
                    if(FullAfter==long.MaxValue && InitialBytes==null)return Volatile.Read(ref Space);
                    return Log.FileBytes>FullAfter?0:Space-(InitialBytes is {} b?Log.FileBytes-b:0);
                },imageAttributes:imageAttributes);
                if(policy!=null)Tree.Bind(policy);
                Fs=new WorkspaceFileSystem(Tree,123,Counters,message=>{Stops++;Counters.Fail(message);},
                    publish:barrier?final=>Barrier!(final):null);
            }
            internal FileContext New(string path,uint attrs=0,uint options=0,uint rights=Edit)
            {
                int status=Fs.Create(path,options,rights,attrs,[],0,out var n,out var d,out _,out _);
                Require(status==0,"create "+path+" "+status.ToString("X8"));
                return new(n,d);
            }
            internal FileContext Open(string path,uint rights=Edit,uint options=0)
            {
                int status=Fs.Open(path,options,rights,out var n,out var d,out _,out _);
                Require(status==0,"open "+path+" "+status.ToString("X8"));
                return new(n,d);
            }
            internal void Close(FileContext h,uint flags=0)
            {
                Fs.Cleanup(h.Node,h.Desc,((WorkspaceTree.Node)h.Node).Path,flags);
                Fs.Close(h.Node,h.Desc);
            }
            internal int Put(FileContext h,byte[] bytes,ulong at=0,bool end=false,bool constrained=false)
            {
                var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
                try
                {
                    int result=Fs.Write(h.Node,h.Desc,pin.AddrOfPinnedObject(),at,(uint)bytes.Length,end,constrained,
                        out uint transferred,out _);
                    Require(result==0?transferred<=bytes.Length:transferred==0,"write transfer count");
                    return result;
                }
                finally{pin.Free();}
            }
            internal int Get(FileContext h,byte[] bytes,out uint transferred,ulong at=0)
            {
                var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
                try{return Fs.Read(h.Node,h.Desc,pin.AddrOfPinnedObject(),at,(uint)bytes.Length,out transferred);}
                finally{pin.Free();}
            }
            internal byte[] Bytes(FileContext h)
            {
                var n=(WorkspaceTree.Node)h.Node;
                var data=new byte[checked((int)n.Length)];
                Require(Tree.Read(n,0,data)==data.Length,"inspect merged state");
                return data;
            }
            public void Dispose()=>Log.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(string root)
        {
            string path=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
            string folder=System.IO.Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch","callbacks-"+Guid.NewGuid().ToString("N")))).FullName;
            string Hash()=>Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(path)));
            Require(Hash()==Pin,"public image pin");
            using var session=Session.Image(path);
            var catalog=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"public image allocation");
            Console.WriteLine("LAB managed callbacks "+folder);
            int failures=0,cases=0;
            void Case(string name,Action<Lab> exercise,string? reopen=null,bool barrier=false)
            {
                cases++;
                using var lab=new Lab(catalog,Path.Combine(folder,reopen??name),reopen==null,barrier);
                try{exercise(lab);Console.WriteLine("PASS "+name);}
                catch(Exception e)
                {
                    failures++;
                    Console.WriteLine($"FAIL {name} generation={lab.Tree.Generation} stops={lab.Stops} open={lab.Counters.Activity.OpenReadHandles} {e.Message}");
                }
            }
            Case("explorer-labels",lab=>
            {
                bool previous=MountRuntime.EnglishLabels;
                try
                {
                    string name=catalog.Volume.Name;
                    foreach(bool english in new[]{false,true})
                    {
                        MountRuntime.UseEnglishLabels(english);
                        var ro=new ReadOnlyFileSystem(catalog,5,new MountCounters(),MountRole.Single);
                        var local=new WorkspaceFileSystem(lab.Tree,6,new MountCounters(),_=>throw new Exception());
                        MountRuntime.UseEnglishLabels(!english);
                        Require(ro.GetVolumeInfo(out var a)==0 && local.GetVolumeInfo(out var b)==0 &&
                            DecodeVolumeLabel(a)==MountLabel.ReadOnly(name,MountRole.Single,false,false,false,0,english) &&
                            DecodeVolumeLabel(b)==MountLabel.Editable(name,false,english) && DecodeVolumeLabel(b)!=DecodeVolumeLabel(a),
                            "read-only and local mount labels captured at construction");
                        Fsp.Interop.VolumeInfo wide=default;
                        string expected=MountLabel.Editable("🏝️夏 · Archive ◇ long name for clipping",true,english);
                        wide.SetVolumeLabel(expected);
                        Require(DecodeVolumeLabel(wide)==expected,"full width non-ASCII WinFsp label");
                    }
                    Require(lab.Tree.Generation==0 && lab.Stops==0,"reading a label never edits the workspace");
                }
                finally{MountRuntime.UseEnglishLabels(previous);}
            });
            AllocationCases(Case);
            Case("overwrite-readonly",lab=>
            {
                var h=lab.Open(@"\dir\file");
                int replace=lab.Fs.Overwrite(h.Node,h.Desc,1,true,0,out _);
                int put=replace==0?lab.Put(h,[2,4,6]):-1;
                var bytes=lab.Bytes(h);
                lab.Close(h);
                Require(replace==0?put==0 && bytes is [2,4,6]:bytes.Length==16,
                    $"overwrite={replace:X8} write={put:X8} length={bytes.Length}");
            });
            Case("create-readonly",lab=>
            {
                var h=lab.New(@"\read-only",1);
                int put=lab.Put(h,[5,6,7]);
                int open=lab.Fs.Open(@"\read-only",0,W,out _,out _,out _,out _);
                lab.Close(h);
                Require(put==0 && open==STATUS_ACCESS_DENIED && lab.Bytes(h) is [5,6,7],
                    $"creating writer={put:X8} second open={open:X8} length={lab.Bytes(h).Length}");
            });
            Case("delete-on-close-nonempty",lab=>
            {
                int result=lab.Fs.Open(@"\dir",Directory|OnClose,Delete,out var n,out var d,out _,out _);
                if(result==0)lab.Close(new(n,d),CleanupDelete);
                Require(result!=0 && lab.Stops==0 && lab.Tree.Find(@"\dir\file")!=null,
                    $"nonempty DELETE_ON_CLOSE={result:X8} stop={lab.Counters.LastError}");
            });
            Case("late-cache",lab=>
            {
                var h=lab.Open(@"\dir\file");
                lab.Fs.Cleanup(h.Node,h.Desc,"",0);
                bool early=lab.Fs.Drain();
                int put=lab.Put(h,[1,2],constrained:true);
                int flush=lab.Fs.Flush(h.Node,h.Desc,out _);
                lab.Fs.Close(h.Node,h.Desc);
                Require(!early && put==0 && flush==0 && lab.Fs.Drain(),$"drained={early} late write={put:X8} flush={flush:X8}");
            });
            Case("access-only",lab=>
            {
                var h=lab.Open(@"\dir\file",R);
                int write=lab.Put(h,[1]);
                int resize=lab.Fs.SetFileSize(h.Node,h.Desc,2,false,out _);
                int overwrite=lab.Fs.Overwrite(h.Node,h.Desc,0,true,0,out _);
                lab.Close(h);
                Require(write!=0 && resize!=0 && overwrite!=0 && lab.Tree.Generation==0,
                    $"read-only grant write={write:X8} resize={resize:X8} overwrite={overwrite:X8} length={lab.Bytes(h).Length}");
            });
            Case("cleanup-metadata",lab=>
            {
                var h=lab.New(@"\meta");
                Require(lab.Fs.SetBasicInfo(h.Node,h.Desc,0x80,101,102,103,104,out _)==0,"set metadata");
                lab.Close(h,CleanupSetArchiveBit|CleanupSetLastWriteTime|CleanupSetChangeTime);
                var item=lab.Tree.Find(@"\meta")!.Info;
                Require((item.Attributes&0x20)!=0 && item.Write>103 && item.Change>104 && item.Creation==101,
                    $"cleanup flags attrs={item.Attributes:X} write={item.Write} change={item.Change}");
            });
            Case("overwrite-reparse",lab=>
            {
                var h=lab.Open(@"\dir\file");
                int status=lab.Fs.Overwrite(h.Node,h.Desc,0x400,true,0,out _);
                lab.Close(h);
                Require(status!=0 && lab.Tree.Generation==0 && lab.Bytes(h).Length==16,
                    $"unsupported reparse overwrite={status:X8} length={lab.Bytes(h).Length}");
            });
            Case("pending-attribute",lab=>
            {
                var h=lab.New(@"\temporary",0,OnClose);
                int set=lab.Fs.SetBasicInfo(h.Node,h.Desc,1,0,0,0,0,out _);
                lab.Close(h,CleanupDelete);
                Require(lab.Stops==0 && lab.Tree.Find(@"\temporary")==null,
                    $"read-only on temporary={set:X8} reason={lab.Counters.LastError}");
            });
            Case("pending-replace",lab=>
            {
                var h=lab.New(@"\temporary",0,OnClose);
                var other=lab.New(@"\other");
                int rename=lab.Fs.Rename(other.Node,other.Desc,@"\other",@"\temporary",true);
                lab.Close(h,CleanupDelete);
                lab.Close(other);
                Require(rename!=0 && lab.Tree.Find(@"\other")!=null && lab.Tree.Find(@"\temporary")==null,
                    $"replace pending victim={rename:X8}");
            });
            Case("directory-delete",lab=>
            {
                Require(lab.Fs.Open(@"\",Directory|OnClose,Delete,out _,out _,out _,out _)!=0,"root is not temporary");
                var d=lab.New(@"\folder",0,Directory|OnClose);
                Require(lab.Fs.Create(@"\folder\child",0,Edit,0,[],0,out _,out _,out _,out _)!=0,"no child in pending folder");
                lab.Close(d,CleanupDelete);
                Require(lab.Tree.Find(@"\folder")==null && lab.Stops==0,"empty directory deleted");
                Require(lab.Fs.Create(@"\temp",OnClose,Edit,1,[],0,out _,out _,out _,out _)!=0 &&
                    lab.Tree.Find(@"\temp")==null,"read-only temporary rejected before creation");
            });
            Case("temporary",lab=>
            {
                var h=lab.New(@"\temporary",0,OnClose);
                Require(lab.Put(h,[4])==0,"write temporary");
                Require(lab.Fs.Open(@"\temporary",0,R,out _,out _,out _,out _)!=0,"pending file refuses reopen");
                lab.Close(h,CleanupDelete);
                Require(lab.Tree.Find(@"\temporary")==null && lab.Stops==0,"temporary removed");
                var keep=lab.New(@"\keep",0,OnClose);
                Require(lab.Fs.SetDelete(keep.Node,keep.Desc,@"\keep",false)==0,"cancel delete on close");
                lab.Close(keep);
                lab.Close(lab.Open(@"\keep",R));
                Require(lab.Tree.Find(@"\keep")!=null,"explicitly cancelled temporary file survives");
            });
            Case("pending-start",lab=>
            {
                var fs=new WorkspaceFileSystem(lab.Tree,124,lab.Counters,lab.Counters.Fail,pending:true);
                Require(fs.Open(@"\dir\file",0,W,out _,out _,out _,out _)!=0 &&
                    fs.Open(@"\dir\file",OnClose,Delete,out _,out _,out _,out _)!=0,"pending denies mutation opens");
                int Create()=>fs.Create(@"\activated",0,Edit,0,[],0,out _,out _,out _,out _);
                Require(Create()!=0 && lab.Tree.Generation==0,"pending denies creation");
                Require(fs.Open(@"\dir\file",0,R,out var source,out var reader,out _,out _)==0,
                    "pending accepts a reader");
                Require(fs.Write(source,reader,IntPtr.Zero,1,1,false,true,out _,out _)==STATUS_ACCESS_DENIED,
                    "a pending volume has not accepted any dirty data");
                fs.Cleanup(source,reader,"",0);fs.Close(source,reader);
                fs.Activate();
                Require(fs.Create(@"\activated",0,Edit,0,[],0,out var n,out var d,out _,out _)==0,"activation admits creation");
                fs.Cleanup(n,d,"",0);fs.Close(n,d);
                Reject<OperationCanceledException>(()=>fs.Drain(new(true)),"expired drain leaves the drive active");
                Require(fs.Drain() && lab.Tree.Generation==1,"idle after activation");
                Reject<IOException>(fs.Activate,"a stopped dispatcher cannot reactivate");
            });
            Case("hardlink-pending",lab=>
            {
                var a=lab.Open(@"\hardlink",Edit,OnClose);
                var b=lab.Open(@"\dir\file",Edit);
                int attr=lab.Fs.SetBasicInfo(b.Node,b.Desc,1,0,0,0,0,out _);
                lab.Close(a,CleanupDelete);
                lab.Close(b);
                Require(lab.Stops==0 && lab.Tree.Find(@"\hardlink")==null && lab.Tree.Find(@"\dir\file")!=null,
                    $"temporary hardlink, alias sets readonly={attr:X8} reason={lab.Counters.LastError}");
            });
            Case("shared",lab=>
            {
                var a=lab.Open(@"\hardlink");
                var b=lab.Open(@"\dir\file");
                Require(lab.Fs.GetFileInfo(a.Node,a.Desc,out var ai)==0 && lab.Fs.GetFileInfo(b.Node,b.Desc,out var bi)==0 &&
                    ai.IndexNumber==bi.IndexNumber && ai.FileSize==16,"two aliases one body");
                Require(lab.Put(a,[1,2],2)==0 && lab.Bytes(b).AsSpan(2,2).SequenceEqual(new byte[]{1,2}),"shared bytes");
                Require(lab.Fs.SetBasicInfo(b.Node,b.Desc,2,111,222,333,444,out _)==0,"set shared attributes");
                Require(lab.Fs.GetFileInfo(a.Node,a.Desc,out var changed)==0 && changed.FileAttributes==2 &&
                    changed.CreationTime==111 && changed.LastAccessTime==222 && changed.LastWriteTime==333 &&
                    changed.ChangeTime==444,"shared attributes and times");
                Require(lab.Fs.CanDelete(a.Node,a.Desc,@"\hardlink")==0 && lab.Tree.Find(@"\hardlink")!=null,
                    "CanDelete only tests");
                lab.Fs.Cleanup(a.Node,a.Desc,@"\hardlink",CleanupDelete);
                Require(lab.Tree.Find(@"\hardlink")==null && lab.Put(a,[3],4,constrained:true)==0 &&
                    lab.Bytes(b)[4]==3,"late write after unlink retains alias target");
                lab.Fs.Close(a.Node,a.Desc);
                lab.Close(b);
                Require(lab.Counters.Writes==2 && lab.Counters.BytesWritten==3 && lab.Fs.Drain(),"shared writes counted once");
            });
            Case("shared-reopen",lab=>
            {
                var h=lab.Open(@"\dir\file",R);
                Require(lab.Tree.Find(@"\hardlink")==null && lab.Bytes(h).AsSpan(2,3).SequenceEqual(new byte[]{1,2,3}),
                    "changed surviving hard link is durable");
                lab.Close(h);
            },"shared");
            Case("constrained-empty-refusal",lab=>
            {
                int saves=0;
                lab.Barrier=_=>saves++;
                var h=lab.New(@"\empty-tail");
                Require(lab.Put(h,[1,2,3])==0,"seed before empty requests");
                var read=lab.Open(@"\empty-tail",R);
                Require(lab.Put(read,[],1,constrained:true)==STATUS_ACCESS_DENIED &&
                    lab.Put(read,[2],3,constrained:true)==STATUS_ACCESS_DENIED &&
                    lab.Put(read,[3],0,end:true,constrained:true)==STATUS_ACCESS_DENIED &&
                    lab.Bytes(h) is [1,2,3] && lab.Stops==0,"empty ranges cannot lose pending data");
                lab.Close(read);
                lab.Close(h);
                Require(lab.Fs.Drain() && saves==1,"empty refusals permit normal finalization");
            },barrier:true);
            Case("append-and-constraints",lab=>
            {
                var h=lab.New(@"\fresh");
                Require(lab.Put(h,[1,2,3])==0,"initial write");
                var only=lab.Open(@"\fresh",Append);
                long revision=lab.Tree.Generation;
                Require(lab.Put(only,[9],1)==STATUS_ACCESS_DENIED &&
                    lab.Fs.SetFileSize(only.Node,only.Desc,0,false,out _)!=0 &&
                    lab.Fs.Overwrite(only.Node,only.Desc,0,false,0,out _)!=0 &&
                    lab.Tree.Generation==revision,"append-only descriptor cannot replace data");
                Require(lab.Put(only,[4],ulong.MaxValue,true)==0 && lab.Bytes(h) is [1,2,3,4],"append cursor resolved under lock");
                lab.Close(only);
                Require(lab.Put(h,[8,9],3,constrained:true)==0 && lab.Bytes(h) is [1,2,3,8],"paging write clamped to EOF");
                int requests=(int)lab.Counters.Writes;
                Require(lab.Put(h,[7],4,constrained:true)==0 && lab.Counters.Writes==requests,"empty clamped write");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,8192,true,out var reserved)==0 &&
                    reserved.AllocationSize==8192 && reserved.FileSize==4,"allocation is not EOF");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,2,true,out _)==0 &&
                    lab.Fs.SetFileSize(h.Node,h.Desc,5,false,out _) ==0 && lab.Bytes(h) is [1,2,0,0,0],"truncated bytes never reappear");
                Require(lab.Fs.SetBasicInfo(h.Node,h.Desc,1,0,0,0,0,out _)==0 &&
                    lab.Put(h,[4],2,constrained:true)==0 && lab.Bytes(h)[2]==4,"previously granted cache write after readonly");
                Require(lab.Fs.Open(@"\fresh",0,W,out _,out _,out _,out _)!=0,"new readonly write denied");
                byte[] result=[88,88,88,88];
                Require(lab.Get(h,result,out uint done,3)==0 && done==2 && result is [0,0,88,88],"partial read bounds");
                Require(lab.Get(h,result,out done,5)==STATUS_END_OF_FILE && done==0,"read at EOF");
                Require(lab.Counters.BytesRead==2 && lab.Counters.Reads==1 && lab.Counters.Activity.ActiveReads==0,
                    "completed read counters");
                lab.Close(h);
            });
            Case("replacement",lab=>
            {
                var old=lab.New(@"\save");
                var next=lab.New(@"\save.tmp");
                Require(lab.Put(old,[1,2])==0 && lab.Put(next,[5,6])==0,"save seed");
                Require(lab.Fs.Rename(next.Node,next.Desc,@"\save.tmp",@"\save",false)==STATUS_OBJECT_NAME_COLLISION,
                    "replacement needs explicit consent");
                Require(lab.Fs.Rename(next.Node,next.Desc,@"\save.tmp",@"\save",true)==0,"replace by rename");
                Require(lab.Put(old,[7],0,constrained:true)!=0 && lab.Bytes(old) is [1,2] && lab.Bytes(next) is [5,6],
                    "old handle cannot redirect to replacement");
                lab.Close(old,CleanupDelete);
                lab.Close(next);
                Require(lab.Tree.Find(@"\save")==next.Node && lab.Tree.Find(@"\save.tmp")==null,"late cleanup cannot remove replacement");
            });
            Case("namespace",lab=>
            {
                foreach(string bad in new[]{@"\bad:stream",@"\NUL",@"\dir\..",@"\dir\.\a",@"\\alias",@"\trailing.",
                    @"\space ",@"\folder/file",@"\$RECYCLE.BIN",@"\System Volume Information"})
                    Require(lab.Fs.Create(bad,0,Edit,0,[],0,out _,out _,out _,out _)!=0,"bad destination "+bad);
                var d=lab.Open(@"\dir",Delete|ReadAttrs,Directory);
                Require(lab.Fs.CanDelete(d.Node,d.Desc,@"\dir")==STATUS_DIRECTORY_NOT_EMPTY,"nonempty directory");
                Require(lab.Fs.Rename(d.Node,d.Desc,@"\dir",@"\dir\self",true)!=0,"no cycles");
                lab.Close(d);
                Require(lab.Tree.Generation==0 && lab.Counters.Errors==0 && lab.Stops==0 && lab.Fs.Drain(),"ordinary refusals are not fatal");
            });
            Case("protected",lab=>
            {
                foreach(string name in new[]{@"\symlink-file",@"\dir\blockdev"})
                {
                    Require(lab.Fs.Open(name,0,R,out _,out _,out _,out _)==STATUS_FILE_CORRUPT_ERROR,"unsupported data open");
                    var h=lab.Open(name,ReadAttrs);
                    Require(lab.Fs.SetBasicInfo(h.Node,h.Desc,0,0,0,0,0,out _)!=0 && lab.Put(h,[9])!=0 &&
                        lab.Fs.CanDelete(h.Node,h.Desc,name)!=0 && lab.Fs.Rename(h.Node,h.Desc,name,@"\ordinary",false)!=0,
                        "no metadata laundering");
                    lab.Close(h);
                }
                Require(lab.Tree.Generation==0 && lab.Counters.DeniedDataRequests==2 &&
                    lab.Counters.LastDataDenial==MountDataDenial.FileOpen && lab.Stops==0,"protected item telemetry");
            });
            Case("large-request",lab=>
            {
                var h=lab.New(@"\large-request");
                var payload=new byte[(16<<20)+137];
                new Random(426).NextBytes(payload);
                const int start=63119;
                long generation=lab.Tree.Generation;
                Require(lab.Put(h,payload,start)==0 && lab.Tree.Generation==generation+1 &&
                    lab.Counters.Writes==1 && lab.Counters.BytesWritten==payload.Length,
                    "one WinFsp write above 16 MiB must commit only once");
                var dest=new byte[start+payload.Length+63];
                Array.Fill(dest,(byte)0xCD);
                Require(lab.Get(h,dest,out var got)==0 && got==start+payload.Length &&
                    !dest.AsSpan(0,start).ContainsAnyExcept((byte)0) &&
                    dest.AsSpan(start,payload.Length).SequenceEqual(payload) &&
                    !dest.AsSpan((int)got).ContainsAnyExcept((byte)0xCD),"large read must stop at EOF");
                Require(lab.Fs.Flush(h.Node,h.Desc,out _)==0,"large write committed");
                lab.Close(h);
            });
            Case("one-log-page-left",lab=>
            {
                var h=lab.New(@"\page");
                lab.InitialBytes=lab.Log.FileBytes;
                lab.Space=146L*1024*1024+4096;
                long generation=lab.Tree.Generation;
                int status=lab.Put(h,[55]);
                Require(status==STATUS_DISK_FULL && lab.InitialBytes==lab.Log.FileBytes &&
                    lab.Tree.Generation==generation && !lab.Tree.Failed && lab.Stops==0,
                    "reserve last allocation unit before append");
                lab.Space+=4096;
                Require(lab.Put(h,[55])==0 && lab.Bytes(h) is [55],"enough space for data and a positive seal budget");
                lab.Close(h);
            });
            foreach(string kind in new[]{"append","read","buffer"})
            {
                Case("constrained-"+kind+"-refused",lab=>
                {
                    int saves=0;
                    lab.Barrier=_=>saves++;
                    var writer=lab.New(@"\waiting");
                    Require(lab.Put(writer,[1,2,3])==0,"seed buffered write");
                    var h=lab.Open(@"\waiting",kind=="append"?Append:kind=="read"?R:W);
                    long generation=lab.Tree.Generation;
                    int expected=kind=="buffer"?STATUS_INVALID_PARAMETER:STATUS_ACCESS_DENIED;
                    int Put(bool cached)=>kind=="buffer"?
                        lab.Fs.Write(h.Node,h.Desc,IntPtr.Zero,1,1,false,cached,out _,out _):
                        lab.Put(h,[9],1,constrained:cached);
                    Require(Put(false)==expected && lab.Stops==0,"synchronous refusal is retryable");
                    int status=Put(true);
                    int flush=lab.Fs.Flush(writer.Node,writer.Desc,out _);
                    lab.Close(h);
                    lab.Close(writer);
                    int volume=lab.Fs.Flush(null!,null!,out _);
                    bool drained=lab.Fs.Drain();
                    Console.WriteLine($"cached {kind} status={status:X8} flush={flush:X8} volume={volume:X8} drained={drained} saves={saves}");
                    Require(status==expected && lab.Stops==1 && flush==STATUS_DEVICE_NOT_CONNECTED &&
                        volume==STATUS_DEVICE_NOT_CONNECTED && !drained && saves==0 &&
                        lab.Tree.Generation==generation,"no successful flush after early rejection of pending data");
                },barrier:true);
            }
            Case("constrained-disk-full",lab=>
            {
                int saves=0;
                lab.Barrier=_=>saves++;
                var h=lab.New(@"\queued");
                Require(lab.Fs.SetFileSize(h.Node,h.Desc,1024,false,out _)==0,"resize prior to deferred I/O");
                long bytes=lab.Log.FileBytes;
                lab.Space=0;
                Require(lab.Put(h,[4],1024,constrained:true)==0 && lab.Stops==0,"beyond EOF is an empty write");
                int status=lab.Put(h,[3],1023,constrained:true);
                lab.Space=1024L*1024*1024;
                int flush=lab.Fs.Flush(h.Node,h.Desc,out _);
                lab.Close(h);
                int volume=lab.Fs.Flush(null!,null!,out _);
                bool drained=lab.Fs.Drain();
                Console.WriteLine($"constrained-full write={status:X8} flush={flush:X8} volume={volume:X8} drained={drained} saves={saves}");
                Require(status==STATUS_DISK_FULL && lab.Log.FileBytes==bytes && lab.Stops==1 &&
                    flush==STATUS_DEVICE_NOT_CONNECTED && volume==STATUS_DEVICE_NOT_CONNECTED &&
                    !drained && saves==0,"rejected cached data must prevent an incorrect save");
            },barrier:true);
            Case("space-refusal",lab=>
            {
                var h=lab.Open(@"\dir\file");
                var before=lab.Bytes(h);
                lab.Space=0;
                Require(lab.Fs.Overwrite(h.Node,h.Desc,0,true,0,out _)==STATUS_DISK_FULL &&
                    lab.Put(h,[3])==STATUS_DISK_FULL && lab.Fs.CanDelete(h.Node,h.Desc,@"\dir\file")==STATUS_DISK_FULL,
                    "no room, no destructive operation");
                Require(lab.Tree.Generation==0 && lab.Bytes(h).SequenceEqual(before) && lab.Stops==0,"no partial publication");
                lab.Space=1024L*1024*1024;
                Require(lab.Put(h,[4])==0,"space restored");
                lab.Close(h);
            });
            foreach(bool truncate in new[]{false,true})
            {
                string name=truncate?"late-resize":"late-write";
                Case(name,lab=>
                {
                    lab.Log.StartFingerprint();
                    var h=lab.New(@"\saving");
                    Require(lab.Put(h,[1,2,3])==0 && lab.Log.Fingerprint!=null,"durable starting state");
                    long before=lab.Tree.Generation;
                    lab.FullAfter=lab.Log.FileBytes; // available until the first new record lands
                    int result=truncate?lab.Fs.SetFileSize(h.Node,h.Desc,2,false,out _):lab.Put(h,[4,5,6]);
                    int flush=lab.Fs.Flush(h.Node,h.Desc,out _);
                    int volumeFlush=lab.Fs.Flush(null!,null!,out _);
                    Console.WriteLine($"{name} returned {result:X8}, flush {flush:X8}, volume {volumeFlush:X8}, "+
                        $"added {lab.Log.FileBytes-lab.FullAfter}, failed {lab.Tree.Failed}");
                    Require(result==STATUS_DISK_FULL && lab.Tree.Failed && lab.Log.Fingerprint==null &&
                        lab.Log.FileBytes>lab.FullAfter && lab.Tree.Generation==before && lab.Stops==1 &&
                        flush==STATUS_DEVICE_NOT_CONNECTED && volumeFlush==STATUS_DEVICE_NOT_CONNECTED &&
                        !lab.Fs.Drain(),"late capacity failure cannot yield a healthy flush or detach");
                    lab.FullAfter=long.MaxValue;
                    Require(lab.Put(h,[7])==STATUS_DEVICE_NOT_CONNECTED,"reclaiming space cannot rearm a failed instance");
                    lab.Close(h);
                });
                Case(name+"-reopen",lab=>
                {
                    var h=lab.Open(@"\saving",R);
                    Require(lab.Bytes(h) is [1,2,3] && lab.Log.RecoveredTailBytes>0,
                        "previous commit survives the unsealed data append");
                    lab.Close(h);
                },name);
            }
            Case("publication-order",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[1,2,3])==0,"write before explicit barrier");
                using var entered=new ManualResetEventSlim();
                using var resume=new ManualResetEventSlim();
                long before=lab.Tree.Generation,done=0;
                int calls=0;
                lab.Barrier=final=>
                {
                    lab.Log.VerifyCommitted();
                    calls++;
                    if(!final)
                    {
                        entered.Set();
                        if(!resume.Wait(5000))throw new TimeoutException();
                    }
                    else
                    {
                        Require(calls==2 && lab.Tree.Generation>before && lab.Tree.Find(@"\saving")==null,
                            "final barrier includes delayed cleanup delete");
                        done=lab.Tree.Generation;
                    }
                };
                Require(!lab.Fs.Drain() && calls==0,"busy drain does not run the barrier");
                var result=Task.Run(()=>lab.Fs.Flush(h.Node,h.Desc,out _));
                try{Require(entered.Wait(3000) && !result.IsCompleted,"no early flush success");}
                finally{resume.Set();}
                Require(result.Wait(5000) && result.Result==0 && calls==1,"explicit barrier completion");
                lab.Close(h,CleanupDelete);
                Require(lab.Fs.Drain() && calls==2 && done==lab.Tree.Generation && !lab.Fs.Drain(),
                    "one successful final checkpoint");
            },barrier:true);
            Case("publication-fault",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[3,5,8])==0,"committed first");
                lab.Barrier=_=>throw new InvalidOperationException("synthetic checkpoint failure");
                Require(lab.Fs.Flush(h.Node,h.Desc,out _)==STATUS_IO_DEVICE_ERROR &&
                    lab.Fs.Flush(null!,null!,out _)==STATUS_DEVICE_NOT_CONNECTED && lab.Stops==1 &&
                    !lab.Log.Faulted && !lab.Fs.Drain(),"failed mirror cannot be acknowledged");
                lab.Close(h);
            },barrier:true);
            Case("publication-reopen",lab=>
            {
                var h=lab.Open(@"\saving",R);
                Require(lab.Bytes(h) is [3,5,8] && lab.Log.RecoveredTailBytes==0,
                    "durable local log remains independently readable after mirror fault");
                lab.Close(h);
            },"publication-fault");
            Case("publication-final-fault",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[5])==0,"updated before failed final barrier");
                lab.Close(h);
                lab.Barrier=final=>throw new IOException("synthetic failed drain "+final);
                Reject<IOException>(()=>lab.Fs.Drain(),"final flush error blocks clean detach");
                Require(lab.Stops==1 && !lab.Fs.Drain() && lab.Counters.LastError!.Contains("failed drain True"),
                    "terminal even after a failed final barrier");
            },barrier:true);
            Case("publication-journal-fault",lab=>
            {
                int calls=0;
                var h=lab.New(@"\saving");
                lab.Barrier=_=>calls++;
                lab.File.FailFlush=true;
                Require(lab.Fs.Flush(null!,null!,out _)==STATUS_IO_DEVICE_ERROR && calls==0,
                    "failed journal barrier cannot start work on native data");
                lab.Close(h);
            },barrier:true);
            Case("explicit-flush-failure",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[3,5,8])==0,"healthy publication");
                lab.File.FailFlush=true;
                Require(lab.Fs.Flush(h.Node,h.Desc,out _)==STATUS_IO_DEVICE_ERROR &&
                    lab.Log.Faulted && lab.Stops==1 && !lab.Fs.Drain(),"explicit flush fault is not hidden");
                lab.Close(h);
            });
            Case("uncommitted-tail-flush",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[0,1,2])==0,"healthy publication before orphan");
                lab.Log.Append([1,2,3,4]);
                Require(lab.Fs.Flush(null!,null!,out _)==STATUS_IO_DEVICE_ERROR &&
                    lab.Log.Faulted && lab.Stops==1 && !lab.Fs.Drain(),"unknown tail forbids flush");
                lab.Close(h);
            });
            Case("flush-failure",lab=>
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[1,2,3])==0,"previously saved bytes");
                long before=lab.Tree.Generation;
                lab.File.FailFlush=true;
                Require(lab.Fs.Overwrite(h.Node,h.Desc,0,true,0,out _)==STATUS_IO_DEVICE_ERROR &&
                    lab.Tree.Generation==before && lab.Stops==1 && lab.Counters.Errors==1 && lab.Tree.Failed,
                    "failed overwrite stops once without a new generation");
                Require(lab.Put(h,[9])==STATUS_DEVICE_NOT_CONNECTED && lab.Fs.Flush(h.Node,h.Desc,out _)!=0 &&
                    !lab.Fs.Drain() && lab.Counters.LastError!.Contains("synthetic local flush failure"),"terminal write diagnostics");
                lab.Close(h,CleanupDelete);
                Require(lab.Stops==1 && lab.Counters.Activity.OpenReadHandles==0,"faulted cleanup releases without publishing");
            });
            Case("flush-reopen",lab=>
            {
                var h=lab.Open(@"\saving",R);
                Require(lab.Bytes(h) is [1,2,3] && lab.Log.RecoveredTailBytes>0,"failed overwrite orphaned only");
                lab.Close(h);
            },"flush-failure");
            Case("write-failure",lab=>
            {
                var h=lab.New(@"\saved");
                Require(lab.Put(h,[5])==0,"prior content");
                lab.File.FailFlush=true;
                Require(lab.Put(h,new byte[65537])==STATUS_IO_DEVICE_ERROR &&
                    lab.Counters.Writes==1 && lab.Counters.BytesWritten==1 && lab.Stops==1,"failed two-page write not counted");
                lab.Close(h);
            });
            Case("write-reopen",lab=>
            {
                var h=lab.Open(@"\saved",R);
                Require(lab.Bytes(h) is [5] && lab.Log.RecoveredTailBytes>0,"no partial write across pages");
                lab.Close(h);
            },"write-failure");
            Case("read-failure",lab=>
            {
                var h=lab.Open(@"\dir\file");
                Require(lab.Put(h,[3],65536)==0,"base prefix and local tail");
                var dest=new byte[65537];
                dest.AsSpan().Fill(0xa5);
                lab.File.FailRead=true;
                Require(lab.Get(h,dest,out uint count)==STATUS_IO_DEVICE_ERROR && count==0 &&
                    !dest.AsSpan().ContainsAnyExcept((byte)0xa5),"failed second page leaks no partial source bytes");
                Require(lab.Counters.Errors==1 && lab.Counters.Reads==0 && lab.Counters.BytesRead==0 &&
                    lab.Counters.Activity.ActiveReads==0 && lab.Counters.LastError!.Contains("synthetic local read failure"),
                    "failed read diagnostic");
                lab.Close(h);
            });
            Case("cleanup-failure",lab=>
            {
                var h=lab.New(@"\temporary",0,OnClose);
                lab.Space=0;
                lab.Close(h,CleanupDelete);
                Require(lab.Stops==1 && lab.Counters.Errors==1 && lab.Counters.Activity.OpenReadHandles==0 &&
                    lab.Tree.Find(@"\temporary")!=null && lab.Fs.Flush(null!,null!,out _)!=0,
                    "failed cleanup stops instead of feigning deletion");
            });
            Case("idle",lab=>
            {
                var h=lab.Open(@"\dir\file",R);
                Require(!lab.Fs.Drain(),"active read prevents drain");
                lab.Close(h);
                lab.Fs.Close(h.Node,h.Desc);
                Require(lab.Counters.Activity.OpenReadHandles==0 && lab.Fs.Drain() && !lab.Fs.Drain(),"single drain");
                Require(lab.Fs.Create(@"\late",0,Edit,0,[],0,out _,out _,out _,out _)!=0 &&
                    lab.Fs.Open(@"\dir\file",0,R,out _,out _,out _,out _)!=0 &&
                    lab.Tree.Generation==0,"drain prevents late publication");
            });
            Case("delete-disposition",lab=>
            {
                const string path=@"\hardlink",other=@"\dir\file";
                var a=lab.Open(path);
                var b=lab.Open(other);
                var last=lab.Open(path,R);
                int Mark(FileContext h,string name,bool value)=>lab.Fs.SetDelete(h.Node,h.Desc,name,value);
                Require(Mark(last,path,true)==STATUS_ACCESS_DENIED && Mark(last,path,false)==STATUS_ACCESS_DENIED,
                    "delete disposition needs DELETE");
                for(int i=0;i<3;i++)
                {
                    Require(Mark(a,path,true)==0 && Mark(a,path,true)==0 && Mark(b,other,true)==0,"repeated marks");
                    Require(lab.Fs.Open(path,0,R,out _,out _,out _,out _)==STATUS_DELETE_PENDING &&
                        lab.Fs.Open(other,0,R,out _,out _,out _,out _)==STATUS_DELETE_PENDING,"both aliases pending");
                    Require(Mark(a,path,false)==0 && Mark(a,path,false)==0 &&
                        lab.Fs.SetBasicInfo(a.Node,a.Desc,1,0,0,0,0,out _)!=0,"other alias still pending");
                    Require(Mark(b,other,false)==0 && lab.Tree.Generation==0,"cancel before deletion does not commit");
                }
                Require(lab.Fs.SetBasicInfo(a.Node,a.Desc,1,0,0,0,0,out _)==0 &&
                    Mark(b,other,true)!=0 && lab.Fs.SetBasicInfo(a.Node,a.Desc,0x20,0,0,0,0,out _)==0,
                    "all pending counts released");
                Require(Mark(a,path,true)==0 && lab.Tree.Find(path)!=null,"mark never deletes immediately");
                lab.Close(a);
                Require(lab.Fs.Open(path,0,R,out _,out _,out _,out _)==STATUS_DELETE_PENDING,
                    "ordinary nonfinal cleanup keeps disposition");
                lab.Close(last,CleanupDelete);
                lab.Close(b);
                Require(lab.Tree.Find(path)==null && lab.Tree.Find(other)!=null && lab.Stops==0,
                    "last cleanup may be a read-only descriptor");
            });
            Case("folder-disposition",lab=>
            {
                const string path=@"\folder";
                var d=lab.New(path,0,Directory);
                int Mark(bool value)=>lab.Fs.SetDelete(d.Node,d.Desc,path,value);
                Require(Mark(true)==0 &&
                    lab.Fs.Create(@"\folder\child",0,Edit,0,[],0,out _,out _,out _,out _)!=0,"child denied while pending");
                Require(Mark(false)==0,"cancel folder disposition");
                var child=lab.New(@"\folder\child");
                Require(Mark(true)==STATUS_DIRECTORY_NOT_EMPTY,"cannot mark populated directory");
                lab.Close(child);lab.Close(d);
                Require(lab.Stops==0 && lab.Tree.Find(@"\folder\child")!=null,"cancelled folder preserved");
            });
            Case("temporary-not-last",lab=>
            {
                const string path=@"\temporary";
                var survivor=lab.New(path);
                var temporary=lab.Open(path,Delete,OnClose);
                lab.Close(temporary); // CleanupDelete is only sent on the final cleanup for this node.
                int reopen=lab.Fs.Open(path,0,R,out var n,out var d,out _,out _);
                if(reopen==0)lab.Close(new(n,d));
                var other=lab.New(@"\other");
                int rename=lab.Fs.Rename(other.Node,other.Desc,@"\other",path,true);
                lab.Close(survivor,CleanupDelete);
                lab.Close(other);
                Require(reopen==STATUS_DELETE_PENDING && rename!=0 && lab.Stops==0 &&
                    lab.Tree.Find(path)==null && lab.Tree.Find(@"\other")!=null,
                    $"delete-on-close not last: reopen={reopen:X8} replace={rename:X8}");
            });
            Case("committed-prefix",lab=>
            {
                var h=lab.Open(@"\dir\file");
                Require(lab.Fs.Overwrite(h.Node,h.Desc,0,false,0,out var truncated)==0 && truncated.FileSize==0,
                    "overwrite acknowledged separately");
                Require(lab.Put(h,[5,7,9])==0 && lab.Fs.Flush(h.Node,h.Desc,out var saved)==0 &&
                    saved.FileSize==3,"first write committed");
                lab.File.FailFlush=true;
                Require(lab.Put(h,[6,8],3)==STATUS_IO_DEVICE_ERROR &&
                    lab.Counters.BytesWritten==3 && lab.Stops==1,"second write failed");
                lab.Close(h);
            });
            Case("committed-prefix-reopen",lab=>
            {
                var h=lab.Open(@"\hardlink",R);
                Require(lab.Bytes(h) is [5,7,9] && lab.Log.RecoveredTailBytes>0,
                    "reopen exposes acknowledged prefix, not failed append or old EOF");
                lab.Close(h);
            },"committed-prefix");
            Case("dispatch-diagnostics",lab=>
            {
                int stop=0;
                lab.Counters.UnexpectedStop=()=>stop++;
                lab.Fs.DispatcherStopped(true);
                Require(stop==0 && lab.Counters.Errors==0,"ordinary dispatcher exit");
                var read=lab.Open(@"\hardlink",R);
                lab.Fs.DispatcherStopped(false);
                Require(stop==1 && lab.Counters.Errors==1 && !string.IsNullOrEmpty(lab.Counters.LastError),"unexpected stop delivered");
                lab.Fs.Unmounted(null!);
                lab.Close(read);
                Require(lab.Counters.Activity.OpenReadHandles==0,"late close after unmount");
            });
            Case("descriptor-grants",lab=>
            {
                var item=lab.New(@"\granted");
                var other=lab.Open(@"\dir\file");
                var read=lab.Open(@"\granted",R|ReadAttrs);
                long before=lab.Tree.Generation;
                foreach(var h in new[]{read,new FileContext(item.Node,other.Desc)})
                {
                    Require(lab.Put(h,[9])==STATUS_ACCESS_DENIED &&
                        lab.Fs.SetBasicInfo(h.Node,h.Desc,1,0,0,0,0,out _)==STATUS_ACCESS_DENIED &&
                        lab.Fs.SetFileSize(h.Node,h.Desc,4,false,out _)==STATUS_ACCESS_DENIED &&
                        lab.Fs.SetDelete(h.Node,h.Desc,@"\granted",true)==STATUS_ACCESS_DENIED &&
                        lab.Fs.Rename(h.Node,h.Desc,@"\granted",@"\else",true)==STATUS_ACCESS_DENIED,
                        "read-only and foreign descriptor cannot mutate node");
                }
                Require(lab.Tree.Generation==before && lab.Stops==0,"bad access is a local refusal only");
                lab.Close(read);lab.Close(item);lab.Close(other);
            });
            Case("failed-source",lab=>
            {
                var read=lab.Open(@"\dir\file");
                catalog.Invalidate(new IOException("synthetic source cutoff"));
                byte[] dest=[17,18,19];
                Require(lab.Get(read,dest,out var done)==STATUS_DEVICE_NOT_CONNECTED && done==0 && dest is [17,18,19] &&
                    lab.Put(read,[3])==STATUS_DEVICE_NOT_CONNECTED &&
                    lab.Fs.Flush(read.Node,read.Desc,out _)==STATUS_DEVICE_NOT_CONNECTED,"source loss prevents further data callbacks");
                lab.Close(read);
                Require(lab.Tree.Generation==0 && !lab.Fs.Drain() && lab.Counters.Activity.OpenReadHandles==0,
                    "source failure is not a successful drain");
            });
            Require(Hash()==Pin,"original image unchanged");
            Require(failures==0,$"managed callback failures: {failures}");
            Console.WriteLine($"PASS {cases} managed workspace callback scenarios without a mount");
        }
    }
}
