namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    static int LowerBound<T>(T[] rows,ulong id,Func<T,ulong> key)
    {
        int first=0,end=rows.Length;
        while(first<end)
        {
            int middle=first+(end-first)/2;
            if(key(rows[middle])<id)first=middle+1;
            else end=middle;
        }
        return first;
    }

    // General workspaces need a complete draft for pending deletions of
    // inherited links. Standalone drives start empty. There the last private
    // manifest is already in key order and only a few rows change per edit.
    sealed class DraftRows<T>(Dictionary<ulong,T> current,T[]? prior,Func<T,ulong> key) where T:class
    {
        Dictionary<ulong,T>? copy;
        readonly SortedList<ulong,T?>? changes=prior==null?null:new();
        internal Dictionary<ulong,T> ForLimits=>copy??current;

        internal T? Set(ulong id,T? value)
        {
            T? previous;
            if(changes==null)
            {
                copy??=new(current);
                copy.TryGetValue(id,out previous);
                if(value==null)copy.Remove(id);
                else copy[id]=value;
            }
            else
            {
                if(!changes.TryGetValue(id,out previous))current.TryGetValue(id,out previous);
                changes[id]=value;
            }
            return previous;
        }

        internal T[] Prepare()
        {
            if(prior==null || changes==null)return ForLimits.Values.ToArray();
            if(prior.Length!=current.Count)throw Invalid();
            if(changes.Count==0)return prior;
            int additions=0,removals=0;
            foreach(var (id,value) in changes)
            {
                bool present=current.ContainsKey(id);
                if(present && value==null)removals++;
                if(!present && value!=null)additions++;
            }
            // Reserve all insertions before either barrier, even if a
            // replacement will remove another item later in key order.
            current.EnsureCapacity(current.Count+additions);
            var result=new T[prior.Length+additions-removals];
            int from=0,to=0;
            foreach(var (id,value) in changes)
            {
                int at=LowerBound(prior,id,key);
                bool exists=at<prior.Length && key(prior[at])==id;
                if(at<from || exists!=current.TryGetValue(id,out var old) ||
                    exists && !ReferenceEquals(prior[at],old) || value!=null && key(value)!=id)throw Invalid();
                Array.Copy(prior,from,result,to,at-from);
                to+=at-from;
                if(value!=null)result[to++]=value;
                from=at+(exists?1:0);
            }
            if(prior.Length-from!=result.Length-to)throw Invalid();
            Array.Copy(prior,from,result,to,prior.Length-from);
            return result;
        }

        // Only the dispatcher calls this, after the seal has been flushed.
        internal Dictionary<ulong,T> Accept()
        {
            if(changes==null)return ForLimits;
            for(int i=0;i<changes.Count;i++)
            {
                ulong id=changes.GetKeyAtIndex(i);
                if(changes.GetValueAtIndex(i) is {} value)current[id]=value;
                else current.Remove(id);
            }
            return current;
        }
    }
}
