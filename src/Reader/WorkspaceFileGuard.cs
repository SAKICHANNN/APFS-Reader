using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Apfs.Core;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

// Minimal view needed to project an already committed journal. It cannot
// open paths, rename stages or publish a workspace. Live sessions still
// acquire and hold the concrete guard throughout the entire operation.
internal interface ICommittedJournal
{
    FileStream Stream {get;}
    string PartialPath {get;}
}

// Windows x64 工作区只接收本机 NTFS 的普通文件。卷根以外的每次打开都相对于
// 已经持有的父目录句柄，只交给系统一个经过检查的名称，绝不按整条路径写入。
internal sealed partial class WorkspaceFileGuard:IDisposable,ICommittedJournal
{
    readonly List<SafeFileHandle> parents=[];
    readonly SafeFileHandle handle;
    sealed record PendingImage(string Parent,string Target,string Staged,FileKey Key,long Length);
    readonly PendingImage? image;
    internal string PartialPath {get;}="";
    int disposed;
    internal FileStream Stream {get;}
    FileStream ICommittedJournal.Stream=>Stream;
    string ICommittedJournal.PartialPath=>PartialPath;

    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeName { public ushort Length,Capacity;public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    struct Attributes
    {
        public uint Length;
        public nint Root,Name;
        public uint Flags;
        public nint Security,Quality;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Status { public nint Result,Information; }
    [StructLayout(LayoutKind.Sequential)]
    struct Space { public long Total,Caller,Actual;public uint Sectors,Bytes; }

    [DllImport("ntdll.dll")]
    static extern int NtCreateFile(out SafeFileHandle handle,uint access,ref Attributes attributes,out Status status,
        nint allocation,uint fileAttributes,uint share,uint disposition,uint options,nint ea,uint eaLength);
    [DllImport("ntdll.dll")]
    static extern int NtQueryVolumeInformationFile(SafeFileHandle file,out Status status,out Space space,uint size,int kind);
    [DllImport("ntdll.dll")]
    static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle file,nint name,uint capacity,out uint serial,
        out uint maxComponent,out uint flags,StringBuilder fs,uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle file,StringBuilder path,uint size,uint flags);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,[Out] byte[] data,uint size);
    [DllImport("ntdll.dll")]
    static extern int NtSetInformationFile(SafeFileHandle file,out Status status,byte[] data,uint size,int kind);

    static IOException Error(string message,int? status=null)
    {
        int code=status.HasValue?(int)RtlNtStatusToDosError(status.Value):Marshal.GetLastPInvokeError();
        return new IOException($"{message} {new Win32Exception(code).Message}（{code}）",unchecked((int)0x80070000)|code);
    }

