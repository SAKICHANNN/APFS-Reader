using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // A detached WPF tree and the exact synthetic workspace from the test
    // runner. No dialog, drive discovery, mount host or file picker.
    static async Task HistoryChecks(string folder,string imageSha,string workSha,string editsSha,string number)
    {
        Need(folder.Length==40 && Guid.TryParseExact(folder[8..],"N",out var id) &&
            folder=="version-"+id.ToString("N"),"fixture id");
        string scratch=Path.Combine(Root,"scratch"),dir=Path.Combine(scratch,folder);
        static void Local(string path)=>Need((File.GetAttributes(path)&
            (FileAttributes.Offline|FileAttributes.ReparsePoint))==0,"ordinary test directory");
        foreach(var path in new[]{Root,Screens,scratch,dir})Local(path);
        string image=Path.Combine(dir,"blank.apfs"),source=Path.Combine(dir,"notes.apfswork"),
            edits=Path.Combine(dir,"changes.apfswork");
        static byte[] Read(string path)
        {
            Local(path);
            Need(new FileInfo(path).Length is >=4096 and <=4194304,"bounded test file");
            return File.ReadAllBytes(path);
        }
        static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        void Originals()=>Need(Hash(Read(image))==imageSha && Hash(Read(source))==workSha &&
            Hash(Read(edits))==editsSha,"synthetic input digests");
        Originals();
        var bytes=Read(source);
        string one=Path.Combine(dir,"one.apfswork"),torn=Path.Combine(dir,"interrupted.apfswork");
        Need(bytes.AsSpan().StartsWith(Read(one)) && bytes.AsSpan(0,bytes.Length-10).SequenceEqual(Read(torn)),
            "known incomplete and single-step cases");
        string run="history-ui-"+Guid.NewGuid().ToString("N"),work=Path.Combine(scratch,run);
        Need(!Directory.Exists(work),"fresh output");
        Directory.CreateDirectory(work);
        Local(work);
        int step=int.Parse(number,CultureInfo.InvariantCulture);
        var request=new DriveRequest{Images=[image]};
        string copy=Path.Combine(work,"Selected.apfswork");
        void Untouched()=>Need(!Directory.EnumerateFiles(work).Any(),"no implicit save");

        static async Task Render(HistoryDialog view,string label,int width,int height)
        {
            var root=(FrameworkElement)view.Content;
            void Layout()
            {
                root.Measure(new Size(width,height));
                root.Arrange(new Rect(0,0,width,height));
                root.UpdateLayout();
            }
            Layout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            Need(!view.IsVisible && PresentationSource.FromVisual(root)==null &&
                view.Viewport.ScrollableWidth==0 && view.Viewport.ViewportHeight>=90,"detached "+label);
            foreach(var button in new[]{view.Earlier,view.Later,view.Save,view.Back})
            {
                if(button.Visibility!=Visibility.Visible || button==view.Save && view.Result!=null ||
                    (button==view.Earlier || button==view.Later) &&
                    (view.Paging.Visibility!=Visibility.Visible || view.Review.Visibility!=Visibility.Visible))continue;
                var at=button.TranslatePoint(new(),root);
                Need(button.Focusable && KeyboardNavigation.GetIsTabStop(button) && at.X>=0 &&
                    at.X+button.ActualWidth<=width+1 && at.Y>=0 && at.Y+button.ActualHeight<=height+1,
                    "reachable "+button.Name+" "+label);
            }
            await CenterSnap(view,"history-"+label);
        }

        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        ReconnectPlans(image,source,workSha);
        var center=new DriveCenter(new("Test","Offline",request),
            list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>[]);
        try
        {
            center.LocalChanges.IsChecked=true;
            center.SelectLog(source,true);
            Need(center.EarlierDialog()==null,"new workspace has no history action");
            center.SelectLog(source,false);
            Need(center.EarlierLog.Visibility==Visibility.Visible,"earlier versions available");
            var dialog=center.EarlierDialog()!;
            try
            {
                Need(!dialog.Save.IsEnabled,"no save before preview");
                await dialog.Preview();
                Need(dialog.Selection is {Generation:5,CurrentGeneration:6} &&
                    dialog.Boundary.Text=="Before the last change" && dialog.Rows.Items.Count==1 &&
                    dialog.Details.Text.Contains("Summer.bin") && dialog.Details.Text.Contains(workSha) &&
                    dialog.Earlier.IsEnabled && !dialog.Later.IsEnabled && dialog.Save.IsEnabled,"previous step");
                await Render(dialog,"en",608,512);
                Click(dialog.Earlier);
                await Until(()=>!dialog.Working,"step back");
                Need(dialog.Selection?.Generation==4 && dialog.Later.IsEnabled,"older action");
                Click(dialog.Later);
                await Until(()=>!dialog.Working,"step forward");
                Need(dialog.Selection?.Generation==5,"newer action");

                dialog.Jump.IsExpanded=true;
                foreach(string invalid in new[]{"","0","6","-1","5.0","9999999999999999999"})
                {
                    dialog.Number.Text=invalid;
                    Need(!dialog.Visit.IsEnabled && !dialog.Save.IsEnabled,"invalid step");
                    await dialog.SaveTo(copy);
                }
                dialog.Number.Text="3";
                Need(dialog.Visit.IsEnabled && !dialog.Save.IsEnabled,"review typed selection first");
                Click(dialog.Visit);
                await Until(()=>!dialog.Working,"jump");
                Need(dialog.Selection?.Generation==3 && dialog.Details.Text.Contains("Spring.bin") &&
                    !dialog.Jump.IsExpanded && dialog.Save.IsEnabled,"renamed item");
                dialog.Jump.IsExpanded=true;
                dialog.Number.Text="1";
                dialog.Jump.IsExpanded=false;
                Need(dialog.Save.IsEnabled && dialog.Number.Text=="3","discard unreviewed number");
                await dialog.Preview(1);
                Need(!dialog.Earlier.IsEnabled && dialog.Rows.Items.Count==0,"first step");
                await dialog.Preview(3);
                center.SelectLog(edits,false);
                await dialog.SaveTo(copy);
                Need(!dialog.Save.IsEnabled && dialog.Selection==null && dialog.Notice.Text==HistoryText.Changed,
                    "reject a changed parent selection");
            }
            finally{dialog.Close();}
            Untouched();
            var multiple=center.EarlierDialog()!;
            try
            {
                await multiple.Preview(step);
                Need(multiple.Rows.Items.Count==3 && multiple.Details.Text.Contains("稿 📷.bin"),"three changes");
                await Render(multiple,"examples",608,512);
                multiple.Jump.IsExpanded=true;
                multiple.More.IsExpanded=true;
                await Render(multiple,"small",444,321);
                multiple.Jump.IsExpanded=multiple.More.IsExpanded=false;
                await Render(multiple,"narrow",444,510);
                multiple.Jump.IsExpanded=true;
                multiple.Contrast(true);
                await Render(multiple,"contrast",594,512);
            }
            finally{multiple.Close();}
            center.SelectLog(source,false);
            var wrong=new HistoryDialog(request,new(image,source,new string('F',64)),()=>true);
            try
            {
                await wrong.Preview();
                Need(wrong.Notice.Text==HistoryText.Changed && !wrong.Save.IsEnabled && wrong.Selection==null,
                    "receipt mismatch");
            }
            finally{wrong.Close();}
            UiLanguage.Start(["--lang","zh"],CultureInfo.CurrentUICulture);
            foreach(var item in new[]{(one,HistoryText.None),(torn,HistoryText.Interrupted)})
            {
                var missing=new HistoryDialog(request,new(image,item.Item1),()=>true);
                try
                {
                    await missing.Preview();
                    Need(missing.Notice.Text==item.Item2 && missing.Selection==null && !missing.Save.IsEnabled,
                        "no history or interrupted");
                }
                finally{missing.Close();}
            }
            var save=center.EarlierDialog()!;
            try
            {
                var pending=save.Preview();
                Click(save.Back);
                await pending;
                Need(!save.Save.IsEnabled && save.Selection==null && save.Notice.Text==HistoryText.Cancelled,
                    "cancel clears selection");
                await save.Preview(3);
                Need(save.Selection?.Generation==3 && save.Save.IsEnabled && save.Boundary.Text.Contains("更改之前"),
                    "Chinese review");
                await Render(save,"zh",608,512);
                var expected=save.Selection!;
                Untouched();
                await save.SaveTo(copy);
                Need(save.Result==copy && save.SavedPath.Text==copy && !save.Save.IsEnabled && save.Boundary.Text=="副本已核对" &&
                    Hash(Read(copy))==expected.TargetSha256 && Read(copy).AsSpan().SequenceEqual(bytes.AsSpan(0,(int)expected.TargetBytes)),
                    "verified saved copy");
                await Render(save,"saved",608,512);
                await save.SaveTo(Path.Combine(work,"Extra.apfswork"));
                Need(Directory.GetFiles(work).Length==1,"cannot repeat from success view");
            }
            finally{save.Close();}
        }
        finally{center.Close();}
        Originals();
        await SparseImageDialogs(work,image,copy,Hash(Read(copy)));
        await WorkspaceCheckDialogs(work,image,source,one,workSha,step);
        Originals();
        // Same canonical starter and journal, with the file names that
        // identify a local drive. This route may only return a step to view.
        string local=Path.Combine(work,"Past.apfswork"),starter=LocalDrives.StarterPath(local);
        File.Copy(image,starter);
        File.Copy(source,local);
        string spare=Path.Combine(work,"NoCopy.apfswork");
        var files=Directory.GetFiles(work).Order().ToArray();
        var localRequest=LocalDrives.Connection(local);
        foreach(string lang in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
            bool matches=true;
            var localInput=new ImageInputs(starter,local,workSha,ClosedLocal:true);
            HistoryDialog Select()=>new(localRequest,localInput,()=>matches);
            var stale=Select();
            try
            {
                await stale.Preview(3);
                matches=false;
                Click(stale.Save);
                Need(stale.LocalStep==null && !stale.Save.IsEnabled && stale.Notice.Text==HistoryText.Changed,
                    "changed check cannot open a prior step");
            }
            finally{stale.Close();}
            matches=true;
            var back=Select();
            await back.Preview();
            Click(back.Back);
            Need(back.LocalStep==null && back.Result==null,"cancel does not open Explorer");
            var prior=Select();
            await prior.Preview();
            Need(prior.Selection?.Generation==5 && prior.Save.IsEnabled &&
                prior.Save.Content.ToString()==HistoryText.OpenReadOnly && prior.Cost.Text==HistoryText.InExplorer &&
                prior.Notice.Text==HistoryText.LocalCopy,"read-only history action instead of publication");
            await prior.SaveTo(spare);
            Need(!File.Exists(spare) && prior.Result==null && prior.LocalStep==null,"cannot save a partial pair");
            await prior.Preview(3);
            Need(prior.Details.Text.Contains("Spring.bin") && prior.Rows.Items.Count==1,"earlier name shown");
            await Render(prior,"local-"+lang,608,512);
            prior.Contrast(true);
            await Render(prior,"local-small-"+lang,450,367);
            Click(prior.Save);
            Need(prior.LocalStep==3 && prior.Result==null,"only the reviewed step was selected");
            using var session=LocalDrives.OpenEarlierReadOnly(local,workSha,prior.LocalStep!.Value);
            var tree=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            var entry=tree.Root.Children.Single().Children.Single();
            var expected=new byte[75009];
            new Random(73).NextBytes(expected);
            byte[] actual=new byte[expected.Length];
            tree.Read(entry,0,actual);
            Need(session.LocalPreviewGeneration==3 && entry.Name=="Spring.bin" && actual.SequenceEqual(expected),
                "selected step is the readable file before the rename and deletion");
        }
        Need(files.SequenceEqual(Directory.GetFiles(work).Order()) &&
            Hash(Read(starter))==imageSha && Hash(Read(local))==workSha,"no writes or generated check during previews");
        Originals();
        Console.WriteLine("PASS earlier versions, local read-only selection, cancellation and separate verified save");
    }
}
