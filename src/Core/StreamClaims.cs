using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Verify logical stream claims in one selected volume version. Directory
// names are not owners. Each inode's original DSTREAM counts at most once.
// A clone may initially reuse another inode's stream even at physical refcnt 1.
internal sealed partial class FileTree
{
    enum AttributeUse { Ordinary, Compression, CompressedResource }
    readonly Dictionary<ulong,uint> streamReferences=[];
    readonly HashSet<ulong> sharedStreams=[];
    readonly Dictionary<ulong,string> rejectedStreams=[];
    readonly HashSet<ulong> rejectedAttributes=[];
    readonly HashSet<ulong> uncertainStreams=[];

    void ReadStreamReferences(ulong id,ReadOnlySpan<byte> key,ReadOnlySpan<byte> value)
    {
        if(streamReferences.Count>=MaxItems)
            throw new NotSupportedException("数据流引用记录超出内存预算。");
        if(id==0 || key.Length!=8 || value.Length!=4 || !streamReferences.TryAdd(id,value.U32(0)))
            RejectStream(id,"stream.record","数据流引用记录格式无效或重复，已隔离对应数据流。");
    }

    void RejectStream(ulong id,string reason,string detail)
    {
        if(rejectedStreams.Count>=MaxItems)throw new NotSupportedException("异常数据流过多，已停止读取本卷。");
        if(rejectedStreams.TryAdd(id,detail))log.Add(reason,detail);
    }

    void ReconcileStreams()
    {
        // The common case (private id == object id) already has a unique
        // entry in inodes. Only non-self references need additional grouping.
        var foreign=new Dictionary<ulong,(Inode First,int Count)>();
        int scanned=0;
        foreach(var (objectId,file) in inodes)
        {
            if((++scanned&1023)==0)cancel.ThrowIfCancellationRequested();
            if(!file.HasStream || file.Private==0)continue;
            ulong id=file.Private;
            if(id==objectId)continue;
            if(!foreign.TryGetValue(id,out var group))
                group=inodes.TryGetValue(id,out var self) && self.HasStream && self.Private==id?(self,1):(file,0);
            if(group.First.Size!=file.Size || group.First.Allocated!=file.Allocated)
                RejectStream(id,"stream.length","同一数据流的文件长度或分配量互相矛盾，无法确定正确内容。");
            foreign[id]=(group.First,group.Count+1);
        }
        foreach(var (id,group) in foreign)
        {
            if((++scanned&1023)==0)cancel.ThrowIfCancellationRequested();
            if(group.Count>1)sharedStreams.Add(id);
            else if(!streamReferences.ContainsKey(id) && (group.First.Flags&0x410)==0)
                uncertainStreams.Add(id);
        }
        foreach(var (id,count) in streamReferences)
        {
            if((++scanned&1023)==0)cancel.ThrowIfCancellationRequested();
            int observed=foreign.TryGetValue(id,out var group)?group.Count:
                inodes.TryGetValue(id,out var self) && self.HasStream && self.Private==id?1:0;
            if(observed==0)continue;
            if(count<observed)
                RejectStream(id,"stream.references","数据流记录的引用数少于同一版本中明确引用它的文件对象数，已停止读取该流。");
            else if(count>1)
            {
                sharedStreams.Add(id);
                if(count>observed)log.Add("stream.more","数据流记录的引用数高于可见对象数，不能确定全部引用的位置。",false);
            }
        }
        if(uncertainStreams.Count!=0)
            log.Add("stream.unconfirmed","部分文件使用独立的数据流标识，未见相应的引用计数记录。未判定为独占归属。",false,uncertainStreams.Count);

        // Embedded data has no external stream identity. External metadata
        // may lack a type-6 record even on a healthy volume. Never publish
        // an external attribute as another view of file body bytes.
        var claims=new Dictionary<ulong,(long Length,AttributeUse Use)>();
        void Attribute(ulong id,long length,AttributeUse use=AttributeUse.Ordinary)
        {
            if(id==0)return;
            if((++scanned&1023)==0)cancel.ThrowIfCancellationRequested();
            if(claims.Count>=MaxItems)throw new NotSupportedException("附加数据流超出内存预算。");
            if(!claims.TryAdd(id,(length,use)))
            {
                var previous=claims[id];
                if(previous.Length!=length && rejectedAttributes.Add(id))
                    log.Add("stream.attributeLength","同一外部属性流对应不同的长度，已停止读取相关属性。");
                if(previous.Use!=use && rejectedAttributes.Add(id))
                    log.Add("stream.attributeUsage","同一数据流兼作压缩信息和其他属性，已隔离冲突内容。");
            }
            if(!foreign.ContainsKey(id) && !(inodes.TryGetValue(id,out var owner) && owner.HasStream && owner.Private==id))
                return;
            const string conflict="文件正文与外部属性指向同一数据流，已隔离冲突内容。";
            if(rejectedAttributes.Add(id))log.Add("stream.attribute",conflict);
            // Only leave a body available if a separate, positive type-6
            // record corroborates the body claim. All physical checks remain.
            if(!streamReferences.TryGetValue(id,out var count) || count==0)
                RejectStream(id,"stream.mixed",conflict);
        }
        foreach(var item in attributes.Values)
        {
            if((++scanned&1023)==0)cancel.ThrowIfCancellationRequested();
            bool compressed=item.Compression!=null || item.CompressionId!=0;
            Attribute(item.ResourceId,item.ResourceSize,compressed?AttributeUse.CompressedResource:AttributeUse.Ordinary);
            Attribute(item.CompressionId,item.CompressionSize,AttributeUse.Compression);
            if(item.Extras!=null)foreach(var extra in item.Extras.Values)Attribute(extra.Id,extra.Length);
        }
        cancel.ThrowIfCancellationRequested();
    }
}