    // 不规范化、不搜索。拒绝会被 Windows 改写或在界面上产生歧义的拼写。
    internal static string[] CheckPath(string path)=>Components(path,".apfswork");
    internal static string[] CheckImagePath(string path)=>Components(path,".apfs");
    internal static string[] CheckDiskPath(string path)=>Components(path,".img");
    static string[] Components(string path,string suffix)
    {
        if(string.IsNullOrEmpty(path) || path.Length is <4 or >WindowsInput.MaxPath-64 ||
            !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
            path.AsSpan(2).ContainsAny(':','/') || WindowsNames.HasDisplayControl(path))
            throw new IOException("请选择本机固定磁盘上的绝对路径，不支持网络、设备或备用数据流。");
        string[] names=path[3..].Split('\\');
        if(names.Length>256)throw new IOException("本地工作区路径层级过深。");
        foreach(string part in names)
        {
            WindowsInput.CheckPart(part);
            if(char.IsWhiteSpace(part[0]) || char.IsWhiteSpace(part[^1]) ||
                part.EnumerateRunes().Any(r=>r==Rune.ReplacementChar))
                throw new IOException("工作区路径中含有不明确的名称。");
            if(part.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
                throw new IOException("不能在分片镜像内部保存本地工作区。");
        }
        if(!names[^1].EndsWith(suffix,StringComparison.OrdinalIgnoreCase))
            throw new IOException($"请选择扩展名为 {suffix} 的本地文件。");
        WindowsInput.CheckPart(names[^1].AsSpan(0,names[^1].Length-suffix.Length));
        return names;
    }

    static string FinalName(SafeFileHandle file)
    {
        var value=new StringBuilder(WindowsInput.MaxPath);
        uint n=GetFinalPathNameByHandleW(file,value,(uint)value.Capacity,1); // VOLUME_NAME_GUID
        if(n==0 || n>=value.Capacity)throw Error("无法确认工作区所在卷和实际路径。");
        return value.ToString();
    }

    enum Mode { Parent,Destination,Probe,Create,Existing,Partial,Examine,NewCheckFolder,MountParent }

    static SafeFileHandle Relative(SafeFileHandle parent,string name,Mode mode)
    {
        const uint Sync=0x100000,ReadAttributes=0x80,ListAndTraverse=0x21,GenericReadWrite=0xc0000000;
        const uint Directory=1,NonDirectory=0x40,Synchronous=0x20,NoRecall=0x400000,OpenReparse=0x200000;
        const uint FileOpen=1,FileCreate=2; // NT 对应 OPEN_EXISTING、CREATE_NEW，无覆盖分支。
        bool directory=mode is Mode.Parent or Mode.Destination or Mode.NewCheckFolder or Mode.MountParent;
        bool create=mode is Mode.Create or Mode.Partial or Mode.NewCheckFolder;
        bool write=mode is Mode.Create or Mode.Partial or Mode.Existing;
        uint access=Sync|(write?GenericReadWrite:mode==Mode.Examine?0x80000000U:ReadAttributes|(directory?ListAndTraverse:0));
        if(mode==Mode.Destination)access|=2; // FILE_ADD_FILE on the held directory only.
        if(mode==Mode.MountParent)access|=4; // FILE_ADD_SUBDIRECTORY on the existing folder.
        if(mode==Mode.Partial)access|=0x10000; // DELETE 仅用于同目录新建的 .partial 按句柄改名。
        uint options=Synchronous|OpenReparse|(directory?Directory:NonDirectory|NoRecall);
        var chars=GCHandle.Alloc(name,GCHandleType.Pinned);
        GCHandle entry=default;
        bool held=false;
        try
        {
            ushort size=checked((ushort)(name.Length*2));
            entry=GCHandle.Alloc(new UnicodeName{Length=size,Capacity=size,Buffer=chars.AddrOfPinnedObject()},GCHandleType.Pinned);
            parent.DangerousAddRef(ref held);
            var attrs=new Attributes{Length=(uint)Marshal.SizeOf<Attributes>(),Root=parent.DangerousGetHandle(),
                Name=entry.AddrOfPinnedObject(),Flags=0x1040}; // OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE
            int result=NtCreateFile(out var file,access,ref attrs,out var status,0,0x80,write || mode==Mode.Examine?0u:3u,
                create?FileCreate:FileOpen,options,0,0);
            if(result!=0 || file.IsInvalid || status.Information!=(create?2:1))
            {
                file.Dispose();
                if(result!=0)throw Error(mode switch
                {
                    Mode.Create=>"不能新建工作区，已有文件不会被覆盖。",
                    Mode.MountParent=>"The local folder cannot accept a temporary mount.",
                    Mode.Destination=>"无法确认目标目录允许新建文件，请另选位置。",
                    Mode.Partial=>"不能新建镜像临时文件，已有文件不会被覆盖。",
                    _=>$"不能安全打开本地路径（{result:X8}）。"
                },result);
                throw new IOException("工作区文件的打开结果与要求不符。");
            }
            return file;
        }
        finally
        {
            if(held)parent.DangerousRelease();
            if(entry.IsAllocated)entry.Free();
            chars.Free();
        }
    }

    static LocalStamp Confirm(SafeFileHandle file,string path,bool directory,ulong volume)
    {
        var stamp=WindowsInput.Stamp(file,directory);
        if(stamp.Key.Volume!=volume || !FinalName(file).Equals(path,StringComparison.Ordinal))
            throw new IOException("工作区的实际路径或卷标识发生变化。");
        return stamp;
    }

    static void OnlyDataStream(SafeFileHandle file)
    {
        byte[] info=new byte[1024];
        if(!GetFileInformationByHandleEx(file,7,info,(uint)info.Length))throw Error("无法检查工作区文件的数据流。");
        if(BinaryPrimitives.ReadUInt32LittleEndian(info)!=0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(4))!=14 ||
            !MemoryMarshal.Cast<byte,char>(info.AsSpan(24,14)).SequenceEqual("::$DATA"))
            throw new IOException("工作区文件包含额外数据流，拒绝写入。");
    }

