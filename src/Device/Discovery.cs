using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
namespace Apfs.Device;

public sealed record Target(int DiskNumber,int PartitionNumber,string Model,string Bus,int Sector,long DiskSize,
    long Offset,long Size,Guid DiskId,Guid PartitionId)
{
    // Tied to this process. Never serialize a device serial or pass it to the elevated child.
    internal string? HardwareToken {get;init;}
    public bool HasHardwareToken=>HardwareToken!=null;
    // Display-only snapshot of MSFT_Partition.DriveLetter. It is neither
    // identity evidence nor a path, and never enters the helper request.
    public char? WindowsDriveLetter
    {
        get;
        init=>field=value is >= 'A' and <= 'Z'?value:null;
    }
    public override string ToString()=>$"磁盘 {DiskNumber} · 分区 {PartitionNumber} · {Model}";
    public bool Matches(Target other)=>DiskNumber==other.DiskNumber && PartitionNumber==other.PartitionNumber &&
        DiskId==other.DiskId && PartitionId==other.PartitionId && Sector==other.Sector && Offset==other.Offset &&
        DiskSize==other.DiskSize && Size==other.Size && Model==other.Model && Bus==other.Bus &&
        HardwareToken==other.HardwareToken;
    public bool Ambiguous(IEnumerable<Target> present)
    {
        int same=0;
        foreach(var t in present)
        {
            if(DiskId==t.DiskId && DiskNumber!=t.DiskNumber)return true;
            if(PartitionId==t.PartitionId && ++same>1)return true;
        }
        return false;
    }
    public void Validate()
    {
        if(DiskNumber is <0 or >65535 || PartitionNumber is <1 or >16384 || Sector is not (512 or 4096) ||
            DiskId==Guid.Empty || PartitionId==Guid.Empty || DiskSize%Sector!=0 || Offset%Sector!=0 ||
            Size%Sector!=0 || Size<4096 || Offset<2*Sector || DiskSize<=Size || Offset>DiskSize-Size-Sector)
            throw new InvalidDataException("设备的 GPT 标识、容量或对齐无效。");
    }
}

