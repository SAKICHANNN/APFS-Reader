using System.IO;
using System.Security.Cryptography;
using System.Windows;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Work on the authenticated, synthetic earlier-version copy. This
    // exercises both desktop commands without a drive letter or picker.
    static async Task SparseImageDialogs(string folder,string original,string copy,string expected)
    {
        string blank=Path.Combine(folder,"Studio.apfs"),saved=Path.Combine(folder,"Spring.apfs");
        static string Hash(string path)
        {
            using var file=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        async Task Save(ImageDialog dialog,string path,bool export)
        {
            try
            {
                Need(dialog.SaveSpace.Visibility==Visibility.Visible && dialog.SaveSpace.IsChecked==false &&
                    !dialog.Apply.IsEnabled,"no implicit sparse save");
                dialog.SaveSpace.IsChecked=true;
                dialog.Capacity.SelectedItem=dialog.Capacity.Items.Cast<object>().Single(i=>i.ToString()=="64 MiB");
                Need(dialog.SizeHint.Text.Contains("64 MiB") && dialog.SizeHint.Text.Contains("复制"),
                    "Chinese expansion warning includes image size");
                if(export)
                {
                    dialog.Capacity.SelectedIndex=1;
                    Need(dialog.Capacity.SelectedItem!.ToString()=="自动选择最小容量" &&
                        dialog.SizeHint.Text.Contains("最小规格") && dialog.SizeHint.Text.Contains("复制"),
                        "pick the smallest supported image");
                }
                dialog.SetDestination(path);
                Need(dialog.Apply.IsEnabled && !File.Exists(path),"only enabled by a fresh path");
                await dialog.BeginWork();
                Need(dialog.Result is {} result && result.Bytes==(export?4L:64L)<<20 && result.Sha256==Hash(path) &&
                    result.Files==(export?1:0) && result.WorkspaceSha256==(export?expected:null) &&
                    File.GetAttributes(path).HasFlag(FileAttributes.SparseFile) &&
                    dialog.Stats.Text.Contains("复制") && dialog.Detached==null && !dialog.IsVisible,
                    "sparse create or export with receipt: "+dialog.StatusLine.Text);
            }
            finally{dialog.Close();}
        }
        await Save(new ImageDialog(),blank,false);
        await Save(new ImageDialog(new ImageInputs(original,copy,expected)),saved,true);
        Need(Hash(copy)==expected,"earlier workspace unchanged");
        using var session=Session.Image(saved);
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        Need(session.CheckSpace() is {Complete:true,Consistent:true},"exported image accounting");
        var entry=catalog.Root.Children.Single().Children.Single();
        Need(entry.Name=="Spring.bin" && entry.Length==75009,"earlier file in exported image");
        var actual=new byte[75009];
        var data=new byte[actual.Length];
        new Random(73).NextBytes(data);
        catalog.Read(entry,0,actual);
        Need(actual.AsSpan().SequenceEqual(data),"earlier document contents in independent sparse image");
        Console.WriteLine("PASS sparse desktop create, fitted earlier workspace export and full document readback");
    }
}
