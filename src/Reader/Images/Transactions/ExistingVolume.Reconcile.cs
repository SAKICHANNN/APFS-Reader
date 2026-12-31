using Apfs.Core;
using Apfs.Mount;
using Node=Apfs.Mount.WorkspaceTree.Node;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // The replay has already proved a rooted, acyclic tree. Assign IDs
        // in breadth-first order, preserving every previously bound file.
        Dictionary<ulong,Binding> BindNames(List<Node> nodes)
        {
            var state=new Dictionary<ulong,Binding>();
            ulong next=current.NextFileId;
            foreach(var n in nodes)
            {
                ulong parent=n.Parent?.Key??0;
                Need(parent==0?n.Key==1:state.TryGetValue(parent,out var p) && p.Folder,
                    "workspace parent order");
                if(accepted.TryGetValue(n.Key,out var previous))
                {
                    Need(previous.Folder==n.Folder && previous.Links==n.Body.Links &&
                        previous.Info.Key==n.Info.Key,"changed object identity or link count");
                    string raw=previous.Name==n.Name?previous.Raw:n.Name;
                    state.Add(n.Key,new(previous.File,parent,n.Name,raw,n.Folder,previous.Links,n.Info));
                }
                else
                {
                    Need(parent!=0 && n.Key>=WorkspaceTree.FirstNew && n.Key==n.Info.Key &&
                        next<Mask && n.Body.Source==null && n.Body.Links==1,"new workspace identity");
                    state.Add(n.Key,new(next++,parent,n.Name,n.Name,n.Folder,1,n.Info));
                }
            }
            return state;
        }
    }

    internal sealed partial class Revision
    {
        // Preflight the old tree first. Detach every disappearing name
        // before assigning any destination. This permits swaps and move
        // chains without exposing a temporary duplicate or empty parent.
        HashSet<ulong> Reconcile(Dictionary<ulong,Binding> previous,Dictionary<ulong,Binding> target,
            List<Node> nodes)
        {
            var items=new Dictionary<ulong,Item>();
            var delta=new Dictionary<ulong,int>();
            void Count(ulong parent,int diff)=>delta[parent]=delta.GetValueOrDefault(parent)+diff;
            foreach(var (key,b) in previous)
            {
                cancel.ThrowIfCancellationRequested();
                if(target.TryGetValue(key,out var n) && b.Parent==n.Parent && b.Raw==n.Raw)continue;
                Need(key!=1 && b.Links==1,"linked or root entry change");
                items.Add(key,Resolve(new(b.File,previous[b.Parent].File,b.Raw)));
                Count(b.Parent,-1);
            }
            foreach(var (key,b) in target)
                if(!previous.ContainsKey(key) || items.ContainsKey(key))Count(b.Parent,1);

            foreach(var (key,change) in delta)
                if(previous.TryGetValue(key,out var b))TouchDirectory(b.File,change);

            foreach(var item in items.Values)Need(rows.Remove(item.Link),"lost source link");
            foreach(var (key,item) in items)
                if(!target.ContainsKey(key))DropItem(previous[key].File,item);

            var changed=delta.Keys.Concat(items.Keys).ToHashSet();
            foreach(var node in nodes)
            {
                cancel.ThrowIfCancellationRequested();
                ulong key=node.Key;
                if(key==1)continue;
                var b=target[key];
                ulong parent=target[b.Parent].File;
                if(!previous.TryGetValue(key,out var old))
                {
                    Need(b.File==nextFile,"changed add order");
                    Add(new(parent,b.Raw,b.Folder?null:[]),delta.GetValueOrDefault(key));
                    changed.Add(key);
                }
                else if(items.TryGetValue(key,out var item))
                    Attach(b.File,item,parent,NewName(parent,b.Raw),b.Parent!=old.Parent);
            }
            return changed;
        }
    }
}
