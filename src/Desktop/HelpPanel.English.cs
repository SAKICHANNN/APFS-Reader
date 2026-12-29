using System.Windows.Automation;
using System.Windows.Controls;

namespace Apfs.Desktop;

public partial class HelpPanel
{
    void EnglishTopics(TextBlock credit)
    {
        AutomationProperties.SetName(this,BrowserText.Help);
        AutomationProperties.SetName(Topics,"Help topics");
        AutomationProperties.SetHelpText(Topics,"Left and Right switch topics. Up and Down scroll. Esc closes help.");
        string[] names=["Start","Explorer","Copies","Questions","Shortcuts"];
        for(int i=0;i<names.Length;i++)((TabItem)Topics.Items[i]).Header=names[i];

        Notice(Start,"Cancel any offer from Windows to initialize or format the Mac disk. Keep other apps from modifying or repairing it while you read.");
        Step(1,"Choose your source","To try the app, choose Preview demo on Home. For a disk, compare the model, size and partition in the device details. Other programs may still be able to write through an existing letter.");
        Step(2,"Open the volume","Physical access uses a read-only helper. Windows asks for administrator approval for Apfs.Bridge.exe. The preview is unsigned. Continue only if you trust this program and its location. A local image needs no elevation.");
        Step(3,"Use File Explorer","Choose Open as folder for a temporary read-only folder, or select a free letter and choose Mount. Both need WinFsp. You can also browse and make verified copies here without mounting.");
        Step(4,"Finish before unplugging","Wait for copying to finish and close open files. Disconnect the mount and close the source. Disconnect only leaves the source open. Use Safely Remove Hardware in Windows before unplugging.");

        Section(Explorer,"Open a folder without a letter","Choose Open as folder, or As folder in a small window. Select Open in Explorer. Keep this window open while copying. Open folder returns to the same location. Disconnect removes the temporary folder. Files you saved elsewhere stay there.");
        Section(Explorer,"Keep a drive available","Connect through Drives for a background mount. Return there to disconnect it before signing out or unplugging. Closing the manager leaves background drives running.");
        Section(Explorer,"Edit in Windows apps","For the demo or a supported image, choose Edit locally and create a workspace on a fixed NTFS drive. Changes go to that file. Keep the original image and the workspace together. A compacted copy still needs its source.");
        Section(Explorer,"Copy files","Copy to another disk. Copied files can retain the read-only attribute. Save a working copy to edit them. Explorer does not create a verification report.");
        Section(Explorer,"Locate a file","Select one item and press Ctrl+Enter. Explorer selects it without opening it. For links, names under review or very long paths, view details here instead.");
        Section(Explorer,"Copy paths","Ctrl+Shift+C copies full Windows paths, one per line. Only the current volume is used in a comparison. Paths expire on disconnect. Ctrl+C copies paths inside the volume without a mount.");
        Notice(Explorer,"An unreadable item, a renamed entry or an ambiguous path can block the whole selection. Select escaped paths from the list instead of pasting them into the address bar.");
        Section(Explorer,"Keep Mac resource forks","Expand Mac file options for a folder or use the settings button for a letter. AFP_Resource can expose separate forks on uncompressed regular files. Copy tools and destinations may drop them. Use Verified copy to keep them separately.");
        Section(Explorer,"Check the preview","For a trusted JPEG or MP4 on a single volume, request a fresh thumbnail from the file menu. Windows may cache it after disconnecting. Existing Explorer windows may keep an older thumbnail.");
        Section(Explorer,"Check activity","Activity shows blocked reads and errors. Previews, caching and retries affect the counts. Check that Explorer has finished and review any further activity before disconnecting.");

        Section(Copies,"Make a verified copy","Select files or folders and choose Verified copy to… on another disk. The app compares SHA-256 from two source reads and a read of the destination. Separate resource forks are saved as extra data. You can include other readable attributes.");
        Section(Copies,"Check names","Use the Names and IDs filter across the volume. Conflicting paths can block access. Check other notices in Details even if file contents match.");
        Section(Copies,"Compare files already on your PC","Choose the originals and Compare with local copy…. For a folder, matching uses Windows display paths and skips extra local files and Mac metadata. Preserve both copies if they differ.");
        Section(Copies,"Check a saved batch","Use Verify copies and select the saved batch record. A separately kept digest can identify a changed record. Reports and extended attributes can contain personal data.");
        Section(Copies,"Copy missing files","Reopen the same volume version and select the original items. Compare against the earlier batch. Save missing or different files to a new batch and keep both.");
        Section(Copies,"Use a trusted list","Hash list matches original paths. The first pass checks names without reading file contents. Independent leads for missing entries stay outside the volume listing.");
        Section(Copies,"Check several batches","Use Ctrl+Shift+V and choose batches from the same volume version. Check records first. Review each path to see which copies matched, differed or were never read. Save the report before closing.");
        Notice(Copies,"A match applies to the bytes compared. To verify an earlier original, compare against an independent original or a trusted earlier digest.");

        Section(Questions,"Why is Mount unavailable?","Check the cable and partition, then scan again. Stop if a disk makes unusual noises or keeps disconnecting. Mounting needs WinFsp 2.x with its .NET component. With no letter available, use Open as folder on a local NTFS profile. Check components tests the app without checking your disk.");
        Section(Questions,"Which volumes can I open?","Use a supported unencrypted APFS data volume. Select every part of a segmented DMG together. Encrypted volumes and DMGs, Fusion containers and sealed system volumes are unsupported.");
        Section(Questions,"Did Windows just wake up?","A physical session stops on sleep or resume notifications. Check the device, partition and version before reopening it. Keep the device connected until its helper has stopped.");
        Section(Questions,"Where is my file?","The default search covers one folder. Ctrl+Shift+F searches the volume. Locate one result in its folder and press Alt+Left to return to the search. Offline catalogs support this too.");
        Section(Questions,"Can I see Finder tags?","Open Details and look for the tag option on items with a matching attribute. The app compares tag names and colors twice. Check file contents separately.");
        Section(Questions,"Does each name mean another copy?","Several paths can lead to one file. Inspect its other names in Details. The link count in Explorer alone cannot establish how many independent copies you have.");
        Section(Questions,"Can I search after disconnecting?","Save an offline catalog from volume information. Open the .apfsindex file with Ctrl+Shift+I. It contains names and metadata, which can be private, without file contents.");
        Section(Questions,"How do I compare versions?","Disconnect first. Press Ctrl+Shift+D for checkpoints or snapshots. Open a result to locate it. Matching metadata cannot verify content. Older blocks may have been reused. For a side-by-side mount, choose two letters. Both disconnect together.");
        Section(Questions,"Can I check free space?","Before mounting, open the space review in volume information. The bounded check stops at its memory limit. Review conflicts separately. Reopening or switching volumes requires a new check.");
        Section(Questions,"How do I verify an image?","Disconnect the mount. Use volume information to hash stored data and logical sectors. Missing sparse bands can read as zeroes. Compare with a trusted digest.");
        Section(Questions,"APFS Reader  "+typeof(App).Assembly.GetName().Version?.ToString(3)+"   ·   Windows x64",
            "See User-Guide.txt in the portable folder for format limits and command-line examples.");
        Questions.Children.Add(credit);
        Questions.Children.Add(Paragraph("LZFSE / LZVN decoder © Apple Inc. See LICENSE-lzfse.txt."));

        ShortcutGroup("Find and browse",("Ctrl+F","Search the current scope"),("Ctrl+Shift+F","Search the volume"),
            ("Ctrl+L","Enter a path"),("Ctrl+C","Copy paths inside the volume"),
            ("Ctrl+Shift+C","Copy Windows paths for the current mount"),("Ctrl+Enter","Select the item in Explorer"),
            ("Alt+← / →","Back or forward"),("Alt+↑","Parent folder"),("Alt+Enter","Item details"));
        ShortcutGroup("Open and save",("Ctrl+O","Open an image or all parts of a segmented DMG"),
            ("Ctrl+Shift+O","Choose a sparse bundle"),("Ctrl+Shift+S","Save an offline catalog"),("Ctrl+Shift+I","Open a catalog"));
        ShortcutGroup("Compare",("Ctrl+Shift+V","Verify copies"),("Ctrl+Shift+L","Compare a local copy"),
            ("Ctrl+Shift+H","Check a hash list"),("Ctrl+Shift+D","Compare versions"));
        ShortcutGroup("App and help",("F5","Refresh devices"),("F1","Open help"),("← / →","Switch help topics"),
            ("↑ / ↓ or PgUp / PgDn","Scroll through help"),("Esc","Clear search, return or close a dialog"));
    }
}
