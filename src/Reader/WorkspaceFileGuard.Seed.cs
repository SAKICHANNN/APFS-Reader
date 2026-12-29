using System.Buffers.Binary;
using System.Text;

namespace Apfs.Reader;

internal enum ImageAllocation { Dense,SparseSeed,SparseStage }

// Sparse allocation is only an initialization policy for CREATE_NEW image
// files. Existing inputs and journals cannot be marked sparse or deallocated.
internal sealed partial class WorkspaceFileGuard
{
    ImageAllocation allocation;

    internal static WorkspaceFileGuard StageSparse(string target,long bytes,ImageAllocation policy)=>
        policy is ImageAllocation.SparseSeed or ImageAllocation.SparseStage?
            new(target,true,bytes,sparse:policy):throw new ArgumentOutOfRangeException(nameof(policy));

    static bool ValidSparseTarget(string target,long bytes,ImageAllocation policy)=>policy switch
    {
        ImageAllocation.SparseSeed=>FreshImageFile.SeedAllowance(bytes)>0 &&
            target.EndsWith(".apfs.base.apfs",StringComparison.OrdinalIgnoreCase),
        ImageAllocation.SparseStage=>bytes==FreshImageFile.WideStageLength,
        _=>false
    };

    void BeginSparseImage(ImageAllocation policy)
    {
        const uint SupportsSparse=0x40,SetSparse=0x900c4;
        var p=image??throw new InvalidOperationException();
        var fs=new StringBuilder(64);
        if(allocation!=ImageAllocation.Dense || !ValidSparseTarget(p.Target,p.Length,policy) || destination!=null ||
            !GetVolumeInformationByHandleW(parents[0],0,0,out _,out _,out uint flags,fs,64) ||
            (flags&SupportsSparse)==0 || fs.ToString()!="NTFS")
            throw new IOException("需要在支持稀疏文件的本机 NTFS 卷上新建镜像。");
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

    // Query the same exclusive handle. Before streaming, neither type
    // may have allocated bytes. The starter keeps the bounded-tail rule
    // even after sealing. Working images can allocate any verified window.
    void CheckSparseTail(bool empty=false)
    {
        if(allocation==ImageAllocation.Dense)return;
        var p=image??throw new InvalidOperationException();
        var flags=File.GetAttributes(handle);
        if((flags&(FileAttributes.SparseFile|FileAttributes.Compressed|FileAttributes.Encrypted))!=FileAttributes.SparseFile ||
            !ValidSparseTarget(p.Target,p.Length,allocation) || Stream.Length!=p.Length)
            throw new IOException("临时镜像的稀疏属性或长度已变化。");
        if(!empty && allocation==ImageAllocation.SparseStage)return;
        const uint QueryAllocatedRanges=0x940cf;
        long start=empty?0:FreshImageFile.SeedAllowance(p.Length);
        byte[] region=new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(region,start);
        BinaryPrimitives.WriteInt64LittleEndian(region.AsSpan(8),p.Length-start);
        if(!DeviceIoControl(handle,QueryAllocatedRanges,region,16,new byte[16],16,out uint used,0) || used!=0)
            throw new IOException("未能确认新建镜像的空白区域未分配。");
    }
}
