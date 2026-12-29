using Apfs.Core;
using System.Buffers;
namespace Apfs.Export;

public sealed partial class LocalReview
{
    static string Warning(LocalStatus change)=>change switch
    {
        LocalStatus.Changed=>"本地名称、身份、大小或修改记录与预检不符。请重新预检。",
        LocalStatus.LocalUnstable=>"两次读取本地文件的 SHA-256 不同，已停止核对。",
        LocalStatus.SourceUnstable=>"两次读取 APFS 正文的 SHA-256 不同，已停止核对。",
        _=>"核对未完成。"
    };

    public LocalReview Verify(bool repeat=false,bool acknowledge=false,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        if(State!=ReviewState.Preview)throw new InvalidOperationException("请重新预检本次副本范围。");
        if(!ReferenceEquals(Catalog.Access.State,policy))throw new InvalidOperationException("卷读取限制已变化，请重新预检。");
        if(Limited && !acknowledge)throw new InvalidOperationException("请先确认历史或受限目录的风险。");
        var rows=Rows.ToArray();
        var buffer=ArrayPool<byte>.Shared.Rent(1<<20);
        int position=-1,done=0,pass=0,passes=repeat?4:2;
        long completed=0,last=-2000;
        bool readingSource=false;
        LocalReview Finish(ReviewState state,string? reason=null)=>
            new(Catalog,Source,LocalPath,rootIdentity,sourceDisk,rows,Eligible,EligibleBytes,state,repeat,reason);
        void SourceValid(bool force=false)
        {
            bool resume=readingSource;readingSource=true;
            if(!ReferenceEquals(Catalog.Access.State,policy))throw new IOException("卷读取限制已变化，已停止核对。");
            Catalog.Verify(force,cancel);
            readingSource=resume;
        }
        try
        {
            cancel.ThrowIfCancellationRequested();
            readingSource=true;SourceValid(true);readingSource=false;
            using var local=OutputDirectory.ForLocal(LocalFolder,sourceDisk,cancel);
            if(local.LocalRoot!=rootIdentity)
                return Finish(ReviewState.Stopped,"所选本地文件夹已变化，未读取文件正文。请重新预检。");
            var parents=new Dictionary<Entry,int>();
            for(int i=0;i<rows.Length;i++)
            {
                position=-1;
                cancel.ThrowIfCancellationRequested();
                var row=rows[i];
                if(row.Status is not (LocalStatus.Folder or LocalStatus.Pending))continue;
                position=i;readingSource=false;
                try
                {
                    if(row.Source.IsFolder)parents.Add(row.Source,i);
                    var parent=row.Source.Parent;
                    bool nested=Source.IsFolder && parent!=Source;
                    int parentIndex=-1;
                    if(nested && (parent==null || !parents.TryGetValue(parent,out parentIndex) ||
                        rows[parentIndex].Status!=LocalStatus.Folder))
                    {
                        rows[i]=row with {Status=LocalStatus.Changed,Reason="本地上级目录已变化或不可核对。"};
                        continue;
                    }
                    local.LocalFolder(Path.GetDirectoryName(row.Relative)??"");
                    if(nested && local.FolderStamp.Key!=rows[parentIndex].Stamp!.Value.Key)
                    {
                        rows[parentIndex]=rows[parentIndex] with {Status=LocalStatus.Changed,Reason=Warning(LocalStatus.Changed)};
                        rows[i]=row with {Status=LocalStatus.Changed,Reason="本地上级目录与预检不符。"};
                        continue;
                    }
                    if(row.Status==LocalStatus.Folder)
                    {
                        local.LocalFolder(row.Relative);
                        if(local.FolderStamp.Key!=row.Stamp!.Value.Key)
                            rows[i]=row with {Status=LocalStatus.Changed,Reason=Warning(LocalStatus.Changed)};
                        continue;
                    }
                    string leaf=Path.GetFileName(row.Relative);
                    using var proof=local.CheckLocal(leaf,out var current);
                    if(proof==null || current!=row.Stamp)
                    {
                        rows[i]=row with {Status=LocalStatus.Changed,Reason=Warning(LocalStatus.Changed)};
                        continue;
                    }
                    // Keep one data handle open without sharing writes or deletion across both sides.
                    using var held=local.ReadFile(leaf);
                    string Local()
                    {
                        readingSource=false;
                        using var fresh=pass>0?local.ReadFile(leaf):null;
                        var f=fresh??held;
                        if(OutputDirectory.CheckStream(f)!=current)throw new IOException(Warning(LocalStatus.Changed));
                        string hash=VerifiedCopy.Transfer(row.Source.Length,(_,_)=>throw new InvalidOperationException(),
                            f,null,buffer,Report,cancel);
                        if(OutputDirectory.CheckStream(f)!=current)throw new IOException(Warning(LocalStatus.Changed));
                        return hash;
                    }
                    string Original()
                    {
                        readingSource=true;
                        SourceValid();
                        return VerifiedCopy.HashSource(Catalog,new(row.Source),buffer,Report,cancel);
                    }
                    void Report(long bytes)
                    {
                        long now=Environment.TickCount64;
                        if(now-last<120)return;
                        last=now;
                        if(!readingSource)SourceValid();
                        double walked=completed+((double)row.Source.Length*pass+bytes)/passes;
                        string side=readingSource?"APFS":"本地";
                        var note=$"{(pass>=2?"复读":"核对")}{side}  ·  {done+1:N0} / {Eligible:N0}\n{row.Source.Path}";
                        progress?.Report(ScanProgress.Fraction(note,EligibleBytes>0?walked/EligibleBytes:(double)done/Eligible));
                    }
                    pass=0;Report(0);cancel.ThrowIfCancellationRequested();
                    string first=Local();
                    rows[i]=row=row with {LocalHash=first};
                    cancel.ThrowIfCancellationRequested();pass++;
                    string source=Original();
                    rows[i]=row=row with {SourceHash=source};
                    if(repeat)
                    {
                        cancel.ThrowIfCancellationRequested();pass++;
                        string second=Local();
                        rows[i]=row=row with {LocalRepeat=second};
                        if(first!=second)return Unstable(LocalStatus.LocalUnstable);
                        cancel.ThrowIfCancellationRequested();pass++;
                        string source2=Original();
                        rows[i]=row=row with {SourceRepeat=source2};
                        if(!Catalog.ConfirmReads(source,source2))return Unstable(LocalStatus.SourceUnstable);
                    }
                    readingSource=false;
                    if(OutputDirectory.CheckProof(proof)!=current || OutputDirectory.CheckStream(held)!=current)
                        rows[i]=row with {Status=LocalStatus.Changed,Reason=Warning(LocalStatus.Changed)};
                    else rows[i]=row with {Status=first==source?LocalStatus.Match:LocalStatus.Mismatch};

                    LocalReview Unstable(LocalStatus code)
                    {
                        string reason=Warning(code);
                        rows[i]=row with {Status=code,Reason=reason};
                        return Finish(ReviewState.Stopped,reason);
                    }
                }
                catch(Exception ex) when(!readingSource && LocalFailure(ex))
                {
                    var status=IsMissing(ex)?LocalStatus.Changed:LocalStatus.LocalError;
                    rows[i]=row with {Status=status,Reason=ex.Message};
                }
                catch(Exception ex) when(readingSource && !Catalog.Faulted && ex is InvalidDataException or NotSupportedException)
                {
                    rows[i]=row with {Status=LocalStatus.SourceError,Reason=ex.Message};
                }
                finally
                {
                    if(!row.Source.IsFolder){completed+=row.Source.Length;done++;}
                }
            }
            position=-1;readingSource=true;
            cancel.ThrowIfCancellationRequested();
            SourceValid(true);
            return Finish(ReviewState.Finished);
        }
        catch(OperationCanceledException)when(!Catalog.Faulted)
        {
            return Finish(ReviewState.Cancelled,"已取消。未完成的文件没有计为一致。");
        }
        catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ObjectDisposedException or OperationCanceledException)
        {
            string message=Catalog.Failure??ex.Message;
            if(position>=0)
                rows[position]=rows[position] with {Status=readingSource?LocalStatus.SourceError:LocalStatus.LocalError,Reason=message};
            return Finish(ReviewState.Stopped,message);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }
}
