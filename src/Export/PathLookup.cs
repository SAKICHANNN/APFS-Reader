using Apfs.Core;
namespace Apfs.Export;

public enum PathMode { Auto, Virtual, Original }

/// Resolves user-supplied paths within one listing. A lookup is reused for all
/// selections in one command. Never pass a component to the host filesystem.
public static class PathLookup
{
    // FileTree and DirectoryIndex admit 256 components of up to 1024 UTF-16
    // code units each. Each has one leading '/' in the original path. Shortened
    // display names can fit MaxPath even when the original path does not.
    const int MaxOriginalComponent=1024,MaxOriginalPath=256*(MaxOriginalComponent+1);

    public static Func<string,Entry?> For(Entry root,PathMode mode,CancellationToken cancel=default)=>
        Create(root,mode,e=>e.Children.Count,(e,i)=>e.Children[i],e=>e.Name,e=>e.OriginalName,cancel);

    public static Func<string,IndexRow?> For(DirectoryIndex index,PathMode mode,CancellationToken cancel=default)=>
        Create(index.Root,mode,e=>e.Children,(e,i)=>index[e.FirstChild+i],e=>e.Name,e=>e.OriginalName,cancel);

    static ArgumentException Collision()=>new("路径可能指向不同原件，已停止选择。请用 tree 或 browse 的 --json 核对，"+
        "再用 --path-mode virtual 精确指定 path，或用 --path-mode original 精确指定 originalPath。");

    sealed class Aliases<T>(StringComparer comparer) where T:class
    {
        internal readonly Dictionary<string,T?> Names=new(comparer);
        internal int BackslashLength;

        // A literal '\\' in an APFS name can consume multiple Windows components.
        // Inspect only component boundaries within the longest such sibling.
        internal void CheckLiteral(ReadOnlySpan<char> text)
        {
            int limit=Math.Min(BackslashLength,text.Length);
            var keys=Names.GetAlternateLookup<ReadOnlySpan<char>>();
            bool literal=false;
            for(int n=1;n<=limit;n++)
            {
                if(text[n-1]=='/')break;
                literal|=text[n-1]=='\\';
                if(literal && (n==text.Length || text[n] is '\\' or '/') && keys.ContainsKey(text[..n]))
                    throw Collision();
            }
        }
    }

    static Func<string,T?> Create<T>(T root,PathMode mode,Func<T,int> count,Func<T,int,T> at,
        Func<T,string> name,Func<T,string> original,CancellationToken cancel) where T:class
    {
        if(!Enum.IsDefined(mode))throw new ArgumentOutOfRangeException(nameof(mode));
        var cache=new Dictionary<T,Aliases<T>>(ReferenceEqualityComparer.Instance);
        bool raw=mode==PathMode.Original;

        // Both listings guarantee unique, OrdinalIgnoreCase-sorted display
        // names and preserve each original. Index only renamed siblings.
        Aliases<T> Changes(T folder)
        {
            if(cache.TryGetValue(folder,out var known))return known;
            var aliases=new Aliases<T>(raw?StringComparer.Ordinal:StringComparer.OrdinalIgnoreCase);
            int size=count(folder);
            for(int i=0;i<size;i++)
            {
                if((i&255)==0)cancel.ThrowIfCancellationRequested();
                var item=at(folder,i);
                var key=original(item);
                if(name(item)==key)continue;
                if(!raw)key=key.Normalize();
                if(!aliases.Names.TryAdd(key,item))aliases.Names[key]=null;
                if(key.Contains('\\'))aliases.BackslashLength=Math.Max(aliases.BackslashLength,key.Length);
            }
            cache.Add(folder,aliases);
            return aliases;
        }
        T? Display(T folder,ReadOnlySpan<char> part)
        {
            int lo=0,hi=count(folder)-1;
            while(lo<=hi)
            {
                int mid=lo+(hi-lo)/2;
                var child=at(folder,mid);
                int diff=part.CompareTo(name(child),StringComparison.OrdinalIgnoreCase);
                if(diff==0)return child;
                if(diff<0)hi=mid-1;else lo=mid+1;
            }
            return null;
        }
        return path=>
        {
            cancel.ThrowIfCancellationRequested();
            if(path.Length>(raw?MaxOriginalPath:DirectoryIndex.MaxPath))throw new ArgumentException("目录路径过长。");
            if(path.Length==0)return null;
            var text=(mode==PathMode.Auto?path.Normalize():path).AsSpan();
            var separators=raw?"/":@"\/";
            var current=root;
            int start=separators.Contains(text[0])?1:0;
            if(start==text.Length)
            {
                if(mode==PathMode.Auto && text[0]=='\\')Changes(root).CheckLiteral(text);
                return root;
            }
            while(start<text.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int length=text[start..].IndexOfAny(separators);
                var part=length<0?text[start..]:text.Slice(start,length);
                if(part.IsEmpty || part is "." or "..")return null;
                if(raw && part.Length>MaxOriginalComponent)return null;
                var item=Display(current,part);
                if(raw)
                {
                    if(item==null || !part.SequenceEqual(original(item)))
                        Changes(current).Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(part,out item);
                }
                else if(mode==PathMode.Virtual)
                {
                    if(item==null || !part.SequenceEqual(name(item)))return null;
                }
                else if(item!=null)
                {
                    var aliases=Changes(current);
                    if(aliases.Names.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(part,out var other) &&
                        !ReferenceEquals(item,other))throw Collision();
                    if(aliases.BackslashLength>0)
                    {
                        aliases.CheckLiteral(text[start..]);
                        if(start>0 && text[start-1]=='\\')aliases.CheckLiteral(text[(start-1)..]);
                    }
                }
                if(item==null)return null;
                current=item;
                start+=part.Length+1;
            }
            return current;
        };
    }
}
