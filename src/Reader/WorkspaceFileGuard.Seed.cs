using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Apfs.Reader.Images;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Reader;

internal enum ImageAllocation { Dense,SparseSeed,SparseStage,SparseExport,SparseCopy }

// Only the fresh-image compiler lays out all live data and metadata in a
// known prefix. Never derive the reservation from the number of nonzero
// windows, or accept a caller-supplied estimate for an existing image.
internal sealed class SparseExport
{
    internal long Length {get;}
    internal long Prefix {get;}

    internal SparseExport(FreshImage recipe)
    {
        const long window=4L<<20;
        Length=recipe.Length;
        long used=recipe.UsedBytes;
        if(used<=0 || used>Length || Length%window!=0)
            throw new InvalidDataException("Invalid APFS export bounds.");
        Prefix=checked((used+window-1)/window*window);
    }
}

// Sparse allocation is only an initialization policy for CREATE_NEW image
// files. Existing inputs and journals cannot be marked sparse or deallocated.
internal sealed partial class WorkspaceFileGuard
{
    ImageAllocation allocation;
    readonly SparseExport? export;
    readonly CopyLayout? copy;
    CopyLayout.Growth? growth;

    internal CopyLayout.Growth TrackCopy(FreshImageFile owner)
    {
        if(allocation!=ImageAllocation.SparseCopy || copy==null || growth!=null ||
            !owner.CanTrackCopy(this,copy))throw new InvalidOperationException("Unbound sparse copy.");
        VerifyStage();
        return growth=new(copy);
    }

    internal long InitialRegion(long bytes,ImageAllocation policy)=>policy switch
    {
        ImageAllocation.SparseSeed=>FreshImageFile.SeedAllowance(bytes),
        ImageAllocation.SparseCopy=>copy==null?throw new InvalidOperationException():
            checked(copy.RequiredBytes+(diskPlan==null?0:2L*NativeDiskLayout.Padding)),
        ImageAllocation.SparseExport=>export?.Prefix??throw new InvalidOperationException(),
        _=>bytes
    };

    internal static WorkspaceFileGuard StageSparse(string target,long bytes,ImageAllocation policy,
        SparseExport? export=null,CopyLayout? copy=null)=>
        policy is ImageAllocation.SparseSeed or ImageAllocation.SparseStage or ImageAllocation.SparseExport or
            ImageAllocation.SparseCopy?
            new(target,true,bytes,sparse:policy,export:export,copy:copy):throw new ArgumentOutOfRangeException(nameof(policy));

    bool ValidSparseTarget(string target,long bytes,ImageAllocation policy)=>policy switch
    {
        ImageAllocation.SparseSeed=>FreshImageFile.SeedAllowance(bytes)>0 &&
            (target.EndsWith(".apfs.base.apfs",StringComparison.OrdinalIgnoreCase) ||
             NativeDiskLayout.Supported(bytes) && target.EndsWith(".img.base.apfs",StringComparison.OrdinalIgnoreCase)),
        ImageAllocation.SparseStage=>diskPlan==null?FreshImageFile.SparseStage(bytes):
            diskPlan.DiskBytes==bytes && FreshImageFile.DiskAllocation(diskPlan)==policy &&
            target.EndsWith(".img",StringComparison.OrdinalIgnoreCase),
        ImageAllocation.SparseCopy=>copy!=null && copy.RequiredBytes>0 && (diskPlan==null?
            !copy.Framed && copy.Length==bytes && target.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase):
            diskPlan.DiskBytes==bytes && FreshImageFile.DiskAllocation(diskPlan,copy)==policy &&
            target.EndsWith(".img",StringComparison.OrdinalIgnoreCase)),
        ImageAllocation.SparseExport=>export!=null && export.Length==bytes && export.Prefix<=bytes &&
            target.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase),
        _=>false
    };

    static void RequireSparseParent(List<SafeFileHandle> held)
    {
        const uint SupportsSparse=0x40;
        var fs=new StringBuilder(64);
        if(!GetVolumeInformationByHandleW(held[0],0,0,out _,out _,out uint flags,fs,64) ||
            (flags&SupportsSparse)==0 || fs.ToString()!="NTFS" ||
            (File.GetAttributes(held[^1])&(FileAttributes.Compressed|FileAttributes.Encrypted))!=0)
            throw new IOException("请在支持稀疏文件的本机 NTFS 卷上选择未压缩、未加密的文件夹。");
    }

    void BeginSparseImage(ImageAllocation policy)
    {
        const uint SetSparse=0x900c4;
        var p=image??throw new InvalidOperationException();
        if(allocation!=ImageAllocation.Dense || !ValidSparseTarget(p.Target,p.Length,policy) || destination!=null)
            throw new InvalidOperationException("Invalid sparse image plan.");
        RequireSparseParent(parents);
        var start=Confirm(handle,p.Staged,false,p.Key.Volume);
        if(start.Key!=p.Key || start.Length!=0 || Stream.Position!=0 ||
            (start.Attributes&(uint)(FileAttributes.Compressed|FileAttributes.Encrypted|FileAttributes.SparseFile))!=0)
            throw new IOException("镜像临时文件须为空，所在目录不能启用压缩或加密。");
        OnlyDataStream(handle);
        if(!DeviceIoControl(handle,SetSparse,null,0,[],0,out uint used,0) || used!=0)
            throw Error("无法为新建镜像启用稀疏存储。");
        allocation=policy;
        if(!File.GetAttributes(handle).HasFlag(FileAttributes.SparseFile))
            throw new IOException("无法确认新建镜像的稀疏属性。");
        Stream.SetLength(p.Length);
        if(Stream.Length!=p.Length || Stream.Position!=0)
            throw new IOException("无法准备镜像的完整长度。");
        CheckSparseTail(empty:true);
    }

    // Query the same exclusive handle. The new sparse file must start
    // with no allocated bytes. Starters and exports keep their unused
    // tail unallocated after sealing. Working images can use any window.
    void CheckSparseTail(bool empty=false)
    {
        if(allocation==ImageAllocation.Dense)return;
        var p=image??throw new InvalidOperationException();
        var flags=File.GetAttributes(handle);
        if((flags&(FileAttributes.SparseFile|FileAttributes.Compressed|FileAttributes.Encrypted))!=FileAttributes.SparseFile ||
            !ValidSparseTarget(p.Target,p.Length,allocation) || Stream.Length!=p.Length)
            throw new IOException("临时镜像的稀疏属性或长度已变化。");
        if(!empty && allocation==ImageAllocation.SparseStage)return;
        if(!empty && copy!=null)
        {
            // The plan contains APFS offsets. Check the corresponding
            // NTFS ranges without including the two allocated GPT edges.
            long startOfPartition=diskPlan?.PartitionStart??0;
            foreach(var gap in growth?.Holes()??copy.Holes())
            {
                Apfs.Core.Bounds.Require(copy.Length,gap.At,gap.Bytes);
                RequireHole(checked(startOfPartition+gap.At),gap.Bytes);
            }
            return;
        }
        long start=empty?0:InitialRegion(p.Length,allocation);
        if(start<p.Length)RequireHole(start,p.Length-start);
    }

    void RequireHole(long start,long length)
    {
        const uint QueryAllocatedRanges=0x940cf;
        byte[] region=new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(region,start);
        BinaryPrimitives.WriteInt64LittleEndian(region.AsSpan(8),length);
        if(!DeviceIoControl(handle,QueryAllocatedRanges,region,16,new byte[16],16,out uint used,0) || used!=0)
            throw new IOException("未能确认新建镜像的空白区域未分配。");
    }
}