    internal static WorkspaceFileGuard Open(string path,bool create)=>new(path,create);
    internal static WorkspaceFileGuard Examine(string path)=>new(path,false,inspect:true);

    readonly (string Path,LocalStamp Stamp)? inspectedWorkspace;
    internal void VerifyLocalHistory()
    {
        if(inspectedWorkspace is not {} original || destination!=null || Stream.CanWrite || !Stream.CanRead ||
            Confirm(handle,original.Path,false,original.Stamp.Key.Volume)!=original.Stamp)
            throw new IOException("The original workspace is no longer available at the same location.");
        OnlyDataStream(handle);
    }
    internal static WorkspaceFileGuard StageImage(string target,long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return new(target,true,bytes);
    }

    internal static WorkspaceFileGuard StageRecovery(string target,long bytes)
    {
        if(bytes<3*4096 || bytes%4096!=0)throw new InvalidDataException("恢复副本必须包含完整的提交页。");
        return new(target,true,bytes,recovery:true);
    }

    static (string Parent,ulong Volume) PinParents(string path,string[] parts,List<SafeFileHandle> parents)
    {
        string drive=path[..3];
        if(new DriveInfo(drive).DriveType!=DriveType.Fixed)
            throw new IOException("工作区只支持本机固定 NTFS 磁盘。");
        var root=WindowsInput.Open(drive,true,list:true)!;
        parents.Add(root);
        string current=FinalName(root);
        if(current.Length!=49 || !current.StartsWith(@"\\?\Volume{",StringComparison.Ordinal) ||
            !Guid.TryParseExact(current.AsSpan(10,38),"B",out _) || current[^1]!='\\')
            throw new IOException("工作区必须位于可明确识别的本地卷。");
        var fs=new StringBuilder(64);
        if(!GetVolumeInformationByHandleW(root,0,0,out _,out _,out uint flags,fs,64))
            throw Error("无法检查工作区文件系统。");
        if(fs.ToString()!="NTFS" || (flags&0x80000)!=0)
            throw new IOException("工作区需要可写的本机 NTFS 文件系统。");
        ulong volume=WindowsInput.Stamp(root,true).Key.Volume;
        for(int i=0;i<parts.Length-1;i++)
        {
            current=Path.Combine(current,parts[i]);
            // RequireLocal 自行添加扩展前缀。枚举额外检查仅枚举时报告的占位标记。
            WindowsInput.RequireLocal(current[4..],true,true);
            var next=Relative(parents[^1],parts[i],Mode.Parent);
            parents.Add(next);
            Confirm(next,current,true,volume);
        }
        return(current,volume);
    }

    static void CheckVacantImage(string parent,string name,List<SafeFileHandle> parents,long size)
    {
        CheckUnusedName(parent,name,parents);
        FreshImageFile.RequireRoom(AvailableBytes(parents[^1]),size);
    }

    static void CheckUnusedName(string parent,string name,List<SafeFileHandle> parents)
    {
        CheckImageParent(parents[^1]);
        if(WindowsInput.RequireLocal(Path.Combine(parent,name)[4..],false,true,true))
            throw new IOException(name.EndsWith(ReceiptSuffix,StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(DeviceReceiptSuffix,StringComparison.OrdinalIgnoreCase)?
                "同名凭证已存在，未覆盖。请重试或换个文件夹。":name.EndsWith(".apfsidx",StringComparison.OrdinalIgnoreCase)?
                "同名索引已经存在，不能覆盖。请使用新的文件名。":name.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase)?
                "目标工作区已经存在，不能覆盖。":"目标镜像已经存在，不能覆盖。");
    }

