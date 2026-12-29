using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apfs.Mount;

namespace Apfs.Reader;

/// <summary>该盘符的管理通道无法核实。不能据此认定盘符空闲或执行卸载。</summary>
public sealed record DriveIssue(char Letter,string Reason)
{
    /// <summary>后台正在保存检查点，尚未提供可核实的盘符状态。</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Saving {get;init;}
}

/// <summary>当前会话中通过身份核验的后台盘符和单独列出的查询问题，均按盘符升序排列。</summary>
public sealed class DriveInventory : IReadOnlyList<DriveStatus>
{
    readonly DriveStatus[] drives;
    public IReadOnlyList<DriveIssue> Issues {get;}

    internal DriveInventory((DriveStatus? Status,DriveIssue? Issue)[] results)
    {
        drives=results.Select(x=>x.Status).OfType<DriveStatus>().ToArray();
        Issues=Array.AsReadOnly(results.Select(x=>x.Issue).OfType<DriveIssue>().ToArray());
    }

    public int Count=>drives.Length;
    public DriveStatus this[int index]=>drives[index];
    public IEnumerator<DriveStatus> GetEnumerator()=>((IEnumerable<DriveStatus>)drives).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
}

public static partial class DriveController
{
    /// <summary>
    /// 并行查询本程序的后台盘符。请同时检查 Issues，未列出的盘符也须另行核实是否可用。
    /// </summary>
    public static Task<DriveInventory> InspectDrivesAsync(CancellationToken cancel=default)=>
        InspectDrivesCoreAsync(QueryAsync,cancel);

    internal static async Task<DriveInventory> InspectDrivesCoreAsync(
        Func<char,CancellationToken,Task<DriveStatus?>> query,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        var probes=Enumerable.Range('D','Z'-'D'+1).Select(i=>Probe((char)i));
        var results=await Task.WhenAll(probes).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return new DriveInventory(results);

        async Task<(DriveStatus? Status,DriveIssue? Issue)> Probe(char letter)
        {
            cancel.ThrowIfCancellationRequested();
            DriveStatus? status;
            try
            {
                // QueryAsync authenticates the peer and maps its own deadline to IOException.
                status=await query(letter,cancel).ConfigureAwait(false);
            }
            catch(Exception error) when(error is IOException or TimeoutException or InvalidDataException or JsonException)
            {
                // Do not display untrusted pipe content or absorb caller cancellation and setup errors.
                cancel.ThrowIfCancellationRequested();
                if(error is WorkspacePublishingException)
                    return (null,new DriveIssue(letter,error.Message){Saving=true});
                string reason=error switch
                {
                    TimeoutException=>"后台响应超时，无法核实盘符状态。请稍后刷新。",
                    InvalidDataException or JsonException=>"后台回复无效，无法核实盘符状态。请稍后刷新。",
                    _=>"后台通信失败或响应超时，无法核实盘符状态。请稍后刷新。"
                };
                return (null,new DriveIssue(letter,reason));
            }
            if(status==null)return default;
            if(status.Letter!=letter || status.HostPid<=0 || status.SessionId==Guid.Empty ||
                !ValidReceipt(status,false) || !NativeVolumes.Valid(status,false))
                return (null,new DriveIssue(letter,"无法核实后台盘符身份。请稍后刷新。"));
            return (status,null);
        }
    }
}
