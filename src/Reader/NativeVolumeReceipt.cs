using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Reader;

/// <summary>
/// A portable reference from a verified detach. A checksum catches damage
/// during storage or transcription. It does not establish who supplied the
/// file or whether it is the latest receipt. No path or mount instruction is
/// stored here. Always select the image separately and verify its bytes.
/// </summary>
public sealed class NativeVolumeReceipt
{
    internal const int Limit=768;
    const string Header="APFS Reader volume receipt v1";
    const string DiskHeader="APFS Reader disk receipt v1";
    public NativeDiskLayout? Disk {get;}
    public string? PartitionSha256 {get;}
    /// <summary>The complete file length, including both GPT regions for a disk.</summary>
    public long ImageBytes {get;}
    public Guid ContainerId {get;}
    public Guid VolumeId {get;}
    public int Xid {get;}
    public string Sha256 {get;}
    public string? HistoryKey {get;}

    NativeVolumeReceipt(long bytes,Guid container,Guid volume,int xid,string digest,string? key,
        NativeDiskLayout? disk=null,string? partition=null)
    {
        if(disk==null)
        {
            if(partition!=null || !NativeVolumes.SizesMiB.Any(size=>((long)size<<20)==bytes))throw Invalid();
        }
        else if(!disk.Valid || disk.DiskBytes!=bytes || key!=null ||
            partition is not {Length:64} || !partition.All(char.IsAsciiHexDigit) ||
            partition!=partition.ToUpperInvariant() || partition.All(c=>c=='0') || partition==digest ||
            new HashSet<Guid>{Guid.Empty,disk.DiskId,disk.PartitionId,container,volume}.Count!=5)
            throw Invalid();
        if(container==Guid.Empty || volume==Guid.Empty || container==volume || xid<2 ||
            digest.Length!=64 || !digest.All(char.IsAsciiHexDigit) || digest.All(c=>c=='0') ||
            digest!=digest.ToUpperInvariant() ||
            key!=null && !NativeVolumes.HistoryMatches(key,xid,bytes,digest))
            throw Invalid();
        Disk=disk;PartitionSha256=partition;
        ImageBytes=bytes;ContainerId=container;VolumeId=volume;Xid=xid;Sha256=digest;HistoryKey=key;
    }

    static InvalidDataException Invalid()=>new("镜像回执格式或校验值不符。请使用上次安全卸载时独立保存的原始回执。");

    public static NativeVolumeReceipt Capture(DriveStatus ended)
    {
        if(ended.NativeDisk!=null || ended.NativeExistingSha256!=null ||
            !NativeVolumes.HasPublicationReceipt(ended) || ended.NativeXid is not >=2)
            throw new InvalidOperationException("需要已写入内容且通过安全卸载核对的镜像回执。");
        return new(ended.Capacity,ended.NativeContainerId!.Value,ended.NativeVolumeId!.Value,
            ended.NativeXid.Value,ended.NativeSha256!.ToUpperInvariant(),ended.NativeHistoryKey);
    }

    // Intentionally distinct from Capture. An APFS partition digest must
    // never be displayed, exported or used as a whole-file reference.
    public static NativeVolumeReceipt CaptureDisk(DriveStatus ended)
    {
        if(ended.NativeExistingSha256!=null || !NativeVolumes.HasDiskPublication(ended) || ended.NativeXid is not >=2)
            throw new InvalidOperationException("请先完成编辑、保存并安全卸载整个磁盘文件。");
        return new(ended.NativeDisk!.DiskBytes,ended.NativeContainerId!.Value,ended.NativeVolumeId!.Value,
            ended.NativeXid.Value,ended.NativeDiskSha256!,null,ended.NativeDisk,ended.NativeSha256!);
    }

    public bool Matches(NativeResumePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var p=plan.Previous.Expected;
        return plan.Disk==Disk && plan.PartitionSha256==PartitionSha256 &&
            (Disk==null?p.Bytes==ImageBytes:p.Bytes==Disk.PartitionBytes && Disk.DiskBytes==ImageBytes) &&
            p.ContainerId==ContainerId && p.VolumeId==VolumeId && p.Xid==Xid &&
            p.Sha256==Sha256 && (HistoryKey==null || plan.CanContinueWith(HistoryKey));
    }

    internal byte[] Encode()
    {
        string body=string.Create(CultureInfo.InvariantCulture,
            $"{(Disk==null?Header:DiskHeader)}\r\nBytes={ImageBytes}\r\nContainer={ContainerId:D}\r\nVolume={VolumeId:D}\r\nXid={Xid}\r\nSHA256={Sha256}\r\nHistory={HistoryKey??"-"}\r\n");
        if(Disk is {} disk)
            body+=string.Create(CultureInfo.InvariantCulture,
                $"Sector={disk.SectorBytes}\r\nDisk={disk.DiskId:D}\r\nPartition={disk.PartitionId:D}\r\nPartitionSHA256={PartitionSha256}\r\n");
        string check=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(body)));
        return Encoding.ASCII.GetBytes(body+"Check="+check+"\r\n");
    }

    internal static NativeVolumeReceipt Decode(ReadOnlySpan<byte> data)
    {
        if(data.Length is 0 or >Limit || data.ContainsAnyExceptInRange((byte)1,(byte)127))throw Invalid();
        var lines=Encoding.ASCII.GetString(data).Split("\r\n",StringSplitOptions.None);
        bool whole=lines[0]==DiskHeader;
        if((whole?lines.Length!=13:lines.Length!=9 || lines[0]!=Header) || lines[^1]!="")throw Invalid();
        string Field(int row,string name)=>lines[row].StartsWith(name,StringComparison.Ordinal)?
            lines[row][name.Length..]:throw Invalid();
        if(!long.TryParse(Field(1,"Bytes="),NumberStyles.None,CultureInfo.InvariantCulture,out long bytes) ||
            !Guid.TryParseExact(Field(2,"Container="),"D",out var container) ||
            !Guid.TryParseExact(Field(3,"Volume="),"D",out var volume) ||
            !int.TryParse(Field(4,"Xid="),NumberStyles.None,CultureInfo.InvariantCulture,out int xid))
            throw Invalid();
        string key=Field(6,"History=");
        NativeDiskLayout? disk=null;
        if(whole)
        {
            if(!int.TryParse(Field(7,"Sector="),NumberStyles.None,CultureInfo.InvariantCulture,out int sector) ||
                !Guid.TryParseExact(Field(8,"Disk="),"D",out var diskId) ||
                !Guid.TryParseExact(Field(9,"Partition="),"D",out var partitionId) ||
                bytes<=2L*NativeDiskLayout.Padding)throw Invalid();
            disk=new(sector,bytes-2L*NativeDiskLayout.Padding,diskId,partitionId);
        }
        var receipt=new NativeVolumeReceipt(bytes,container,volume,xid,Field(5,"SHA256="),key=="-"?null:key,
            disk,whole?Field(10,"PartitionSHA256="):null);
        // One canonical encoding including field order, check, CRLF and EOF.
        if(!data.SequenceEqual(receipt.Encode()))throw Invalid();
        return receipt;
    }

    public void SaveNew(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.SaveReceipt(path,this,cancel);
    public static NativeVolumeReceipt Load(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.LoadReceipt(path,cancel);
}
