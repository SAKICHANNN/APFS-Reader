using System.Xml;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Read only plist / dict / resource-fork / dict / blkx / array / dict / Data.
// A data element in a different dictionary can be a thumbnail or other payload.
internal sealed class UdifPlist(XmlReader xml,CancellationToken token)
{
    internal const int MaxLength=48*1024*1024,MaxTables=4096;
    const int MaxTotalData=32*1024*1024,MaxElements=120_000;
    int elements,totalData;
    bool segment;
    readonly byte[] buffer=new byte[49152];
    internal static void Visit(byte[] data,Action<ReadOnlyMemory<byte>> table,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(data.Length is >0 and <=MaxLength,"DMG 属性表长度超出范围。");
        if(data.AsSpan().StartsWith("bplist"u8))
        {
            VisitBinary(data,table,cancel);
            return;
        }
        VisitXml(data,p=>p.Root(table),cancel);
    }

    internal static void VisitSegment(byte[] data,Action<ReadOnlyMemory<byte>>? table,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(data.Length is >0 and <=MaxLength,"分段 DMG 属性表长度超出范围。");
        VisitXml(data,p=>p.SegmentRoot(table),cancel);
    }
    static void VisitXml(byte[] data,Action<UdifPlist> visit,CancellationToken cancel)
    {
        try
        {
            using var content=new MemoryStream(data,false);
            // A standard Apple plist declares an external DTD. Ignore it
            // without fetching, expanding or validating anything from it.
            using var reader=XmlReader.Create(content,new XmlReaderSettings
            {
                XmlResolver=null,DtdProcessing=DtdProcessing.Ignore,MaxCharactersFromEntities=1024,
                MaxCharactersInDocument=MaxLength,IgnoreWhitespace=true,IgnoreComments=true,
                IgnoreProcessingInstructions=true,CheckCharacters=true
            });
            visit(new UdifPlist(reader,cancel));
        }
        catch(XmlException){throw new InvalidDataException("DMG 属性表格式或编码不正确。");}
        catch(FormatException){throw new InvalidDataException("DMG 的块描述表不是有效的 Base64 数据。");}
    }

    // A continuation contains exactly { "resource-fork": {} }. The lead may
    // include Apple's auxiliary plst resource, never another source of blkx.
    void SegmentRoot(Action<ReadOnlyMemory<byte>>? table)
    {
        segment=true;
        xml.MoveToContent();
        Need(xml.AttributeCount==0 || xml.AttributeCount==1 && xml.GetAttribute("version")=="1.0",
            "分段 DMG 属性表版本不受支持。");
        Begin("plist");
        Begin("dict");
        Check("key");
        Need(xml.ReadElementContentAsString()=="resource-fork","分段 DMG 缺少资源字典。");
        Need(xml.IsStartElement("dict",string.Empty) && xml.AttributeCount==0,"分段 DMG 资源字典无效。");
        if(table==null)
        {
            bool empty=xml.IsEmptyElement;
            xml.ReadStartElement();
            if(!empty)End("dict");
        }
        else
        {
            Begin("dict");
            var names=new HashSet<string>();
            while(xml.NodeType==XmlNodeType.Element)
            {
                Check("key");
                string name=xml.ReadElementContentAsString();
                Need(name is "blkx" or "plst" && names.Add(name),"DMG 首段的资源类型不受支持或重复。");
                SegmentRows(name=="blkx"?table:static _=>{});
            }
            Need(names.Contains("blkx"),"DMG 首段缺少块描述表。");
            End("dict");
        }
        End("dict");
        End("plist");
        Need(xml.EOF,"分段 DMG 属性表有多余内容。");
    }
    void SegmentRows(Action<ReadOnlyMemory<byte>> consume)
    {
        Begin("array");
        int count=0;
        while(xml.NodeType==XmlNodeType.Element)
        {
            Need(++count<=MaxTables,"分段 DMG 的资源数量超出范围。");
            Begin("dict");
            var keys=new HashSet<string>();
            while(xml.NodeType==XmlNodeType.Element)
            {
                Check("key");
                string key=xml.ReadElementContentAsString();
                Need(keys.Add(key),"分段 DMG 的资源含重复字段。");
                if(key=="Data")Binary(consume);
                else
                {
                    Need(key is "Attributes" or "CFName" or "Name" or "ID" &&
                        xml.IsStartElement("string",string.Empty) && xml.AttributeCount==0,"分段 DMG 的资源字段或类型不受支持。");
                    Need(xml.ReadElementContentAsString().Length<=4096,"分段 DMG 资源字段过长。");
                }
            }
            Need(keys.Contains("Data"),"分段 DMG 资源缺少数据。");
            End("dict");
        }
        Need(count>0,"分段 DMG 的资源列表为空。");
        End("array");
    }

