using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

// Generation 是原件世代。PackedBytes 包含文件头、当前块、完整清单与封签。
// 单独校验不会生成目标，两个 Target 字段均为空。另存副本仍须配合原镜像使用。
public sealed record WorkspaceMaintenanceResult(string SourceId,long Generation,long SourceBytes,
    int Blocks,long PayloadBytes,long PackedBytes,long? TargetBytes,long? TargetGeneration)
{
    // A measurement made during this inspection, not evidence against
    // rollback to an older but internally complete log.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSha256 {get;init;}

    /// <summary>Full digest of a separately verified and published compact copy.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetSha256 {get;init;}
}

public sealed partial class Session
{
    bool maintainingWorkspace;
    sealed class MaintenanceProgress(Action<ScanProgress> report):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>report(value);
    }

    public WorkspaceMaintenanceResult ValidateWorkspace(string path,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)=>MaintainWorkspace(path,null,cancel,progress);

    public WorkspaceMaintenanceResult ValidateWorkspaceWithDigest(string path,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)=>MaintainWorkspace(path,null,cancel,progress,true);

    public WorkspaceMaintenanceResult RepackWorkspace(string path,string destination,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return MaintainWorkspace(path,destination,cancel,progress);
    }

    public WorkspaceMaintenanceResult RepackVerifiedWorkspace(string path,string destination,string expectedSha256,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return MaintainWorkspace(path,destination,cancel,progress,expected:ImageWorkspaceOpen.NormalizeDigest(expectedSha256));
    }

    // 仅根据新建的独占句柄查询目标卷配额。首写之前、复制过程中和完成前均检查。
    internal static void CheckWorkspaceRoom(long available,long remaining)
    {
        const long reserve=128L<<20;
        if(remaining<0 || available<reserve || available-reserve<remaining)
            throw new IOException("压实目标卷空间不足或写入量异常，完成后需至少保留 128 MiB。");
    }

    WorkspaceMaintenanceResult MaintainWorkspace(string path,string? destination,CancellationToken cancel,
        IProgress<ScanProgress>? progress,bool measureDigest=false,string? expected=null)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            if(source is not ImageSource)
                throw new NotSupportedException("工作区维护仅适用于单个平面镜像文件，不支持设备或其他镜像格式。");
            EnsureCanChange();
            if(maintainingWorkspace)throw new InvalidOperationException("当前会话正在校验或压实工作区。");
            if(Active is not {} view || Catalog is not {} tree)
                throw new InvalidOperationException("请先选择镜像分区并读取当前卷目录。");
            if(tree.Historical || view.Selection.Historical || tree.Snapshot!=null)
                throw new InvalidOperationException("工作区维护不能使用历史检查点或快照。");
            WorkspaceFileGuard.CheckPath(path);
            if(destination!=null)
            {
                WorkspaceFileGuard.CheckPath(destination);
                if(string.Equals(path,destination,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("压实目标与原工作区同名，请另选一个新文件名。");
            }

            const string warning="请保留原件。任何 .partial 文件均未通过完整验证，不能作为副本使用。";
            bool attempted=false;
            maintainingWorkspace=true;
            try
            {
                ulong before=revision;
                var review=CheckSpace(cancel,progress);
                var state=tree.Access.State;
                void Current()
                {
                    cancel.ThrowIfCancellationRequested();
                    EnsureCanChange();
                    if(revision!=before || !ReferenceEquals(Active,view) || !ReferenceEquals(Catalog,tree) ||
                        !ReferenceEquals(state,tree.Access.State) || !ReferenceEquals(review,tree.SpaceReview))
                        throw new InvalidOperationException("核对期间镜像目录或分配记录已改变，请重新选择卷。");
                }
                var relay=new MaintenanceProgress(p=>{Current();progress?.Report(p);Current();});
                Current();
                string identity=WorkspaceIdentity(cancel,relay);
                Current();
                using var pin=WorkspaceFileGuard.Examine(path);
                using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
                pin.VerifyLocalHistory();
                if(expected!=null)
                {
                    relay.Report(new("核对上次保存的工作区版本",0,log.FileBytes));
                    ImageWorkspaceOpen.Observe(log,expected,cancel);
                    relay.Report(new("核对上次保存的工作区版本",log.FileBytes,log.FileBytes));
                }
                var result=InspectWorkspace(tree,log,identity,cancel,relay);
                void ConfirmSource()
                {
                    Current();
                    if(WorkspaceIdentity(cancel,relay)!=identity)
                        throw new IOException("工作区维护期间原镜像内容或目录映射发生变化。");
                    log.VerifyCommitted(cancel,expected);
                    pin.VerifyLocalHistory();
                    Current();
                }
                if(destination==null)
                {
                    if(measureDigest)
                    {
                        var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,null,cancel,relay);
                        if(receipt.Generation!=result.Generation || receipt.Bytes!=result.SourceBytes)
                            throw new InvalidDataException("工作区在核对期间发生变化，未出具摘要。");
                        result=result with{WorkspaceSha256=receipt.Sha256};
                    }
                    ConfirmSource();
                    return result;
                }
                if(result.Generation==0)
                    throw new InvalidDataException("工作区尚无已提交的改动，无需压实。");

                Current();
                attempted=true;
                return WorkspaceFileGuard.PublishCompact(destination,result,tree,log,ConfirmSource,cancel,relay);
            }
            catch(OperationCanceledException error) when(attempted)
            {
                throw new OperationCanceledException("已取消工作区压实。"+warning,error,cancel);
            }
            catch(Exception error) when(attempted)
            {
                throw new IOException($"工作区压实未完成。{error.Message} {warning}",error);
            }
            finally{maintainingWorkspace=false;}
        }
    }

    // 固定宽度的位置字段在压实后仍为 8 字节。每页可容纳 4072 字节，块首另有 36 字节。
    static WorkspaceMaintenanceResult InspectWorkspace(Catalog tree,WorkspaceLog log,string id,
        CancellationToken cancel,IProgress<ScanProgress> progress)
    {
        const string step="校验当前工作区数据块";
        static long Storage(int bytes)=>((bytes+4071)/4072)*4096L;
        if(log.RecoveredTailBytes!=0)
            throw new InvalidDataException($"工作区有 {log.RecoveredTailBytes} 字节未提交尾部，不能确认完整性。请保留原件。");
        if(log.Generation==0)
        {
            if(log.FileBytes!=4096 || log.Metadata!=null)throw new InvalidDataException("工作区初始化记录异常。");
            return new(id,0,4096,0,0,4096,null,null);
        }
        int size=log.Metadata?.Length??throw new InvalidDataException("工作区缺少已提交的清单。");
        var manifest=WorkspaceTree.RepackSnapshot(tree,log,cancel);
        int total=manifest.Contents.Sum(c=>c.Data?.BlockCount??0),done=0;
        long packed=8192+Storage(size),payload=0;
        progress.Report(new(step,0,total));
        var buffer=new byte[65536];
        try
        {
            foreach(var item in manifest.Contents)
            {
                cancel.ThrowIfCancellationRequested();
                if(item.Data is not {BlockCount:>0} data)continue;
                foreach(var block in data.Blocks.Values)
                {
                    cancel.ThrowIfCancellationRequested();
                    log.Read(block,buffer.AsSpan(0,block.Length));
                    payload+=block.Length;
                    packed+=Storage(block.Length+36);
                    done++;
                    if(done==1 || done==total || done%128==0)progress.Report(new(step,done,total));
                }
            }
            if(done!=total || log.Faulted)throw new InvalidDataException("工作区数据块校验未完成。");
            return new(id,log.Generation,log.FileBytes,done,payload,packed,null,null);
        }
        finally{Array.Clear(buffer);}
    }
}
