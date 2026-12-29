using System.Globalization;
using System.Xml;
namespace Apfs.Core;

internal sealed record BundleLayout(long Size,long Band)
{
    internal long Count=>1+(Size-1)/Band;
    internal long Width(long index)=>Math.Min(Band,Size-index*Band);
    internal const int PlistLimit=65536;

    // Only a flat dictionary of known scalar values. Ignore the Apple DOCTYPE,
    // never resolve external objects or accept a path from the plist.
    internal static BundleLayout Parse(byte[] input)
    {
        if(input.Length is 0 or >PlistLimit)
            throw new NotSupportedException("仅支持不超过 64 KiB 的稀疏包配置。");
        var fields=input.AsSpan().StartsWith("bplist"u8)?Binary(input):Xml(input);
        if(fields.GetValueOrDefault("diskimage-bundle-type")!="com.apple.diskimage.sparsebundle" ||
            fields.GetValueOrDefault("bundle-backingstore-version")!="1" ||
            fields.GetValueOrDefault("CFBundleInfoDictionaryVersion") is not (null or "6.0"))
            throw new NotSupportedException("只支持未加密的第 1 版稀疏包。");
        long PositiveSize(string key)
        {
            if(!long.TryParse(fields.GetValueOrDefault(key),NumberStyles.None,CultureInfo.InvariantCulture,out long size)
                || size<=0 || size%512!=0)throw new InvalidDataException("稀疏包大小或分片单位无效。");
            return size;
        }
        return new(PositiveSize("size"),PositiveSize("band-size"));
    }

    static string Kind(string key)=>key switch
    {
        "CFBundleInfoDictionaryVersion" or "diskimage-bundle-type"=>"string",
        "band-size" or "bundle-backingstore-version" or "size"=>"integer",
        _=>throw new NotSupportedException("稀疏包包含尚未识别的设置，不能确认读取规则。")
    };
    static Dictionary<string,string> Binary(byte[] input)
    {
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var (key,value) in BinaryPlist.Read(input))
        {
            fields.Add(key,(Kind(key),value) switch
            {
                ("integer",long number)=>number.ToString(CultureInfo.InvariantCulture),
                ("string",string text)=>text,
                _=>throw new InvalidDataException("稀疏包配置的字段类型不正确。")
            });
        }
        return fields;
    }

    static Dictionary<string,string> Xml(byte[] input)
    {
        try
        {
            using var data=new MemoryStream(input,false);
            using var xml=XmlReader.Create(data,new XmlReaderSettings
            {
                XmlResolver=null,DtdProcessing=DtdProcessing.Ignore,MaxCharactersFromEntities=1024,
                MaxCharactersInDocument=PlistLimit,IgnoreWhitespace=true,IgnoreComments=true,CheckCharacters=true,
                IgnoreProcessingInstructions=true
            });
            static InvalidDataException Error()=>new("稀疏包配置的字段、类型或嵌套关系不正确。");
            void Need(bool ok){if(!ok)throw Error();}
            xml.MoveToContent();
            Need(xml.IsStartElement("plist","") && xml.GetAttribute("version")=="1.0" && xml.AttributeCount==1);
            xml.ReadStartElement();
            Need(xml.IsStartElement("dict","") && xml.AttributeCount==0);
            xml.ReadStartElement();
            var fields=new Dictionary<string,string>(StringComparer.Ordinal);
            while(xml.NodeType==XmlNodeType.Element)
            {
                Need(xml.IsStartElement("key","") && !xml.HasAttributes);
                string key=xml.ReadElementContentAsString();
                Need(xml.IsStartElement(Kind(key),"") && !xml.HasAttributes);
                Need(fields.TryAdd(key,xml.ReadElementContentAsString()));
            }
            xml.ReadEndElement();
            xml.ReadEndElement();
            Need(xml.EOF);
            return fields;
        }
        catch(XmlException ex){throw new InvalidDataException("无法解析稀疏包配置。",ex);}
    }
}
