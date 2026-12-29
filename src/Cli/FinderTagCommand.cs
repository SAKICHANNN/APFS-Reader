using System.Text;
using System.Text.Json;
using Apfs.Core;
using Apfs.Export;
namespace Apfs.Cli;

internal static partial class Program
{
    static int ShowFinderTags(Catalog catalog,Entry item)
    {
        Token.ThrowIfCancellationRequested();
        var attribute=item.Attributes.SingleOrDefault(a=>a.Name==FinderTags.AttributeName);
        if(attribute==null && item.Problem!=null)
            throw new IOException("无法确认该项目是否有 Finder 标签属性。"+item.Problem);
        if(attribute!=null && catalog.NeedsAttention && !opt.Accept)
            throw new ArgumentException("此目录来自历史版本或索引不完整。确认读取标签的风险后请加 --allow-partial。");

        IReadOnlyList<FinderTag>? Read()
        {
            try{return FinderTags.Read(catalog,item,Token);}
            catch(InvalidDataException ex)when(!catalog.Faulted)
            {throw new InvalidDataException("无法解析 Finder 标签属性。"+ex.Message,ex);}
            catch(IOException ex){throw new IOException("无法读取 Finder 标签属性。"+ex.Message,ex);}
        }
        var tags=Read();
        if(tags!=null)
        {
            // Compare the decoded strings in their original order. An
            // agreement here does not certify the container or file body.
            var again=Read();
            if(again==null || !tags.SequenceEqual(again))
            {
                Console.Error.WriteLine("两次读取的 Finder 标签不一致，已停止显示。");
                return 4;
            }
        }
        static int? Code(FinderTag tag)=>tag.Color==FinderTagColor.Unspecified?null:tag.Raw[^1]-'0';
        string state=tags switch {null=>"absent",{Count:0}=>"empty",_=>"present"};
        string output;
        if(opt.Json)
        {
            // Default JSON escaping keeps format controls inert in terminals
            // while preserving original names and LF suffixes on decoding.
            output=JsonSerializer.Serialize(new
            {
                type="tags",volume=catalog.Volume.Uuid,volumeXid=catalog.Volume.Xid,snapshot=catalog.Snapshot?.Xid,
                catalog.Partial,catalog.Historical,catalog.Quality,item.Path,item.OriginalPath,item.ObjectId,
                kind=item.Kind.ToString(),attribute=FinderTags.AttributeName,attributeBytes=attribute?.Length,
                state,count=tags?.Count,readPasses=tags==null?0:2,colorSource="attributeSuffix",
                tags=tags?.Select(t=>new{t.Raw,t.Name,colorCode=Code(t),color=t.Color.ToString()})
            },new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
        }
        else
        {
            var text=new StringBuilder("Finder 标签  ").Append(DirectoryIndex.Label(item.Path)).Append("  ·  ").Append(catalog.Quality);
            if(item.Renamed)text.AppendLine().Append("原始路径  ").Append(DirectoryIndex.Label(item.OriginalPath));
            if(tags==null)text.AppendLine().Append("当前记录中未找到 Finder 标签属性。");
            else if(tags.Count==0)text.AppendLine().Append("Finder 标签属性存在，标签列表为空。");
            else
            {
                text.AppendLine().Append($"共 {tags.Count} 个标签，两次读取的原文一致。色码来自属性，可能与 Finder 当前显示不同。");
                foreach(var tag in tags)
                {
                    Token.ThrowIfCancellationRequested();
                    string color=tag.Color switch
                    {
                        FinderTagColor.None=>"无色",FinderTagColor.Gray=>"灰色",FinderTagColor.Green=>"绿色",
                        FinderTagColor.Purple=>"紫色",FinderTagColor.Blue=>"蓝色",FinderTagColor.Yellow=>"黄色",
                        FinderTagColor.Red=>"红色",FinderTagColor.Orange=>"橙色",_=>"未知"
                    };
                    text.AppendLine().Append("  ").Append(DirectoryIndex.Label(tag.Name)).Append("  ·  ")
                        .Append(Code(tag) is int code?$"属性色码 {code}（{color}）":"未记录色码");
                }
            }
            output=text.ToString();
        }
        Token.ThrowIfCancellationRequested();
        Console.WriteLine(output);
        return catalog.NeedsAttention || item.Problem!=null || item.MissingBranches!=0 || item.LinkCountDiffers?3:0;
    }
}
