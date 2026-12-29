namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    // Compare records, not file contents. Even a byte-identical rewrite or
    // a metadata edit may matter when locating a particular save. Never
    // advertise a digest mismatch or a missing path from this comparison.
    internal (int Total,Node[] Examples) EarlierExamples(WorkspaceManifest latest,CancellationToken cancel)
    {
        var currentNames=new Dictionary<ulong,WorkspaceName>(latest.Names.Length);
        foreach(var name in latest.Names)
        {
            cancel.ThrowIfCancellationRequested();
            currentNames.Add(name.Key,name);
        }

        // Compare each shared file body once. Table rows are already in
        // canonical page order. Retain only the rank, not another page map.
        var edits=new Dictionary<ulong,int>();
        foreach(var item in latest.Contents)
        {
            cancel.ThrowIfCancellationRequested();
            if(item.Data is not {} after)continue;
            if(!contents.TryGetValue(item.Key,out var previous) || previous.Data is not {} before)
            {
                edits.Add(item.Key,after.BlockCount>0?2:3);
                continue;
            }
            if(!SameRows(before,after,cancel))edits.Add(item.Key,2);
            else if((item with{Data=before})!=previous)edits.Add(item.Key,3);
        }

        var picks=new List<(int Rank,Node Entry)>(4);
        int total=0;
        foreach(var node in nodes.Values)
        {
            cancel.ThrowIfCancellationRequested();
            if(!node.Linked || node==Root)continue;
            currentNames.TryGetValue(node.Key,out var now);
            int rank;
            if(now?.Deleted==true || now==null && node.Key>=FirstNew)rank=0;
            else if(now!=null && (now.Name!=node.Name || now.Parent!=node.Parent!.Key))rank=1;
            else if(node.Folder || !edits.TryGetValue(node.Info.Key,out rank))continue;
            if(node.Folder)rank+=4;
            total++;
            int at=0;
            while(at<picks.Count && (picks[at].Rank<rank ||
                picks[at].Rank==rank && picks[at].Entry.Key<node.Key))at++;
            if(at==3)continue;
            picks.Insert(at,(rank,node));
            if(picks.Count>3)picks.RemoveAt(3);
        }
        return (total,picks.Select(p=>p.Entry).ToArray());
    }

    static bool SameRows(WorkspaceData before,WorkspaceData after,CancellationToken cancel)
    {
        if(before.Length!=after.Length || before.SourceLimit!=after.SourceLimit ||
            before.BlockCount!=after.BlockCount)return false;
        using var right=after.PageIndex.GetEnumerator();
        foreach(var row in before.PageIndex)
        {
            cancel.ThrowIfCancellationRequested();
            if(!right.MoveNext() || row.Key!=right.Current.Key || row.Value!=right.Current.Value)return false;
        }
        return !right.MoveNext();
    }
}