    // Advisory before disconnecting an editable drive. The publisher repeats
    // every check with its own pinned parents and a non-replacing final rename.
    readonly NativeDiskLayout? diskPlan;
    internal bool IsNewDisk(NativeDiskLayout layout)=>diskPlan==layout && image?.Length==layout.DiskBytes;
    bool diskStarted;
    internal void BeginDisk(NativeDiskLayout layout)
    {
        if(diskStarted || !IsNewDisk(layout) || allocation!=FreshImageFile.DiskAllocation(layout,copy) ||
            Stream.Position!=0 || PartialPath.Length==0)
            throw new InvalidDataException("A new matching disk stage is required.");
        diskStarted=true;
        if(allocation==ImageAllocation.Dense)
        {
            if(Stream.Length!=0)throw new InvalidDataException("Expected an empty disk stage.");
        }
        else
        {
            // Only the verified new sparse file may already have its final
            // logical length. Recheck the exact handle before writing GPT.
            VerifyStage();
            CheckSparseTail(empty:true);
        }
    }

    internal static WorkspaceFileGuard StageDisk(string path,NativeDiskLayout layout,CopyLayout? copy=null)
    {
        if(copy==null)layout.Check();else layout.CheckCopy();
        return new(path,true,layout.DiskBytes,disk:layout,sparse:FreshImageFile.DiskAllocation(layout,copy),copy:copy);
    }

    internal static void PreviewDisk(string path,NativeDiskLayout layout,long? required=null)
    {
        layout.Check();
        if(required<layout.DiskBytes)throw new ArgumentOutOfRangeException(nameof(required));
        _=InspectLocation(path,CheckDiskPath(path),required??layout.DiskBytes,
            sparseDisk:FreshImageFile.DiskAllocation(layout)==ImageAllocation.SparseStage);
    }

    internal static void PreviewCopyPair(string path,long bytes,bool sparse,bool disk=false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var journal=CheckPath(NativeVolumes.WorkspacePath(path));
        _=InspectLocation(path,disk?CheckDiskPath(path):CheckImagePath(path),bytes,journal[^1],sparseDisk:sparse);
    }

    internal static void PreviewImage(string path,long bytes)=>PreviewFile(path,CheckImagePath(path),bytes);
    internal static void PreviewNewIndex(string path,long bytes)=>PreviewFile(path,CheckIndexPath(path),bytes);
    internal static void PreviewWorkspace(string path,long bytes)=>PreviewFile(path,CheckPath(path),bytes);
    static void PreviewFile(string path,string[] parts,long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        _=InspectLocation(path,parts,bytes);
    }

    // Derive the second name here. Check both prospective siblings and
    // caller-specific free space through one set of pinned NTFS parents.
    internal static long InspectLocalPair(string path)
    {
        string[] parts=CheckPath(path);
        var companion=CheckImagePath(LocalDrives.StarterPath(path));
        return InspectLocation(path,parts,null,companion[^1]);
    }

    static long InspectLocation(string path,string[] parts,long? bytes,string? companion=null,bool sparseDisk=false)
    {
        var held=new List<SafeFileHandle>();
        try
        {
            var (parent,_)=PinParents(path,parts,held);
            if(sparseDisk)RequireSparseParent(held);
            CheckUnusedName(parent,parts[^1],held);
            if(companion!=null)CheckUnusedName(parent,companion,held);
            long available=AvailableBytes(held[^1]);
            if(bytes.HasValue)FreshImageFile.RequireRoom(available,bytes.Value);
            // Ask NTFS for FILE_ADD_FILE on this exact directory, with no
            // test file and no grant of access beyond the caller's own token.
            using var access=Relative(held[^1],"",Mode.Destination);
            if(WindowsInput.Stamp(access,true).Key!=WindowsInput.Stamp(held[^1],true).Key)
                throw new IOException("目标目录身份已变化。");
            return available;
        }
        finally{for(int i=held.Count-1;i>=0;i--)held[i].Dispose();}
    }

