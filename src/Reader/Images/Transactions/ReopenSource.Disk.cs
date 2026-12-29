using Apfs.Core;

namespace Apfs.Reader.Transactions;

// The caller pins the complete .img (ReopenReceipt.Sha256). The extra digest
// covers the APFS partition alone. No addresses are accepted from the caller.
internal sealed record ReopenDisk(NativeDiskLayout Layout,string PartitionSha256)
{
    internal bool Matches(ReopenReceipt expected)=>
        Layout is {Valid:true} layout && layout.PartitionBytes==expected.Bytes &&
        PartitionSha256 is {Length:64} && PartitionSha256.All(char.IsAsciiHexDigit) &&
        PartitionSha256==PartitionSha256.ToUpperInvariant() && PartitionSha256.Any(c=>c!='0') &&
        expected.Sha256 is {Length:64} && expected.Sha256.All(char.IsAsciiHexDigit) &&
        expected.Sha256==expected.Sha256.ToUpperInvariant() && expected.Sha256.Any(c=>c!='0') &&
        PartitionSha256!=expected.Sha256 &&
        new HashSet<Guid>{Guid.Empty,layout.DiskId,layout.PartitionId,expected.ContainerId,expected.VolumeId}.Count==5;
}

internal sealed partial class ReopenSource
{
    // This independently selected path is always a plain file. The same
    // handle remains open for the whole-source check, the bounded volume
    // parser and the final recheck after the last imported byte.
    internal static NativeResumePlan InspectDisk(string path,string expected,CancellationToken cancel)
    {
        WorkspaceFileGuard.CheckDiskPath(path);
        Need(OperatingSystem.IsWindows() && new DriveInfo(path[..3]).DriveType==DriveType.Fixed,
            "not a local fixed drive");
        var host=new ImageSource(path,cancel);
        ReopenSource checkedSource;
        try
        {
            long bytes=host.Length-2L*NativeDiskLayout.Padding;
            if(!NativeDiskLayout.Supported(bytes))
                throw new InvalidDataException("请选择本程序保存的整盘镜像。");
            CheckFile(host,expected,cancel);
            if(DiskLayout.Read(host) is not [{Start:NativeDiskLayout.Padding,SectorSize:512 or 4096} part] ||
                part.Length!=bytes)
                throw new InvalidDataException("磁盘布局与本程序创建的单分区镜像不符。");
            Span<byte> id=stackalloc byte[16];
            host.Read(part.SectorSize+56,id);
            var layout=new NativeDiskLayout(part.SectorSize,bytes,new Guid(id),part.Id);
            new GptEnvelope(layout).Verify(host);
            using var data=new Slice(host,layout.PartitionStart,bytes);
            var disk=new ReopenDisk(layout,PartitionDigest(data,cancel));
            var pin=ReadVolume(data,expected,cancel) with{Disk=disk};
            Need(disk.Matches(pin),"ambiguous GPT and APFS identities");
            checkedSource=new(host,pin,cancel);
        }
        catch{host.Dispose();throw;}
        using(checkedSource)return checkedSource.Plan(path);
    }

    static string PartitionDigest(ISource data,CancellationToken cancel)
    {
        using var scan=new ImageScanner(cancel,null);
        return scan.Stored(data,null).ToUpperInvariant();
    }

    static void CheckFile(ImageSource input,string expected,CancellationToken cancel)
    {
        var observed=ImageVerification.Run(input,cancel,null);
        if(observed.StoredBytes!=input.Length || !input.SameFile ||
            !observed.StoredSha256.Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("上次卸载记录与镜像内容不符。请保留原件并核对版本。");
    }

    void CheckDisk(ReopenDisk disk,CancellationToken cancel)
    {
        Need(disk.Matches(proof) && file.Length==disk.Layout.DiskBytes && file.SameFile,
            "disk size or identity changed");
        CheckFile(file,proof.Sha256,cancel);
        new GptEnvelope(disk.Layout).Verify(file);
        Need(PartitionDigest(volumeData,cancel)==disk.PartitionSha256 && file.SameFile,
            "disk partition contents changed");
    }
}