public static class Discovery
{
    static readonly byte[] processKey=RandomNumberGenerator.GetBytes(32);
    internal static string? Token(string unique,string serial)=>Token(processKey,unique,serial);
    static string? Token(byte[] key,string unique,string serial)
    {
        unique=unique.Trim();serial=serial.Trim();
        if(unique.Length==0 && serial.Length==0)return null;
        var bytes=Encoding.UTF8.GetBytes(FormattableString.Invariant($"{unique.Length}:{unique}{serial}"));
        try{return Convert.ToHexString(HMACSHA256.HashData(key,bytes));}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    internal static string DisplayModel(string name)
    {
        var display=string.Concat(name.EnumerateRunes().Select(r=>
            Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator?" ":r.ToString())).Trim();
        return display.Length>0?display:"本地磁盘";
    }
    // Windows storage inventory only. No drive-letter probing, mounting or raw disk access here.
    public static IReadOnlyList<Target> Scan(CancellationToken cancel=default)=>Inspect(cancel).Targets;

    public static DiscoveryReport Inspect(CancellationToken cancel=default)=>Inspect(cancel,null);

    static DiscoveryReport Inspect(CancellationToken cancel,Action<int,string,string>? witness)
    {
        cancel.ThrowIfCancellationRequested();
        using var scope=new ComScope();
        dynamic locator=scope.Keep(Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!);
        object service=scope.Keep(locator.ConnectServer(".",@"root\Microsoft\Windows\Storage"));
        return Inventory(Rows(service,"MSFT_Disk",cancel),Rows(service,"MSFT_Partition",cancel),cancel,witness);
    }

    static DiscoverySkipReason? DiskExclusion(Row row,out Guid id)
    {
        id=default;
        long style=row.Number("PartitionStyle");
        if(style!=2)return style==1?DiscoverySkipReason.DiskNotGpt:DiscoverySkipReason.DiskStateUnknown;
        const DiscoverySkipReason unknown=DiscoverySkipReason.DiskStateUnknown;
        return row.Check("IsSystem",DiscoverySkipReason.DiskSystem,unknown) ??
            row.Check("IsBoot",DiscoverySkipReason.DiskBoot,unknown) ??
            row.Check("IsClustered",DiscoverySkipReason.DiskClustered,unknown) ??
            row.Check("IsOffline",DiscoverySkipReason.DiskOffline,unknown) ??
            (Guid.TryParse(row.Text("Guid"),out id)?null:DiscoverySkipReason.DiskIdMissing);
    }

    static DiscoverySkipReason? PartitionExclusion(Row row,out Guid id)
    {
        id=default;
        const DiscoverySkipReason unknown=DiscoverySkipReason.PartitionStateUnknown;
        return row.Check("IsSystem",DiscoverySkipReason.PartitionSystem,unknown) ??
            row.Check("IsBoot",DiscoverySkipReason.PartitionBoot,unknown) ??
            (Guid.TryParse(row.Text("Guid"),out id)?null:DiscoverySkipReason.PartitionIdMissing);
    }

    internal static DiscoveryReport Inventory(IEnumerable<Row> diskRows,IEnumerable<Row> partitionRows,
        CancellationToken cancel=default,Action<int,string,string>? witness=null)
    {
        cancel.ThrowIfCancellationRequested();
        var disks=new Dictionary<int,Disk>();
        var excluded=new Dictionary<int,DiscoverySkipReason>();
        var results=new List<Target>();
        var skipped=new List<SkippedPartition>();
        foreach(var row in diskRows)
        {
            cancel.ThrowIfCancellationRequested();
            var reason=DiskExclusion(row,out var id);
            long raw=row.Number("Number");
            if(reason!=null && raw is <0 or >int.MaxValue)continue;
            int number=checked((int)raw);
            if(disks.ContainsKey(number) || excluded.ContainsKey(number))
                throw new IOException("Windows 返回了重复磁盘编号。请稍后重新检测。");
            if(reason.HasValue){excluded.Add(number,reason.Value);continue;}
            uint bus=checked((uint)row.Number("BusType"));
            var model=DisplayModel(row.Text("FriendlyName"));
            string unique=row.Text("UniqueId"),serial=row.Text("SerialNumber");
            witness?.Invoke(number,unique,serial);
            disks.Add(number,new Disk(id,model,
                bus switch{7=>"USB",11=>"SATA",17=>"NVMe",12=>"SD",14=>"虚拟磁盘",15=>"镜像磁盘",_=>"本地磁盘"},
                checked((int)row.Number("LogicalSectorSize")),row.Number("Size"),Token(unique,serial)));
        }
        cancel.ThrowIfCancellationRequested();
        foreach(var row in partitionRows)
        {
            cancel.ThrowIfCancellationRequested();
            if(!Guid.TryParse(row.Text("GptType"),out Guid type) || type!=Partition.ApfsType)continue;
            long rawDisk=row.Number("DiskNumber"),rawPart=row.Number("PartitionNumber");
            void Skip(DiscoverySkipReason reason)=>skipped.Add(new(
                rawDisk is >=0 and <=int.MaxValue?(int)rawDisk:null,
                rawPart is >0 and <=int.MaxValue?(int)rawPart:null,reason));
            if(PartitionExclusion(row,out var part) is {} reason)
            {
                Skip(reason);
                continue;
            }
            int number=checked((int)rawDisk);
            if(!disks.TryGetValue(number,out var disk))
            {
                Skip(number<0?DiscoverySkipReason.DiskNumberMissing:
                    excluded.GetValueOrDefault(number,DiscoverySkipReason.DiskNotFound));
                continue;
            }
            // A malformed eligible candidate still aborts the entire inventory.
            var target=new Target(number,checked((int)rawPart),disk.Model,disk.Bus,disk.Sector,
                disk.Size,row.Number("Offset"),row.Number("Size"),disk.Id,part)
                {HardwareToken=disk.Token,WindowsDriveLetter=row.Letter()};
            target.Validate();
            results.Add(target);
        }
        var report=new DiscoveryReport(results,skipped);
        cancel.ThrowIfCancellationRequested();
        return report;
    }
    // Two trusted unelevated processes take independent snapshots. Keep the
    // process-local token intact. Only the per-attempt witness crosses the pipe.
    internal static (Target Selected,string Proof) Handoff(Target expected,byte[] key,bool fromWire,
        CancellationToken cancel,Func<Action<int,string,string>,DiscoveryReport>? inventory=null)
    {
        expected.Validate();
        if(key.Length!=32)throw new ArgumentException("挂载身份核对请求无效。");
        string? proof=null;
        void Collect(int disk,string unique,string serial)
        {
            if(disk==expected.DiskNumber)proof=Token(key,unique,serial);
        }
        var list=(inventory==null?Inspect(cancel,Collect):inventory(Collect)).Targets;
        cancel.ThrowIfCancellationRequested();
        var selected=list.SingleOrDefault(t=>t.PartitionId==expected.PartitionId)
            ??throw new IOException("所选分区已不在可用列表中。请重新检测。");
        ValidateSelection(selected,list);
        if(!expected.Matches(fromWire?selected with {HardwareToken=null}:selected))
            throw new IOException("分区或硬件信息已变化。请核对后重新检测。");
        if(proof==null || !selected.HasHardwareToken)
            throw new IOException("设备没有可核对的硬件标识。请改用随窗口关闭的只读盘符。");
        return (selected,proof);
    }

    internal static void Recheck(Target target,CancellationToken cancel)
    {
        target.Validate();
        var detected=Scan(cancel);
        cancel.ThrowIfCancellationRequested();
        ValidateSelection(target,detected);
    }
    internal static void ValidateSelection(Target target,IReadOnlyList<Target> detected)
    {
        if(target.Ambiguous(detected))
            throw new IOException("多个来源使用同一 GPT 标识。请仅保留目标盘后重新检测。");
        if(detected.Count(target.Matches)!=1)
            throw new IOException("设备或分区身份已变化。请重新检测并选择目标盘。");
    }
    sealed record Disk(Guid Id,string Model,string Bus,int Sector,long Size,string? Token);
    sealed class ComScope:IDisposable
    {
        readonly Stack<object> allocated=[];
        public dynamic Keep(object value)
        {
            allocated.Push(value);
            return value;
        }
        public void Dispose()
        {
            while(allocated.TryPop(out var item))
                if(Marshal.IsComObject(item))Marshal.ReleaseComObject(item);
        }
    }
    internal sealed class Row(Func<string,object?> property)
    {
        public string Text(string name)=>Convert.ToString(property(name),CultureInfo.InvariantCulture)??"";
        public long Number(string name)=>long.TryParse(Text(name),NumberStyles.Integer,CultureInfo.InvariantCulture,out var n)?n:-1;
        public char? Letter()
        {
            // CIM Char16 may arrive as a signed Int16 through Automation.
            // Never parse a provider-supplied path or an arbitrary number.
            int code=property("DriveLetter") switch
            {
                short n=>n,ushort n=>n,char c=>c,string {Length:1} text=>text[0],_=>-1
            };
            return code is >= 'A' and <= 'Z'?(char)code:code is >= 'a' and <= 'z'?(char)(code-'a'+'A'):null;
        }
        public DiscoverySkipReason? Check(string name,DiscoverySkipReason blocked,DiscoverySkipReason unknown)=>
            property(name) switch{false=>null,true=>blocked,_=>unknown};
    }
    static IEnumerable<Row> Rows(object svc,string table,CancellationToken cancel)
    {
        dynamic service=svc;
        using var scope=new ComScope();
        dynamic records=scope.Keep(service.ExecQuery("SELECT * FROM "+table));
        int count=records.Count;
        if(count is <0 or >65536)throw new IOException("Windows 存储清单异常。");
        for(int i=0;i<count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            using var local=new ComScope();
            dynamic instance=local.Keep(records.ItemIndex(i));
            dynamic props=local.Keep(instance.Properties_);
            yield return new Row(name=>
            {
                using var property=new ComScope();
                dynamic p=property.Keep(props.Item(name));
                return p.Value;
            });
        }
    }
}
