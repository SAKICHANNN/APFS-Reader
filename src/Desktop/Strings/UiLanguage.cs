using System.Globalization;

namespace Apfs.Desktop;

// Pick UI text once, before WPF creates a window. Neither the storage
// protocol nor the locale used for numbers, filenames or receipts changes.
internal static class UiLanguage
{
    internal static bool English {get;private set;}

    internal static string[] Start(string[] args,CultureInfo system)
    {
        English=system.TwoLetterISOLanguageName!="zh";
        if(args is ["--lang","en" or "zh",..])
        {
            English=args[1]=="en";
            return args[2..];
        }
        // Let the ordinary input check reject incomplete and unknown options.
        return args;
    }
}