    WorkspaceFileGuard(string path,bool create,long? imageBytes=null,bool inspect=false,bool recovery=false,
        SourceExclusion? exclude=null,long? indexPartitionBytes=null,ImageAllocation sparse=ImageAllocation.Dense,
        ReceiptKind? receiptKind=null,NativeDiskLayout? disk=null,FileKey? receiptFolder=null,SparseExport? export=null,
        CopyLayout? copy=null)
    {
        if((sparse==ImageAllocation.SparseExport)!=(export!=null))
            throw new InvalidOperationException("Missing or unexpected APFS export plan.");
        if((sparse==ImageAllocation.SparseCopy)!=(copy!=null))
            throw new InvalidOperationException("Missing or unexpected APFS copy plan.");
        this.copy=copy;
        this.export=export;
        bool receipt=receiptKind!=null;
        if(disk!=null)
        {
            if(copy==null)disk.Check();else disk.CheckCopy();
            if(!create || inspect || recovery || receipt || indexPartitionBytes!=null || exclude!=null ||
                sparse!=FreshImageFile.DiskAllocation(disk,copy) || imageBytes!=disk.DiskBytes)
                throw new InvalidOperationException("GPT 输出只允许新建独立的本机磁盘镜像。");
            diskPlan=disk;
        }
        if(receiptFolder!=null && (!receipt || !create && receiptKind!=ReceiptKind.Workspace))
            throw new InvalidOperationException("This operation cannot use a pinned receipt folder.");
        if(receipt && (recovery || exclude!=null || indexPartitionBytes!=null || sparse!=ImageAllocation.Dense ||
            create==inspect || (create?imageBytes is not (>0 and <=NativeVolumeReceipt.Limit):imageBytes!=null)))
            throw new InvalidOperationException("无效的回执读写请求。");
        if(sparse!=ImageAllocation.Dense && (!create || inspect || recovery || exclude!=null ||
            indexPartitionBytes!=null || !ValidSparseTarget(path,imageBytes??0,sparse)))
            throw new InvalidOperationException("无效的稀疏镜像暂存请求。");
        string[] parts=disk!=null?CheckDiskPath(path):receipt?Components(path,Suffix(receiptKind!.Value)):
            indexPartitionBytes.HasValue?CheckIndexPath(path):
            imageBytes.HasValue && !recovery?CheckImagePath(path):CheckPath(path);
        if(indexPartitionBytes is long length)
        {
            ArgumentNullException.ThrowIfNull(exclude);
            long bytes=PartitionIndexFile.ExpectedBytes(length);
            if(recovery || create==inspect || imageBytes!=(create?bytes:null) || exclude.Verify().Size!=length)
                throw new IOException("分区索引的来源长度或打开模式不符。");
        }
        SafeFileHandle? opened=null;
        try
        {
            var (current,volume)=PinParents(path,parts,parents);
            if(receiptFolder is {} expected && WindowsInput.Stamp(parents[^1],true).Key!=expected)
                throw new IOException("保存凭证的文件夹已变化。请重新选择。");
            string parent=current,name=parts[^1];
            if(exclude!=null)destination=PinDestination(exclude,parent,volume);
            if((receipt || indexPartitionBytes.HasValue) && !create)CheckImageParent(parents[^1]);
            if(imageBytes is long size)
            {
                if(sparse!=ImageAllocation.Dense)RequireSparseParent(parents);
                CheckVacantImage(parent,name,parents,InitialRegion(size,sparse));
                name=".apfs-"+Guid.NewGuid().ToString("N")+".partial";
                PartialPath=Path.Combine(Path.GetDirectoryName(path)!,name);
            }
            current=Path.Combine(current,name);
            if(!create)WindowsInput.RequireLocal(current[4..],false,true);
            using var probe=create?null:Relative(parents[^1],name,Mode.Probe);
            LocalStamp? before=probe==null?null:Confirm(probe,current,false,volume);
            var mode=imageBytes.HasValue?Mode.Partial:create?Mode.Create:inspect?Mode.Examine:Mode.Existing;
            opened=AtWriteBoundary(destination,()=>Relative(parents[^1],name,mode));
            var after=Confirm(opened,current,false,volume);
            if(create?after.Length!=0:after!=before)
                throw new IOException("工作区文件已变化，不能继续打开。");
            OnlyDataStream(opened);
            destination?.Verify();
            if(inspect && exclude==null && !receipt && indexPartitionBytes==null &&
                current.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))inspectedWorkspace=(current,after);
            if(imageBytes.HasValue)image=new(parent,parts[^1],current,after.Key,imageBytes.Value);
            handle=opened;
            Stream=new FileStream(handle,inspect?FileAccess.Read:FileAccess.ReadWrite,1,false);
            if(sparse!=ImageAllocation.Dense)BeginSparseImage(sparse);
        }
        catch(Exception error)
        {
            try{Stream?.Dispose();}
            finally{opened?.Dispose();ReleaseParents();}
            if(imageBytes.HasValue && opened!=null)
                throw new IOException($"未能初始化新镜像，请勿使用未验证文件 {PartialPath}。",error);
            throw;
        }
    }

    static void CheckImageParent(SafeFileHandle parent)
    {
        // FileCaseSensitiveInfo。拒绝同一目录中可能并存多个仅大小写不同的目标。
        byte[] flags=new byte[4];
        if(!GetFileInformationByHandleEx(parent,23,flags,4))throw Error("无法确认目标目录的大小写规则。");
        if(BinaryPrimitives.ReadUInt32LittleEndian(flags)!=0)
            throw new IOException("新镜像不支持区分大小写的目标目录。");
    }

    internal void VerifyStage()
    {
        var plan=image??throw new InvalidOperationException();
        var state=Confirm(handle,plan.Staged,false,plan.Key.Volume);
        if(state.Key!=plan.Key || state.Length!=plan.Length || FinalName(parents[^1])!=plan.Parent)
            throw new IOException("临时镜像的位置、身份或长度已改变。");
        OnlyDataStream(handle);
        CheckImageParent(parents[^1]);
        CheckSparseTail();
        FreshImageFile.RequireRoom(AvailableBytes(),0);
        destination?.Verify();
    }

    internal void PublishStage(FreshImageFile owner,CancellationToken cancel)
    {
        if(!owner.CanPublish(this))throw new InvalidOperationException("只能提交已封存且经调用方核对的新镜像。");
        RenameStage(cancel);
    }

    void RenameStage(CancellationToken cancel)
    {
        var plan=image??throw new InvalidOperationException();
        VerifyStage();
        // Windows x64 FILE_RENAME_INFORMATION：ReplaceIfExists=FALSE，只传已核对的单一文件名。
        // 不按整条路径再次查找父目录，也不允许回退到覆盖式移动。
        var parent=parents[^1];
        byte[] name=Encoding.Unicode.GetBytes(plan.Target);
        var info=new byte[24+name.Length];
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(16),name.Length);
        name.CopyTo(info,20);
        bool held=false;
        try
        {
            parent.DangerousAddRef(ref held);
            BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(8),parent.DangerousGetHandle().ToInt64());
            int result=AtWriteBoundary(destination,()=>
            {
                cancel.ThrowIfCancellationRequested();
                return NtSetInformationFile(handle,out _,info,(uint)info.Length,10); // FileRenameInformation
            });
            if(result!=0)throw Error("未能保存新镜像，未替换已有文件。请勿使用 .partial 文件。",result);
        }
        finally{if(held)parent.DangerousRelease();}
    }

    internal long AvailableBytes()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0 || handle.IsClosed,this);
        return AvailableBytes(handle);
    }

    static long AvailableBytes(SafeFileHandle handle)
    {
        // FileFsFullSizeInformation，直接查询已打开文件所在卷，遵守调用者配额。
        int result=NtQueryVolumeInformationFile(handle,out var status,out var space,32,7);
        if(result!=0)throw Error("无法读取工作区剩余空间。",result);
        if(status.Information!=32 || space.Caller<0 || space.Caller>space.Total || space.Sectors==0 || space.Bytes==0 ||
            space.Caller>long.MaxValue/space.Sectors/space.Bytes)
            throw new IOException("工作区可用容量信息无效。");
        return space.Caller*space.Sectors*space.Bytes;
    }

    void ReleaseParents()
    {
        destinationVolume?.Dispose();
        for(int i=parents.Count-1;i>=0;i--)parents[i].Dispose();
        parents.Clear();
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        try{Stream.Dispose();}
        finally{ReleaseParents();}
    }
}
