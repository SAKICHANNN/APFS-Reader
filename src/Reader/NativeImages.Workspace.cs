using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader;

public static partial class NativeImages
{
    // Save and read-only preview use the same input locks and the same
    // fully checked, fitted image. Only Save creates a destination.
    internal sealed class PreparedWorkspace(WorkspaceFileGuard pin,Session session,WorkspaceLog log,
        FreshImage image,string label,string sourceHash,WorkspaceReceipt receipt,WorkspaceLog? earlier):IDisposable
    {
        internal FreshImage Image {get;}=image;
        internal string Label {get;}=label;
        internal long? EarlierGeneration=>earlier?.Generation;
        internal string SourceHash {get;}=sourceHash;
        internal WorkspaceReceipt Receipt {get;}=receipt;
        bool disposed;

        internal void Verify(CancellationToken cancel,IProgress<ScanProgress>? progress)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            Report(progress,cancel,"再次核对输入镜像及工作区");
            pin.VerifyLocalHistory();
            Image.VerifyWorkspace(cancel);
            if(WorkspaceReceipt.Capture(log,pin.Stream,Receipt.SourceId,Receipt.Sha256,cancel,progress)!=Receipt)
                throw new IOException("另存期间工作区已变化，未发布新镜像。");
            pin.VerifyLocalHistory();
        }

        public void Dispose()
        {
            if(disposed)return;
            disposed=true;
            Release(pin,session,log,Image,earlier);
        }
    }

    static void Release(WorkspaceFileGuard? pin,Session? session,WorkspaceLog? log,FreshImage? image,WorkspaceLog? earlier)
    {
        try
        {
            try{image?.Dispose();}
            finally{earlier?.Dispose();}
        }
        finally
        {
            try{log?.Dispose();}
            finally
            {
                try{session?.Dispose();}
                finally{pin?.Dispose();}
            }
        }
    }

    internal static PreparedWorkspace PreparePreview(string workspace,string? expected,CancellationToken cancel,
        IProgress<ScanProgress>? progress,long? earlierGeneration=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(earlierGeneration!=null && (earlierGeneration<1 || expected==null))
            throw new ArgumentException("Choose an earlier step and the last saved local drive check.");
        var starter=LocalDrives.StarterPath(workspace);
        if(expected!=null)expected=ImageWorkspaceOpen.NormalizeDigest(expected);
        return PrepareWorkspace(starter,workspace,null,expected,null,cancel,progress,true,true,earlierGeneration);
    }

    static PreparedWorkspace PrepareWorkspace(string image,string workspace,int? sizeMiB,
        string? expectedWorkspace,DriveStatus? handoff,CancellationToken cancel,IProgress<ScanProgress>? progress,
        bool fit,bool localPair,long? earlierGeneration=null)
    {
        WorkspaceFileGuard? pin=null;
        Session? session=null;
        WorkspaceLog? log=null,earlier=null;
        FreshImage? output=null;
        try
        {
            // The caller cannot share a live tree here. A mounted workspace owns
            // the only handle, including while dirty mappings are still draining.
            Report(progress,cancel,"独占打开已卸载的工作区");
            pin=WorkspaceFileGuard.Examine(workspace);
            session=Session.Image(image,cancel);
            const string layout="只能另存由本程序创建并保持原样的单卷 APFS 镜像。";
            if(session.Layout.Count!=1)throw new NotSupportedException(layout);
            var view=session.Inspect(session.Layout.Single(),cancel:cancel,progress:progress);
            ulong xid=view.Container.Latest.Xid;
            if(view.Selection.Volumes.Count!=1 || view.Selection.Historical || xid is 0 or >int.MaxValue ||
                view.Selection.Checkpoint.Xid!=xid || view.Selection.Volumes.Single().Xid!=xid ||
                xid>1 && !NativeVolumes.SizesMiB.Any(mib=>(long)mib*MiB==view.Partition.Length) ||
                view.Partition.Start!=0 || view.Partition.Length%MiB!=0 ||
                !SizesMiB.Any(mib=>(long)mib*MiB==view.Partition.Length))throw new NotSupportedException(layout);
            if(xid>1 && expectedWorkspace==null)
                throw new InvalidDataException("已编辑的卷需要工作区 SHA-256。请核对原件及改动，使用本次工作区的卸载回执。");
            var catalog=session.Read(view.Selection.Volumes.Single(),cancel:cancel,progress:progress);
            string label=catalog.Volume.Name;
            RequireLabel(label);
            session.CheckSpace(cancel,progress);
            string identity=session.WorkspaceIdentity(cancel,progress);
            string sourceHash=session.ImageCheck!.StoredSha256;
            log=new WorkspaceLog(pin.Stream,identity,false,cancel);
            var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,expectedWorkspace,cancel,progress);
            if(handoff!=null && (handoff.VolumeId!=catalog.Volume.Uuid || handoff.ContainerId!=view.Container.Uuid ||
                handoff.Checkpoint!=xid || handoff.VolumeXid!=catalog.Volume.Xid || handoff.VolumeName!=label ||
                handoff.Capacity!=catalog.Capacity || handoff.WorkspaceBytes!=receipt.Bytes ||
                handoff.WorkspaceGeneration!=receipt.Generation || handoff.PublishedWorkspace!=(xid>1)))
                throw new InvalidDataException("镜像、卷版本或工作区与本次卸载回执不一致，未另存。");
            Report(progress,cancel,"重放已提交的工作区，核对目录和来源格式");
            var tree=new WorkspaceTree(catalog,log,static ()=>0,cancel,imageAttributes:true);
            if(localPair)LocalDrives.CheckForExport(workspace,session,tree,cancel);
            if(earlierGeneration is {} step)
            {
                // Keep the current log as the owner and receipt source. The
                // selected view borrows only the verified committed prefix.
                if(!localPair || !fit || handoff!=null || expectedWorkspace==null || xid!=1)
                    throw new InvalidOperationException("Earlier steps require a checked local preview.");
                earlier=log.Earlier(step,cancel);
                tree=new WorkspaceTree(catalog,earlier,static ()=>0,cancel,imageAttributes:true);
                LocalDrives.CheckForExport(workspace,session,tree,cancel);
            }
            // The caller's expected log digest binds the full source image and
            // selected volume through WorkspaceIdentity. A fresh export copies
            // only the selected namespace and does not reuse any allocation history.
            output=FreshWorkspace.Export(session,tree,sizeMiB,cancel,xid>1?receipt:null,fit);
            return new(pin,session,log,output,label,sourceHash,receipt,earlier);
        }
        catch
        {
            Release(pin,session,log,output,earlier);
            throw;
        }
    }
}
