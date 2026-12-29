using System.Globalization;
using System.Text;
using System.Xml;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Observed on-disk suffix codes, not Finder's live (editable) preferences.
// https://eclecticlight.co/2017/12/27/xattr-com-apple-metadata_kmditemusertags-finder-tags/
public enum FinderTagColor
{
    Unknown=-2,Unspecified=-1,None=0,Gray=1,Green=2,Purple=3,Blue=4,Yellow=5,Red=6,Orange=7
}

/// Raw is the original plist string, including any LF and color code.
/// Name retains the original spelling, whitespace and Unicode normalization.
public sealed record FinderTag(string Raw,string Name,FinderTagColor Color)
{
    public override string ToString()=>Name;
}

public static class FinderTags
{
    public const string AttributeName="com.apple.metadata:_kMDItemUserTags";
    public const int MaxBytes=65536,MaxTags=256,MaxNameLength=256;

    static MacAttribute? Attribute(Entry entry)=>entry.Attributes.FirstOrDefault(a=>a.Name==AttributeName);
    public static bool HasAttribute(Entry entry)=>Attribute(entry)!=null;

    /// Call only for the selected item. Null means this entry has no visible
    /// tag attribute. An empty array is distinct from an absent or failed read.
    public static IReadOnlyList<FinderTag>? Read(Catalog catalog,Entry entry,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        catalog.RequireEntry(entry);
        if(catalog.Faulted)throw new IOException(catalog.Failure??"已停止读取当前卷。");
        var attribute=Attribute(entry);
        if(attribute==null)return null;
        if(!attribute.Readable)throw new IOException(attribute.Problem??"无法读取 Finder 标签属性。");
        CheckSize(attribute.Length);
        catalog.Verify(true,cancel);
        var bytes=new byte[(int)attribute.Length];
        for(int pos=0;pos<bytes.Length;pos+=catalog.BlockSize)
        {
            cancel.ThrowIfCancellationRequested();
            catalog.Read(entry,pos,bytes.AsSpan(pos,Math.Min(catalog.BlockSize,bytes.Length-pos)),attribute);
        }
        var tags=Parse(bytes,cancel);
        catalog.Verify(true,cancel);
        cancel.ThrowIfCancellationRequested();
        return tags;
    }

    static void CheckSize(long bytes)
    {
        Need(bytes>0,"Finder 标签属性缺少数据。");
        if(bytes>MaxBytes)throw new NotSupportedException("Finder 标签属性超过 64 KiB，已跳过读取。");
    }

    internal static IReadOnlyList<FinderTag> Parse(byte[] bytes,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        CheckSize(bytes.Length);
        var tags=new List<FinderTag>();
        if(bytes.AsSpan().StartsWith("bplist"u8))
        {
            foreach(var value in BinaryPlist.ReadArray(bytes,cancel))
            {
                if(value is not string text)throw new InvalidDataException("Finder 标签数组含有非文本条目。");
                Add(text);
            }
        }
        else ReadXml(bytes,Add);
        cancel.ThrowIfCancellationRequested();
        return tags.AsReadOnly();

        void Add(string raw)
        {
            cancel.ThrowIfCancellationRequested();
            Need(tags.Count<MaxTags,"Finder 标签数量超过 256 个。");
            int lf=raw.IndexOf('\n');
            var color=FinderTagColor.Unspecified;
            if(lf>=0)
            {
                Need(lf==raw.Length-2 && raw[^1] is >='0' and <='9',"Finder 标签的颜色标记格式不正确。");
                int code=raw[^1]-'0';
                color=code<=7?(FinderTagColor)code:FinderTagColor.Unknown;
            }
            string name=lf<0?raw:raw[..lf];
            Need(name.Length<=MaxNameLength && !string.IsNullOrWhiteSpace(name),"Finder 标签名称为空或过长。");
            foreach(var rune in name.EnumerateRunes())
            {
                if(rune.Value is 0x200c or 0x200d)continue; // Script joiners, including emoji sequences.
                if(Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                    UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    throw new InvalidDataException("Finder 标签含有控制符或不可见的方向标记。");
            }
            tags.Add(new(raw,name,color));
        }
    }

    static void ReadXml(byte[] bytes,Action<string> add)
    {
        try
        {
            using var data=new MemoryStream(bytes,false);
            using var xml=XmlReader.Create(data,new XmlReaderSettings
            {
                XmlResolver=null,DtdProcessing=DtdProcessing.Ignore,MaxCharactersFromEntities=1024,
                MaxCharactersInDocument=MaxBytes,CheckCharacters=true
            });
            const string bad="Finder 标签必须是只含字符串的 XML 属性表数组。";
            void Next()
            {
                while(xml.Read() && xml.NodeType==XmlNodeType.Whitespace){}
            }
            void Start(string name,int attributes=0)=>Need(xml.NodeType==XmlNodeType.Element &&
                xml.Name==name && xml.NamespaceURI=="" && xml.AttributeCount==attributes,bad);
            void End(string name)
            {
                Need(xml.NodeType==XmlNodeType.EndElement && xml.Name==name,bad);
                Next();
            }
            Next();
            if(xml.NodeType==XmlNodeType.XmlDeclaration)Next();
            Start("plist",1);
            Need(xml.GetAttribute("version")=="1.0" && !xml.IsEmptyElement,bad);
            Next();
            Start("array");
            if(xml.IsEmptyElement)Next();
            else
            {
                Next();
                while(xml.NodeType==XmlNodeType.Element)
                {
                    Start("string");
                    Need(!xml.IsEmptyElement && xml.Read() && xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA,bad);
                    add(xml.Value);
                    Need(xml.Read(),bad);
                    End("string");
                }
                End("array");
            }
            End("plist");
            Need(xml.EOF,bad);
        }
        catch(XmlException ex){throw new InvalidDataException("无法解析 Finder 标签的 XML 属性表。",ex);}
    }
}
