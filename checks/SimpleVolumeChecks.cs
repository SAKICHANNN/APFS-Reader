using Apfs.Desktop;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task SimpleVolumeDialog(string run,int[] sizes,int[] pages,Func<int,long> capacity)
    {
        int calls=0;
        string path=Path.Combine(Root,"scratch","我的文件.apfs");
        var d=new NewVolumeDialog(null,capacity,(selected,mib)=>
        {
            Interlocked.Increment(ref calls);
            if(selected!=path || mib!=512)throw new InvalidOperationException("wrong preflight");
            throw new IOException("目标文件已存在，请更换名称。");
        },simple:true);
        try
        {
            var root=(FrameworkElement)d.Content;
            async Task Render(string name,bool shortScreen=false)
            {
                var size=shortScreen?new Size(412,314):new Size(596,600);
                void Layout()
                {
                    root.Measure(size);
                    root.Arrange(new Rect(size));
                    root.UpdateLayout();
                }
                Layout();
                if(shortScreen)d.Viewport.ScrollToEnd();else d.Viewport.ScrollToTop();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Layout();
                Need(!d.IsVisible && d.Viewport.ScrollableWidth==0 && d.Viewport.ViewportHeight>60,"offline simple layout");
                foreach(var control in new Control[]{d.FullPath,d.ChoosePath,d.Capacity,d.Letters,d.Confirm,
                            d.LabelInput,d.Apply,d.Back,d.SuggestSize,d.ExtraFiles})
                {
                    var p=control.TranslatePoint(new(),root);
                    Need(control.Focusable && KeyboardNavigation.GetIsTabStop(control) && control.ActualWidth>45 &&
                        p.X>=-1 && p.X+control.ActualWidth<=root.ActualWidth+1 &&
                        AutomationProperties.GetAutomationId(control).Length>0,"keyboard and automation "+control.Name);
                }
                if(shortScreen || d.RetainFiles.Visibility!=Visibility.Visible)
                {
                    var at=d.Confirm.TranslatePoint(new(),d.Viewport);
                    Need(at.Y>=0 && at.Y+d.Confirm.ActualHeight<=d.Viewport.ViewportHeight+1,"confirmation reachable");
                }
                await CenterSnap(d,Path.Combine(run,name));
            }
            Need(d.Destination=="" && d.Letters.SelectedIndex==0 && d.Capacity.SelectedIndex==5 &&
                d.RetainFiles.Visibility==Visibility.Collapsed && !d.Confirm.IsEnabled && !d.Apply.IsEnabled &&
                d.Limitations.Text.Contains("卸载并保存") && d.ConsentText.Text.Contains("唯一副本") &&
                !d.DestinationHint.Text.Contains("NTFS") && d.Apply.Content as string=="创建并打开","simple start");
            Need(d.DiskMode.Visibility==Visibility.Collapsed && !d.CreateDisk,"no disk geometry in Home");
            await Render("quick-empty");
            d.SetDestination(path);
            void Arm()
            {
                Need(d.Confirm.IsChecked==false && d.Confirm.IsEnabled && !d.Apply.IsEnabled,"new authorization needed");
                d.Confirm.IsChecked=true;
                Need(d.Apply.IsEnabled,"simple confirm");
            }
            Arm();
            for(int i=0;i<sizes.Length;i++)
            {
                d.Capacity.SelectedIndex=i;
                long bytes=(pages[i]-1)*4096L;
                Need(d.SizeHint.Text.Contains("使用副本")==(sizes[i]==65536),"large image caution only at its size");
                string choice=d.Capacity.SelectedItem!.ToString()!;
                var parts=choice.Split(' ');
                long factor=parts[1] switch{"KB"=>1024,"MB"=>1L<<20,"GB"=>1L<<30,_=>0};
                decimal shown=decimal.Parse(parts[0])*factor;
                Need(factor>0 && shown<=bytes && bytes-shown<factor/100m && d.SizeHint.Text.Contains("电脑至少") &&
                    !d.SizeHint.Text.Contains("字节") && !d.SizeHint.Text.Contains("工作区"),"usable file space "+choice);
                Arm();
            }
            d.Letters.SelectedIndex=-1;
            Need(!d.Confirm.IsEnabled && !d.Apply.IsEnabled,"never silently switch a missing letter");
            d.Letters.SelectedIndex=0;
            d.Capacity.SelectedIndex=5;
            Arm();
            await d.EstimateFiles(["one"],_=>80L<<20);
            Need(d.Capacity.SelectedIndex==5 && d.Estimate.Text.Contains("1 个文件") &&
                d.FullPath.Text==path && !d.Apply.IsEnabled && calls==0,"even a matching suggestion resets consent");
            Arm();
            await d.EstimateFiles(["one","two"],p=>p=="one"?1:throw new IOException());
            Need(d.Capacity.SelectedIndex==-1 && !d.Confirm.IsEnabled && !d.Apply.IsEnabled &&
                d.Estimate.Text.Contains("无法获取") && calls==0,"refuse incomplete measurement");
            d.Capacity.SelectedIndex=5;
            Arm();
            d.LabelInput.Text="摄影资料";
            Arm();
            await Render("quick-ready");
            Click(d.ExtraFiles);
            Need(d.RetainFiles.Visibility==Visibility.Visible && d.BasePath.Text==path+".base.apfs" &&
                d.WorkspacePath.Text==path+".apfswork" && d.Apply.IsEnabled && calls==0,"reveal exact retained paths");
            await Render("quick-detail",true);
            Click(d.ExtraFiles);
            d.ApplyContrast(true);
            await Render("quick-contrast");
            d.ApplyContrast(SystemParameters.HighContrast);
            d.LabelInput.Text="a/b";
            Need(!d.Apply.IsEnabled && !d.Confirm.IsEnabled && !d.StatusLine.Text.Contains("UTF-8"),"plain label hint");
            d.LabelInput.Text="摄影资料";
            Arm();
            Click(d.Apply);
            await Until(()=>d.Fields.IsEnabled && d.StatusLine.Visibility==Visibility.Visible,"simple refusal");
            Need(d.StatusLine.Text.Contains("已存在") && d.Destination=="" && d.Confirm.IsChecked==false &&
                !d.Apply.IsEnabled && calls==1 && d.DialogResult!=true,"no acceptance after failure");
            await Render("quick-error");
            Console.WriteLine($"PASS  simple local drive, {sizes.Length} usable capacities, consent reset, details and preflight refusal");
        }
        finally{d.Close();}
    }
}
