using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    EntryPanel FileMetadata(Catalog catalog,Entry entry)
    {
        var pane=new EntryPanel();
        pane.Bind(entry);
        pane.LocateSelection+=()=>{if(OverlayOpen && ModalWorkspace.Content==pane)Answer("path");};
        var names=pane.ObjectDetails.Children;
        var times=pane.Times.Children;
        var attrs=pane.More.Children;
        var record=entry.Inode;
        string Number(int? value)=>value?.ToString("N0",CultureInfo.CurrentCulture)??"未确认";
        if(entry.Kind==EntryKind.File)
            names.Add(Facts(("对象编号",entry.ObjectId.ToString()),("APFS 链接数",Number(record?.LinkCount)),
                ("卷版本",catalog.Volume.Xid.ToString()),("原始路径",IndexPathText.Original(entry.OriginalPath))));
        else
        {
            names.Add(Facts(("对象编号",entry.Kind==EntryKind.Ambiguous?"未确认":entry.ObjectId.ToString()),
                ("卷版本",catalog.Volume.Xid.ToString()),("原始路径",IndexPathText.Original(entry.OriginalPath)),
                ("显示路径",IndexPathText.Display(entry.Path))));
            if(entry.IsFolder)names.Add(Facts(("记录子项数",Number(record?.ChildCount)),("可见子项数",Number(entry.Children.Count))));
            names.Add(Body("只对当前目录树中的普通文件列出同一对象的可见路径。"));
        }
        if(record==null)
        {
            times.Add(Body("没有可确认的时间记录。"));
            attrs.Add(Body("没有可确认的文件属性记录。"));
        }
        else
        {
            static string Local(InodeTime t)=>t.Utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fffffff zzz",
                CultureInfo.InvariantCulture)??"未指定";
            static string Exact(InodeTime t)=>t.IsoUtc??"未指定（原值为零）";
            times.Add(Caption("本地时间"));
            times.Add(Facts(("创建",Local(record.Created)),("内容修改",Local(record.Modified)),
                ("属性变更",Local(record.Changed)),("最后访问",Local(record.Accessed))));
            times.Add(Caption("APFS 记录  ·  UTC"));
            times.Add(Facts(("创建",Exact(record.Created)),("内容修改",Exact(record.Modified)),
                ("属性变更",Exact(record.Changed)),("最后访问",Exact(record.Accessed))));
            times.Add(Body("Windows 时间分辨率为 100 纳秒。这里同时保留源记录的纳秒位。最后访问时间可能没有随每次读取更新。"));
            if(record.Created.SignedNs<0 || record.Modified.SignedNs<0 || record.Accessed.SignedNs<0 || record.Changed.SignedNs<0)
                times.Add(Body("有时间值的最高位为 1。这里按带符号的 Unix 纳秒数显示。请结合独立记录确认较早的日期。"));
            times.Add(Caption("原始字段  ·  十六进制"));
            times.Add(Facts(("创建",record.Created.RawHex),("内容修改",record.Modified.RawHex),
                ("属性变更",record.Changed.RawHex),("最后访问",record.Accessed.RawHex)));
            attrs.Add(Facts(("Unix 模式",record.ModeOctal+"  ·  权限 "+record.Permissions),
                ("所有者 UID",record.Owner.ToString()),("所属组 GID",record.Group.ToString()),
                ("BSD 标记",$"0x{record.BsdFlags:X8}"),("写入代数",record.WriteGeneration.ToString())));
            attrs.Add(Body("这些值来自源卷。不会将原卷的权限应用到 Windows 账户。"));
        }
        if(entry.Attributes.Count!=0)
        {
            attrs.Add(Caption($"Mac 扩展属性  ·  {entry.Attributes.Count:N0} 项"));
            attrs.Add(Facts(entry.Attributes.OrderByDescending(a=>!a.Readable).ThenByDescending(a=>a.Resource).Take(8)
                .Select(a=>(a.Readable?Display.Size(a.Length):"不可读取",
                    DirectoryIndex.Label(a.Name)+"  ·  "+DirectoryIndex.Label(a.Problem??Display.Allocation(a.Allocation)))).ToArray()));
            if(entry.Attributes.Count>8)attrs.Add(Body("仅显示前 8 项。完整列表可通过命令行 tree --json 查看。"));
        }
        else if(record!=null)attrs.Add(Body("未列出附加数据。"));
        return pane;
    }
}
