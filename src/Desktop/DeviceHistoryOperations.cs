using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

// A device history window may only use these two single-use services.
// It cannot attach a drive, change the source, or issue a detach receipt.
internal sealed record DeviceHistoryOperations(
    Func<DeviceHistoryRequest,long?,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceVersion>> Preview,
    Func<DeviceHistoryRequest,string,WorkspaceVersion,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceVersion>> Save)
{
    internal static bool Matches(DeviceHistoryRequest request,long? step,WorkspaceVersion v)
    {
        static bool Digest(string? hash)=>hash is {Length:64} && hash.All(char.IsAsciiHexDigit) &&
            !hash.All(c=>c=='0') && hash==hash.ToUpperInvariant();
        if(!Digest(v.SourceId) || v.SourceSha256!=request.Receipt.WorkspaceSha256 ||
            !Digest(v.TargetSha256) || v.TargetSha256==v.SourceSha256 || v.TargetSha256==request.Receipt.IndexSha256 ||
            v.Generation<=0 || v.CurrentGeneration<=v.Generation || v.Generation!=(step??v.CurrentGeneration-1) ||
            v.TargetBytes<12288 || v.TargetBytes>=v.SourceBytes || v.TargetBytes%4096!=0 || v.SourceBytes%4096!=0 ||
            v.Generation>(v.TargetBytes-4096)/8192 || v.CurrentGeneration-v.Generation>(v.SourceBytes-v.TargetBytes)/8192 ||
            v.Blocks<0 || v.PayloadBytes<v.Blocks || v.PayloadBytes>65536L*v.Blocks ||
            v.Changes is not {Count:>=0} names)return false;
        int n=0;
        foreach(var entry in new[]{names.First,names.Second,names.Third})
        {
            if(n++>=names.Count)
            {
                if(entry!=null)return false;
            }
            else if(entry==null || string.IsNullOrEmpty(entry.Path) || entry.Bytes is <0)return false;
        }
        return true;
    }
}
