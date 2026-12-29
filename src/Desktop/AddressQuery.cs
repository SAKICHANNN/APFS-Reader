using Apfs.Export;
using Apfs.Reader;
using System.Windows;
using System.Windows.Controls;

namespace Apfs.Desktop;

internal readonly record struct AddressHit<T>(T? Item,bool Ambiguous=false,string? Problem=null) where T:class;

// A typed path is less trustworthy than an existing row reference. Only
// interpret it in the captured listing. No Path.GetFullPath or host lookup.
internal sealed class AddressQuery
{
    internal const string Notice="路径有歧义，已按完整显示路径定位。请核对原始路径和对象编号。";
    internal const string Conflict="路径可能对应不同原件。请从列表复制以反斜杠开头的完整显示路径，保留大小写。";
    internal const string Escaped="转义文字仅供查看，不能用于定位。请从列表选择项目。";

    static bool WellFormed(string path)
    {
        if(path.Length is 0 or >32000)return false;
        for(int i=0;i<path.Length;i++)
        {
            if(char.IsSurrogate(path[i]))
            {
                if(!char.IsSurrogatePair(path,i))return false;
                i++;
            }
        }
        return true;
    }

    // The selected catalog row already supplies its exact absolute path.
    // An Auto collision can still highlight that exact row in Resolve.
    internal static bool CanCopy(string path)=>WellFormed(path) && !IndexPathText.DisplayOnly(path);

    internal static AddressHit<T> Resolve<T>(string path,Func<PathMode,T?> lookup,Func<T,string> virtualPath,
        CancellationToken cancel) where T:class
    {
        cancel.ThrowIfCancellationRequested();
        if(!WellFormed(path))return default;
        if(IndexPathText.DisplayOnly(path))return new(null,Problem:Escaped);
        try{return new(lookup(PathMode.Auto));}
        catch(ArgumentException)
        {
            // Auto rejects ambiguous ancestors as well as ambiguous leaves.
            // Never try the original-name namespace, change separators, fold
            // case or normalize the text in the explicit display-path check.
            cancel.ThrowIfCancellationRequested();
            if(path[0]=='\\' && lookup(PathMode.Virtual) is {} exact && virtualPath(exact)==path)
                return new(exact,true);
            return new(null,Problem:Conflict);
        }
    }

    CancellationTokenSource? pending;
    internal void Cancel()=>pending?.Cancel();

    // Called on the dispatcher. An edit invalidates the request even when the
    // previous spelling is restored before the worker returns.
    internal async Task Run<T>(TextBox editor,Func<CancellationToken,T> lookup,Func<bool> active,
        Func<T,Task> commit,Action<string> report,CancellationToken lifetime=default)
    {
        Cancel();
        using var request=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        pending=request;
        var token=request.Token;
        void Edit(object sender,TextChangedEventArgs e)=>request.Cancel();
        void Changed(object sender,DependencyPropertyChangedEventArgs e)=>request.Cancel();
        bool Current()=>pending==request && !token.IsCancellationRequested && editor.IsVisible && editor.IsEnabled && active();

        editor.TextChanged+=Edit;
        editor.IsVisibleChanged+=Changed;
        editor.IsEnabledChanged+=Changed;
        T result;
        try
        {
            // Publish Pending / PendingListing before even a fast path can
            // start a nested navigation and replace it with the listing task.
            await Task.Yield();
            if(!Current())return;
            result=await Task.Run(()=>lookup(token),token);
            if(!Current())return;
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
        catch(Exception ex){if(Current())report(Display.Error(ex));return;}
        finally
        {
            editor.TextChanged-=Edit;
            editor.IsVisibleChanged-=Changed;
            editor.IsEnabledChanged-=Changed;
            if(pending==request)pending=null;
        }
        await commit(result);
    }
}
