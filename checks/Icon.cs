using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Author the shell icon from the same vector source used by the desktop.
    static void Icon()
    {
        string root=Path.Combine(Root,"assets");
        Directory.CreateDirectory(root);
        var image=(DrawingImage)app.FindResource("BrandLogo");
        int[] sizes=[16,20,24,32,40,48,64,96,128,256];
        var pages=new List<byte[]>();
        foreach(int side in sizes)
        {
            var drawing=new DrawingVisual();
            using(var dc=drawing.RenderOpen())dc.DrawImage(image,new Rect(0,0,side,side));
            var bitmap=new RenderTargetBitmap(side,side,96,96,PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream=new MemoryStream();
            png.Save(stream);
            pages.Add(stream.ToArray());
        }
        using var data=new MemoryStream();
        using(var writer=new BinaryWriter(data,System.Text.Encoding.UTF8,true))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)pages.Count);
            int offset=6+16*pages.Count;
            for(int i=0;i<pages.Count;i++)
            {
                writer.Write((byte)sizes[i]);writer.Write((byte)sizes[i]);
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(pages[i].Length);
                writer.Write(offset);
                offset+=pages[i].Length;
            }
            foreach(var page in pages)writer.Write(page);
        }
        data.Position=0;
        var decoder=new IconBitmapDecoder(data,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
        Need(decoder.Frames.Select(f=>f.PixelWidth).SequenceEqual(sizes),"multi size app icon");
        File.WriteAllBytes(Path.Combine(root,"Reader.ico"),data.ToArray());
        Console.WriteLine($"PASS  ICO with {sizes.Length} sizes, {data.Length} bytes");
    }
}
