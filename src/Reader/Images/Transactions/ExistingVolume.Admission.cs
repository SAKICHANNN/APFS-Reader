using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // Called only inside the serialized workspace dispatcher. All
        // checks precede the first append. They may refuse a request, but
        // cannot consume a file ID or modify an accepted APFS page.
        sealed partial class Admission(Editor editor,Func<bool>? allowChange=null):IExistingAdmission
        {
            readonly HashSet<ulong> writable=[];
            public WorkspaceTree Owner=>editor.live;
            public long CapacityBytes=>editor.original.Length;

            void Try(Action check)
            {
                try{check();}
                catch(Exception ex) when((ex is InvalidDataException or NotSupportedException) &&
                    !Owner.Failed && !Owner.Catalog.Faulted)
                {
                    throw WorkspaceRefused.Unsupported();
                }
            }

            public void CheckFile(ulong key)
            {
                if(writable.Contains(key))return;
                Try(()=>
                {
                    if(editor.accepted.TryGetValue(key,out var b))
                    {
                        Need(!b.Folder && b.Info.Key==key,"invalid content key");
                        Revision.ProbeFile(editor.current,b);
                    }
                    else Need(key>=WorkspaceTree.FirstNew,"missing original file");
                });
                writable.Add(key);
            }

            public void CheckRemoval(ulong key)
            {
                Try(()=>
                {
                    if(editor.accepted.TryGetValue(key,out var b))
                    {
                        Need(key!=1 && b.Links==1,"protected link");
                        Revision.ProbeRemoval(editor.current,b,editor.accepted[b.Parent]);
                    }
                    else Need(key>=WorkspaceTree.FirstNew,"missing original name");
                });
            }

            public long Check(WorkspaceManifest candidate)
            {
                if(allowChange!=null && !allowChange())throw WorkspaceRefused.Full();
                var preview=Owner.Preview(candidate);
                Try(()=>
                {
                    var state=editor.BindNames(preview);
                    // No saved tree means metadata-only preflight. Use the
                    // actual reconciliation rules without reading draft data.
                    _=Revision.Project(editor.current,editor.accepted,state,null,preview,editor.Stamp(preview),default);
                });
                return Remaining(candidate);
            }

            public long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length)
                =>CheckWrite(current,update,length,0,0);

            public long CheckWrite(WorkspaceManifest current,WorkspaceContent update,long length,long offset,int count)
            {
                if(allowChange!=null && !allowChange())throw WorkspaceRefused.Full();
                CheckFile(update.Key);
                if(update.Data==null || !WorkspaceTree.ExistingAttributes(update.Attributes,false))
                    throw WorkspaceRefused.Unsupported();
                return Remaining(current,update,length,offset,count);
            }

            internal void Refresh()
            {
                if(!ReferenceEquals(basis,editor.current))writable.Clear();
                Owner.RefreshExisting(this);
            }
        }
    }

    internal sealed partial class Revision
    {
        internal static void ProbeFile(ExistingVolume source,Binding b)
        {
            var probe=new Revision(source,long.MaxValue-2,default);
            probe.BindAttributes(b);
            probe.CheckStream(b.File);
        }

        internal static void ProbeRemoval(ExistingVolume source,Binding b,Binding parent)
        {
            var probe=new Revision(source,long.MaxValue-2,default);
            probe.BindAttributes(b);
            probe.BindAttributes(parent);
            probe.RequireRemovable(b.File);
            _=probe.Resolve(new(b.File,parent.File,b.Raw));
            probe.TouchDirectory(parent.File,0);
        }

        // Discard this draft. Only a complete publication can allocate.
        List<Extent> CheckStream(ulong id)
        {
            var (_,_,stream)=Writable(id);
            return DetachExtents(id,stream);
        }
    }
}
