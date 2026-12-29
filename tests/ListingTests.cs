using System.ComponentModel;
using System.Text;
using Apfs.Core;
using Apfs.Desktop;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void ListingOrder(string directory)
    {
        var cmp=StringComparer.OrdinalIgnoreCase;
        foreach(string sample in new[]{"Demo","Gaps","Adversarial"})
        {
            using var input=new ImageSource(Path.Combine(directory,sample+".apfs"));
            var catalog=Open(input);
            var rows=catalog.Root.Descendants().ToList();
            foreach(var group in rows.Where(e=>e.IsFolder).Prepend(catalog.Root))
            foreach(var query in new[]{"","/","a","txt","相片","TXT","e\u0301"})
            foreach(string column in new[]{"Name","Folder"})
            foreach(var direction in new[]{ListSortDirection.Ascending,ListSortDirection.Descending})
            {
                var actual=FileRow.List(catalog,group,query,TypeFilterKind.All,column,direction,default);
                var search=query.Replace('/','\\').Normalize(NormalizationForm.FormC);
                var result=query==""?group.Children:rows.Where(e=>
                    (search.Contains('\\')?e.Path:e.Name).Contains(search,StringComparison.OrdinalIgnoreCase) ||
                    e.Renamed && e.OriginalName.Normalize().Contains(search,StringComparison.OrdinalIgnoreCase));
                string Primary(Entry e)=>column=="Name"?e.Name:e.Parent!.Path;
                var reference=result.OrderByDescending(e=>e.IsFolder);
                var expected=direction==ListSortDirection.Ascending?
                    reference.ThenBy(Primary,cmp).ThenBy(e=>e.Name,cmp).ThenBy(e=>e.Parent!.Path,cmp):
                    reference.ThenByDescending(Primary,cmp).ThenByDescending(e=>e.Name,cmp).ThenByDescending(e=>e.Parent!.Path,cmp);
                Require(actual.Select(row=>row.Entry).SequenceEqual(expected),"listing order and search contents");
            }
        }
        Console.WriteLine("PASS  direct, filtered and multi-folder name and parent ordering, both directions");
    }
}
