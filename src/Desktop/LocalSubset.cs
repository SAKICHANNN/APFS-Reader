using System.Windows;
using System.Windows.Controls;
using Apfs.Export;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class MainWindow
{
    async Task ChooseLocalSubset()
    {
        if(OverlayOpen || Local.Current is not {MayCopy:true} review || Reader?.Failed!=false)return;
        var plan=await ChooseLocalScope(review);
        if(plan==null || !review.MayCopy || closed || Reader?.Failed!=false || review!=Local.Current)return;
        var picker=new OpenFolderDialog
        {
            Title=$"另存到本地副本之外  ·  {plan.Files:N0} 个文件  ·  {Display.Size(plan.Bytes)}",
            Multiselect=false,AddToRecent=false,DereferenceLinks=false
        };
        if(picker.ShowDialog(this)!=true || !review.MayCopy || closed || Reader?.Failed!=false || review!=Local.Current)return;
        await ExecuteCopy(plan,picker.FolderName);
        Local.UpdateAvailability();
    }

    internal async Task<CopyPlan?> ChooseLocalScope(LocalReview review)
    {
        if(OverlayOpen || !review.MayCopy || Reader?.Failed!=false || review!=Local.Current)return null;
        var choices=review.Choices;
        List<UIElement> fields=[Body("从 APFS 另存所选类别的全部普通文件。当前搜索和筛选不限制范围。")];
        var options=new Dictionary<LocalSelection,CheckBox>();
        void Add(LocalSelection key,string title,LocalGroup group)
        {
            if(group.Files==0)return;
            var box=new CheckBox{Tag=key,Content=$"{title}     {group.Files:N0} 个文件  ·  {Display.Size(group.Bytes)}",
                VerticalContentAlignment=VerticalAlignment.Center,Foreground=Brush("#253E5D"),
                MinHeight=31,Padding=new(6,0,0,0)};
            options.Add(key,box);fields.Add(box);
        }
        Add(LocalSelection.Missing,"本地未找到",choices.Missing);
        Add(LocalSelection.Length,"大小不同",choices.Length);
        Add(LocalSelection.Content,"正文不同",choices.Content);
        var total=Caption("");
        fields.Add(total);
        if(review.Totals.Pending!=0)
            fields.Add(Body($"另有 {review.Totals.Pending:N0} 个文件还没核对正文，不会随本次另存。"));
        fields.Add(Body("不复制目录本身、受限项或本地文件。保存时会复读 APFS 并回读新副本，原有版本保持不变。"));
        var dialog=Ask("选择另存范围","\uE8C8",fields,[("cancel","取消"),("next","查看复制量")]);
        var next=(Button)ModalButtons.Children[1];
        LocalSelection selected=LocalSelection.None;
        void Recount()
        {
            selected=LocalSelection.None;
            foreach(var pair in options)if(pair.Value.IsChecked==true)selected|=pair.Key;
            var summary=choices.Count(selected);
            next.IsEnabled=summary.Files>0;
            total.Text=summary.Files==0?"请勾选要另存的类别":$"已选 {summary.Files:N0} 个文件，正文共 {Display.Size(summary.Bytes)}";
        }
        foreach(var box in options.Values)
        {
            box.Checked+=(_,_)=>Recount();
            box.Unchecked+=(_,_)=>Recount();
        }
        Recount();
        bool Active()=>!closed && Reader?.Failed==false && review.MayCopy && review==Local.Current;
        if(await dialog!="next" || selected==LocalSelection.None || !Active())return null;
        var pair=await Work("统计另存范围","正在检查文件与附加数据。",(ct,_)=>Task.Run(()=>
        {
            var plan=review.PlanCopy(selected,cancel:ct);
            var more=plan.OptionalAttributes==0?null:review.PlanCopy(selected,true,ct);
            return (plan,more);
        },ct));
        if(!Active())return null;
        var amount=Caption("");
        var p=pair.plan;
        List<UIElement> summaryFields=[
            Body("仅新建一个独立批次。请选择原本地副本文件夹之外的位置。"),amount,
            Facts(("APFS 卷",IndexPathText.Display(review.Catalog.Volume.Name)),("文件范围",IndexPathText.Display(review.Source.Path)),
                ("选中文件",$"{p.Files:N0} 个"),("资源分支",$"{p.ResourceForks:N0} 项，随文件另存"))];
        if(pair.more!=null)
        {
            var extras=new CheckBox{Content=$"另存其余 {p.OptionalAttributes:N0} 项 Mac 扩展属性",
                Margin=new(0,5,0,7),VerticalContentAlignment=VerticalAlignment.Center};
            summaryFields.Add(extras);
            summaryFields.Add(Body("扩展属性可能包含个人信息。"));
            extras.Checked+=(_,_)=>Use(pair.more);
            extras.Unchecked+=(_,_)=>Use(pair.plan);
        }
        void Use(CopyPlan choice)
        {
            p=choice;
            amount.Text=$"预计保存 {Display.Size(p.Bytes)}，从 APFS 读取 {Display.Size(2m*p.Bytes)}，另需记录空间。"+
                (p.IdentityWarnings>0?$"其中 {p.IdentityWarnings:N0} 项需另行核对名称与归属。":"");
        }
        Use(p);
        if(review.Limited)
        {
            summaryFields.Insert(0,Body(review.Catalog.Historical?"历史版本的数据块可能已被复用。":"仅能另存受限来源中的可读文件。"));
            summaryFields.Add(Body(Display.Risk(review.Catalog)));
        }
        summaryFields.Add(Body("这次另存不会补回本地原目录，也不能判定哪个版本正确。请保留两份。"));
        return await Ask("从 APFS 另存副本","\uE8C8",summaryFields,
            [("cancel","取消"),("choose","选择目标文件夹")],review.Limited)=="choose" && Active()?p:null;
    }
}
