using Apfs.Reader.Images;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
using static Apfs.Mount.WorkspaceTree;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Mount;

internal static partial class LabProjection
{
    static string Name(Node n,Dictionary<ulong,Entry> slots)=>
        slots.TryGetValue(n.Key,out var old) && old.Name==n.Name?old.OriginalName:n.Name;

    static byte[] Read(WorkspaceTree replay,Node n)
    {
        Need(n.Length is >=0 and <=4*1024*1024,"file exceeds source capacity");
        var data=new byte[(int)n.Length];
        Need(replay.Read(n,0,data)==data.Length,"incomplete workspace read");
        return data;
    }

    static Dictionary<ulong,ulong> Apply(LabEdits edits,WorkspaceTree replay,Node[] nodes,
        Dictionary<ulong,Entry> slots)
    {
        var ids=slots.ToDictionary(p=>p.Key,p=>p.Value.ObjectId);
        var active=nodes.Select(n=>n.Key).ToHashSet();
        foreach(var (key,old) in slots)
            if(!active.Contains(key))edits.Delete(old.ObjectId);

        // The log describes final slots, not a sequence of rename calls. Vacate
        // moved simple files first so swaps and directory creation in a vacated
        // slot don't depend on enumeration order. Staging is entirely in memory.
        var moved=new HashSet<ulong>();
        var hashes=new HashSet<uint>();
        static uint Bucket(string name)=>ReadUInt32LittleEndian(ImageTree.DirectoryKey(2,name).AsSpan(8))>>10;
        foreach(var old in slots.Values.Where(e=>e.Parent!=null))hashes.Add(Bucket(old.OriginalName));
        foreach(var node in nodes.Skip(1))hashes.Add(Bucket(Name(node,slots)));
        int index=0;
        foreach(var n in nodes.Skip(1))
        {
            if(!slots.TryGetValue(n.Key,out var old) ||
                old.Name==n.Name && old.Parent!.ObjectId==ids.GetValueOrDefault(n.Parent!.Key))continue;
            string temporary;
            do temporary=".lab-move-"+(++index).ToString("x");
            while(!hashes.Add(Bucket(temporary)));
            edits.Rename(old.ObjectId,old.Parent!.ObjectId,temporary);
            moved.Add(n.Key);
        }

        foreach(var n in nodes)
        {
            // Normal/Archive are Windows bookkeeping, not BSD flags. Reject
            // hidden, system, readonly, temporary and other lossy translations.
            var attrs=n.Info.Attributes;
            Need(!n.Body.Available?attrs==(Offline|ReadOnly):
                n.Folder?attrs==WorkspaceTree.Directory || attrs==(WorkspaceTree.Directory|Archive):
                attrs is Normal or Archive,"unrepresentable Windows attributes");
            if(n.Key==1)continue;
            ulong parent=ids[n.Parent!.Key];
            if(n.Key>=FirstNew)
            {
                ids.Add(n.Key,n.Folder?edits.CreateDirectory(parent,n.Name):
                    edits.CreateFile(parent,n.Name,Read(replay,n)));
                continue;
            }
            ulong id=ids[n.Key];
            if(moved.Contains(n.Key))edits.Rename(id,parent,Name(n,slots));
            if(n.Info.Key!=n.Key || n.Info.Data is not {} data)continue;
            if(data.Length!=n.Body.Source!.Length || data.SourceLimit!=data.Length || data.BlockCount!=0)
                edits.Write(id,Read(replay,n));
        }
        return ids;
    }

    // FILETIME measures 100ns since 1601. Keep all original ns when the Windows
    // value did not change. Only positive signed Unix ns are accepted on edits.
    static ulong Word(ulong time,InodeTime? previous)
    {
        if(previous is {} old && time==(old.Utc is {} utc?(ulong)utc.ToFileTimeUtc():0))return old.Word;
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc();
        Need(time>epoch && time-epoch<=(long.MaxValue-2)/100,"unrepresentable FILETIME");
        return (time-epoch)*100;
    }

    static void ProjectTimes(ImageTreeRecord[] records,Node[] nodes,Dictionary<ulong,ulong> ids)
    {
        var inodes=records.Where(r=>ReadUInt64LittleEndian(r.Key)>>60==3)
            .ToDictionary(r=>ReadUInt64LittleEndian(r.Key)&((1UL<<60)-1),r=>r.Value);
        foreach(var n in nodes)
        {
            if(n.Info.Key!=n.Key)continue;
            ulong id=ids[n.Key];
            var value=inodes[id];
            var before=n.Body.Source?.Inode;
            bool changed=false;
            void Set(int offset,ulong time,InodeTime? old)
            {
                ulong raw=Word(time,old);
                if(ReadUInt64LittleEndian(value.AsSpan(offset))==raw)return;
                Need(id is 2 or 18 or 19 or 20 or >=25 and <=29 or >=66,"timestamps on protected object");
                WriteUInt64LittleEndian(value.AsSpan(offset),raw);
                changed=true;
            }
            Set(16,n.Info.Creation,before?.Created);
            Set(24,n.Info.Write,before?.Modified);
            Set(32,n.Info.Change,before?.Changed);
            Set(40,n.Info.Access,before?.Accessed);
            if(changed && before!=null && ReadUInt32LittleEndian(value.AsSpan(64))==before.WriteGeneration)
                WriteUInt32LittleEndian(value.AsSpan(64),unchecked(before.WriteGeneration+1));
        }
    }

    // Read back the actual APFS namespace (not the potentially re-aliased
    // Windows paths) and verify both hard-link names against their shared data.
    static void CheckResult(Catalog current,WorkspaceTree replay,Node[] nodes,
        Dictionary<ulong,Entry> slots,Dictionary<ulong,ulong> ids)
    {
        Need(current.Volume.Uuid==replay.Catalog.Volume.Uuid && current.Root.ObjectId==2,
            "unexpected result volume");
        var entries=current.Root.Descendants().ToDictionary(e=>(e.Parent!.ObjectId,e.OriginalName));
        Need(entries.Count==nodes.Length-1,"unexpected path count");
        foreach(var n in nodes.Skip(1))
        {
            Need(entries.Remove((ids[n.Parent!.Key],Name(n,slots)),out var found),"lost directory slot");
            var item=found!;
            Need(item.ObjectId==ids[n.Key] && item.Kind==(n.Body.Source?.Kind??
                (n.Folder?EntryKind.Folder:EntryKind.File)) && item.Length==n.Length &&
                item.Readable==(!n.Folder && n.Body.Available),"result identity mismatch");
            if(!item.Readable)continue;
            var data=Read(replay,n);
            var actual=new byte[data.Length];
            current.Read(item,0,actual);
            Need(actual.AsSpan().SequenceEqual(data),"result content mismatch");
        }
    }
}
