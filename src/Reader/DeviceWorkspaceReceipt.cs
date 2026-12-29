using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Device;

namespace Apfs.Reader;

/// <summary>
/// One portable reference to both files used by an existing device workspace.
/// The checksum detects copying errors. It does not prove authorship or freshness.
/// Obtain the text independently and keep the original partition, index and journal.
/// </summary>
public sealed class DeviceWorkspaceReceipt
{
    const string Prefix="APFS-DEVICE-1.";
    const int Body=142,Bytes=Body+32;
    public const int Length=246;
    public Guid PartitionId {get;}
    public int PartitionNumber {get;}
    public long PartitionBytes {get;}
    public Guid ContainerId {get;}
    public ulong Checkpoint {get;}
    public Guid VolumeId {get;}
    public ulong VolumeXid {get;}
    public string IndexSha256 {get;}
    public string WorkspaceSha256 {get;}

    static ArgumentException Invalid()=>new("设备回执不完整或校验不符。请粘贴安全卸载后单独保存的整条设备回执。");

    DeviceWorkspaceReceipt(Guid partition,int number,long bytes,Guid container,ulong checkpoint,
        Guid volume,ulong xid,string index,string workspace)
    {
        if(partition==Guid.Empty || number is <1 or >16384 || bytes is <4096 or >(16L<<40) || bytes%512!=0 ||
            container==Guid.Empty || volume==Guid.Empty || xid==0 || xid>checkpoint ||
            index==workspace || index.All(c=>c=='0') || workspace.All(c=>c=='0'))throw Invalid();
        PartitionId=partition;PartitionNumber=number;PartitionBytes=bytes;
        ContainerId=container;Checkpoint=checkpoint;VolumeId=volume;VolumeXid=xid;
        IndexSha256=index;WorkspaceSha256=workspace;
    }

    public static DeviceWorkspaceReceipt Capture(DriveStatus ended)
    {
        if(ended.DeviceWorkspace is not {} source || ended.WorkspaceSha256 is not {} digest ||
            !DriveController.ValidReceipt(ended,true) || source.IndexSha256==digest)
            throw new IOException("缺少已核对的设备工作区卸载回执。请保留原盘、索引和工作区。");
        return new(source.PartitionId,source.PartitionNumber,source.PartitionBytes,
            ended.ContainerId,ended.Checkpoint,ended.VolumeId,ended.VolumeXid,source.IndexSha256,digest);
    }

    // Fixed-width network order, D1 domain tag and one unpadded ASCII spelling.
    // No path, drive letter, session, disk number, user label or hardware token.
    public string Encode()
    {
        Span<byte> data=stackalloc byte[Bytes];
        "D1"u8.CopyTo(data);
        PartitionId.TryWriteBytes(data[2..18],true,out _);
        BinaryPrimitives.WriteInt32BigEndian(data[18..],PartitionNumber);
        BinaryPrimitives.WriteInt64BigEndian(data[22..],PartitionBytes);
        ContainerId.TryWriteBytes(data[30..46],true,out _);
        BinaryPrimitives.WriteUInt64BigEndian(data[46..],Checkpoint);
        VolumeId.TryWriteBytes(data[54..70],true,out _);
        BinaryPrimitives.WriteUInt64BigEndian(data[70..],VolumeXid);
        Convert.FromHexString(IndexSha256).CopyTo(data[78..110]);
        Convert.FromHexString(WorkspaceSha256).CopyTo(data[110..Body]);
        SHA256.HashData(data[..Body],data[Body..]);
        return Prefix+Convert.ToBase64String(data).Replace('+','-').Replace('/','_');
    }

    public static DeviceWorkspaceReceipt Parse(string text)
    {
        if(text is not {Length:Length} || !text.StartsWith(Prefix,StringComparison.Ordinal))throw Invalid();
        Span<byte> data=stackalloc byte[Bytes];
        if(!Convert.TryFromBase64String(text[Prefix.Length..].Replace('-','+').Replace('_','/'),data,out int used) ||
            used!=Bytes || !data[..2].SequenceEqual("D1"u8) ||
            !data[Body..].SequenceEqual(SHA256.HashData(data[..Body])))throw Invalid();
        var receipt=new DeviceWorkspaceReceipt(new Guid(data[2..18],true),
            BinaryPrimitives.ReadInt32BigEndian(data[18..]),BinaryPrimitives.ReadInt64BigEndian(data[22..]),
            new Guid(data[30..46],true),BinaryPrimitives.ReadUInt64BigEndian(data[46..]),
            new Guid(data[54..70],true),BinaryPrimitives.ReadUInt64BigEndian(data[70..]),
            Convert.ToHexString(data[78..110]),Convert.ToHexString(data[110..Body]));
        if(text!=receipt.Encode())throw Invalid();
        return receipt;
    }

    // An .apfsdevice holds exactly the same 246 ASCII characters as the
    // clipboard code, with no file paths, BOM, comments or trailing newline.
    internal static DeviceWorkspaceReceipt Decode(ReadOnlySpan<byte> data)
    {
        if(data.Length!=Length || data.ContainsAnyExceptInRange((byte)33,(byte)126))
            throw new InvalidDataException("不能识别设备凭证。请使用上次另存的完整文件。");
        try{return Parse(System.Text.Encoding.ASCII.GetString(data));}
        catch(ArgumentException error)
        {
            throw new InvalidDataException("设备凭证校验未通过。请重新选择上次保存的凭证。",error);
        }
    }

    public void SaveNew(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.SaveDeviceReceipt(path,this,cancel);
    public static DeviceWorkspaceReceipt Load(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.LoadDeviceReceipt(path,cancel);

    public bool Matches(Target target,DeviceVolume selected)=>
        target.PartitionId==PartitionId && target.PartitionNumber==PartitionNumber && target.Size==PartitionBytes &&
        selected.PartitionId==PartitionId && selected.ContainerId==ContainerId && selected.Checkpoint==Checkpoint &&
        selected.VolumeId==VolumeId && selected.VolumeXid==VolumeXid;

    // Both callers supply the partition and volume explicitly. The existing
    // worker reselects the pinned version and validates the index and journal.
    public DriveRequest Reopen(Target target,Guid volume,char? letter,string index,string workspace)
    {
        if(!target.HasHardwareToken || target.PartitionId!=PartitionId || target.PartitionNumber!=PartitionNumber ||
            target.Size!=PartitionBytes || volume!=VolumeId)
            throw new ArgumentException("所选设备分区或卷与设备回执不符。请重新识别并核对原盘。");
        return new DriveRequest
        {
            Device=target,Letter=letter,Volume=volume,ExpectedContainer=ContainerId,Checkpoint=Checkpoint,
            ExpectedVolumeXid=VolumeXid,PartitionIndex=index,ExpectedIndex=IndexSha256,Workspace=workspace,
            ExpectedWorkspace=WorkspaceSha256,CheckSpace=true
        }.Validate(false);
    }
}