    static void VisitBinary(byte[] data,Action<ReadOnlyMemory<byte>> table,CancellationToken cancel)
    {
        var root=BinaryPlist.Read(data,cancel);
        if(root.GetValueOrDefault("resource-fork") is not Dictionary<string,object> fork ||
            fork.GetValueOrDefault("blkx") is not object[] rows || rows.Length is 0 or >MaxTables)
            throw new InvalidDataException("DMG 的块描述表列表缺失、类型不正确或数量超出范围。");
        var blocks=new ReadOnlyMemory<byte>[rows.Length];
        int remaining=MaxTotalData;
        for(int i=0;i<rows.Length;i++)
        {
            if(rows[i] is not Dictionary<string,object> row ||
                row.GetValueOrDefault("Data") is not ReadOnlyMemory<byte> block || block.IsEmpty)
                throw new InvalidDataException("DMG 的块描述表缺失或类型不正确。");
            Need(block.Length<=remaining,"DMG 分区描述数据超出安全范围。");
            remaining-=block.Length;
            blocks[i]=block;
        }
        foreach(var block in blocks)
        {
            cancel.ThrowIfCancellationRequested();
            table(block);
        }
    }

    void Root(Action<ReadOnlyMemory<byte>> table)
    {
        xml.MoveToContent();
        Begin("plist");
        Dictionary("resource-fork",()=>Dictionary("blkx",()=>
        {
            Begin("array");
            int count=0;
            while(xml.NodeType==XmlNodeType.Element)
            {
                Need(++count<=MaxTables,"DMG 的块描述表数量超出范围。");
                Dictionary("Data",()=>Binary(table));
            }
            Need(count>0,"DMG 没有块描述表。");
            End("array");
        }));
        End("plist");
        Need(xml.EOF,"DMG 属性表有多余内容。");
    }
    void Dictionary(string field,Action action)
    {
        Begin("dict");
        bool found=false;
        while(xml.NodeType==XmlNodeType.Element)
        {
            Check("key");
            string name=xml.ReadElementContentAsString();
            Need(name.Length is >0 and <=256 && xml.NodeType==XmlNodeType.Element,"DMG 字典条目无效。");
            if(name==field)
            {
                Need(!found,"DMG 属性表含重复的关键字段。");
                found=true;
                action();
            }
            else Skip();
        }
        Need(found,"缺少 DMG 必要字段 "+field+"。");
        End("dict");
    }
    void Binary(Action<ReadOnlyMemory<byte>> table)
    {
        Check("data");
        using var block=new MemoryStream();
        for(;;)
        {
            token.ThrowIfCancellationRequested();
            int n=xml.ReadElementContentAsBase64(buffer,0,buffer.Length);
            if(n==0)break;
            totalData=checked(totalData+n);
            Need(totalData<=MaxTotalData,"DMG 分区描述数据超出安全范围。");
            block.Write(buffer,0,n);
        }
        table(block.GetBuffer().AsMemory(0,checked((int)block.Length)));
    }
    void Skip()
    {
        int start=xml.Depth;
        do
        {
            token.ThrowIfCancellationRequested();
            if(xml.NodeType==XmlNodeType.Element)Budget();
            bool done=xml.Depth==start && (xml.IsEmptyElement || xml.NodeType==XmlNodeType.EndElement);
            Need(xml.Read(),"DMG 字典内容提前结束。");
            if(done)return;
        }while(xml.Depth>=start);
        throw new InvalidDataException("DMG 字典层级错误。");
    }
    void Budget()
    {
        Need(xml.Depth<=32 && ++elements<=MaxElements && xml.AttributeCount<=16,
            "DMG 属性表的层级或条目数量超出范围。");
    }
    void Check(string tag)
    {
        token.ThrowIfCancellationRequested();
        Budget();
        Need(xml.IsStartElement(tag,string.Empty) && !xml.IsEmptyElement &&
            (!segment || tag=="plist" || xml.AttributeCount==0),"DMG 属性表节点类型不正确。");
    }
    void Begin(string name){Check(name);xml.ReadStartElement();}
    void End(string name)
    {
        Need(xml.NodeType==XmlNodeType.EndElement && xml.Name==name,"DMG 属性表缺少结束标记。");
        xml.ReadEndElement();
    }
}
