<p align="center">
  <img src="docs/assets/overview.svg" width="960" alt="APFS Reader. A Mac volume shared with Windows File Explorer. Edits stay on the PC." />
</p>

# APFS Reader

Open an APFS volume as a Windows drive letter. Browse folders in File Explorer, copy files to your PC, and check the bytes you saved. For supported sources you can edit files in Windows apps while keeping the original disk read-only.

[Get started](#try-it-without-a-disk) · [User guide](docs/User-Guide.txt) · [How it works](docs/Architecture.md) · [Contribute](CONTRIBUTING.md)

> [!IMPORTANT]
> **Physical APFS disks stay read-only.** All edits use separate local storage. If Windows offers to initialize or format a Mac disk, cancel. Other drivers can still write to that disk. Keep an independent backup of important files.

## Choose how you work

| I want to… | Start here | Where changes go |
| --- | --- | --- |
| Browse in File Explorer | Open a supported volume and choose **Open as folder** for read-only access without a drive letter. | The folder disappears when you disconnect. Files you copy out stay where you saved them. |
| Use a drive letter | Select a free letter and choose **Mount**. | A read-only drive appears in This PC. |
| Verify a copy | Use verified copy in the app. It reads the source twice and reads back the destination. | A new batch holds the exported files and a verification record. |
| Edit in a Windows app | Open a supported source with a local workspace. Save and rename files from Explorer. | Your PC keeps a separate `.apfswork` file. Keep it with the matching source and receipts. |
| Continue editing a Mac disk on this PC | In the same Home window, choose **Edit locally**, then **Read disk** and select the volume. Choose **Resume last edits** if offered. | Review the changes file before opening. Keep a separate device receipt for your next session. |
| Find an earlier edit | In Advanced, open a supported image workspace and select [Earlier versions](docs/Architecture.md#earlier-workspace-versions). | Save the selected step to a new `.apfswork` file. The original stays intact. |
| Start with an empty drive | Choose **New drive** on Home for up to 32,768 items within 32 GiB. **Estimate from files** checks names, sizes and the minimum space needed on your PC. Copy files in Explorer and disconnect in the same window. | Keep `.starter.apfs` and `.apfswork` together. Save a check on this PC or separately, then choose **Resume drive**. |
| Find an earlier edit from a Mac disk | Resume the local edits with the original disk and matching device receipt. Choose **Earlier versions** and **Check disk**. | Save a separate workspace and choose the copy before opening it in Explorer. The original edits stay in place. |
| Recover a deleted file | Drop the `.apfswork` file onto Home. Select the latest saved check, choose **Earlier versions** and open a step before the deletion. | Copy the file out in Explorer. The current version stays in place. |
| Copy a current file | Choose **Preview files read-only** with the latest saved check. | Copy files out without exporting the entire image. A preview without a check may show an older version. |
| Share a standalone image | Save a copy of a local drive, or choose a fixed size when creating it. Switch back to a growing drive if the fixed image needs too much space. | A separate APFS image on your PC. Verify it before sharing. |
| Search after unplugging | Save an offline catalog before disconnecting. | A local `.apfsindex` stores names and metadata. It cannot restore file contents. |

For a large video, use **Estimate from files** when creating a fixed-size
drive. The experimental 64 GiB image fits one file up to 10.54 GiB and
needs at least 75.47 GiB free on the PC. The extra space covers earlier
versions and verification. Use copies and keep your originals. See the
[exact limits and test coverage](docs/Architecture.md#large-files-across-checkpoints).

If another tool needs a partition table, choose **Include partition table
(.img)** in the advanced drive setup. It adds 2 MiB and has the same
file limits as a plain APFS image. The 4, 16 and 64 GiB disk options are
experimental. Keep the receipt for the entire image.

### Open as a folder

In the volume browser, choose **Open as folder** (**As folder** on
narrow screens), then **Open in Explorer**. You can browse and copy the
whole volume. Keep the window open until copying finishes. Choose
**Open folder** to return to the same view or **Disconnect** to remove
the temporary folder. Previously copied paths expire on disconnect.

This option needs WinFsp and a writable local NTFS folder for your
Windows profile's application data. APFS Reader selects a new name
automatically. It will never reuse an existing folder or fall back to
a drive letter. For older apps with short path limits, choose a letter
instead. Use **Verified copy** for a record of what you copied.

## Try it without a disk

This is a **source distribution** for x64 Windows. Drive management, setup, file navigation and command help use English or Simplified Chinese based on your Windows display language. Some detailed dialogs and diagnostics still use Chinese. See the [guide](docs/User-Guide.txt) for shortcuts and the names of key controls.

1. Install [Git](https://git-scm.com/downloads/win), [Python 3.11 or newer](https://www.python.org/downloads/windows/), the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), [Visual Studio Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/) with the x64 C++ tools and Windows SDK, and [WinFsp 2.x](https://github.com/winfsp/winfsp/releases) with its .NET interface.
2. Open a regular PowerShell window in a local NTFS folder. Run the following commands. The first build downloads pinned decoder sources and restores the projects. It uses generated data and does not assign a drive letter.

```powershell
git clone https://github.com/SAKICHANNN/APFS-Reader.git
cd APFS-Reader
python -I -B -X utf8 tools/verify.py build --fetch
```

3. After `PASS build`, try the included four-megabyte demo. These commands check the installation, read a directory and show its metadata without accessing a physical APFS disk.

```powershell
$cli = ".\src\Cli\bin\Release\net10.0-windows\apfs.exe"
& $cli help start --lang en
& $cli check --json
& $cli tree --demo --json
& $cli stat --demo --json
```

   Use `& $cli help copy --lang en` for a single command or `& $cli help --lang en` for the full reference. Replace `en` with `zh` for Chinese.

4. Start the desktop demo without scanning devices or assigning a drive letter. Press **F1** for help.

```powershell
.\src\Desktop\bin\Release\net10.0-windows\APFSReader.exe --demo
```

Start the app without arguments to open Home. Use `APFSReader.exe --lang en` for English or `--lang zh` for Chinese.

- **Preview demo** (预览示例) opens the sample in the app. No drive letter or device scan is needed.
- **Mount demo** (挂载示例盘) assigns a free letter and opens the read-only sample in Explorer. Close your files and unmount it in APFS Reader when finished. Closing the manager alone leaves the drive available.

### Build a portable preview

For a self-contained folder and ZIP, run `python -I -B -X utf8 tools/verify.py build --fetch --preview first` in a clean checkout. Find the result in `artifacts\previews\first`. The preview checks both launchers against the included sample without mounting a drive. It is unsigned and skips live Windows drive tests. [Preview checks and limitations](CONTRIBUTING.md#portable-preview)

In File Explorer, **Local edits** identifies a drive that keeps changes on your PC. **Writable** identifies an app-created volume. Labels include the source volume name where it fits. Check the drive letter in APFS Reader if two names look alike.

## What can I open?

- **Disks** — Supported unencrypted APFS data volumes on GPT disks. The physical reader uses a separate elevated helper. Review the selected device and partition before approving it.
- **Images** — Supported raw images, DMG files including complete segment sets, sparse images and sparse bundles. Container support varies by layout and compression.
- **History** — Browse available checkpoints and snapshots, compare two views and verify individual files. A historical name can outlive its data blocks.

Encrypted volumes, encrypted DMGs, Fusion containers and sealed system volumes are outside the supported set. The native image writer has a narrower format and capacity range than the reader. It cannot update an arbitrary Mac disk. See [storage boundaries](docs/Architecture.md#storage-boundaries) before relying on a workspace or a new image.

### Edit a private APFS copy in Explorer

In the desktop app, choose **Edit a copy**. Select a **test image**
(`.apfs` or a supported `.img`). The app suggests a new name with the
same extension. Use fixed local NTFS. Check the folders, volume
name and space estimates. Select a free letter and choose **Open copy**.
When finished, close your files and choose **Disconnect and save**.
Keep the original image and the changes file together. Save the
workspace check separately if you need to replay the edits later.

From the command line, start with this check. It creates no files
and takes no drive letter.

```powershell
apfs edit-drive --image X:\Lab\original.apfs --to X:\Lab\edited.apfs --preview
```

Replace the example paths with absolute paths on your PC. Check the
volume name and both space estimates. To open the copy, replace
`--preview` with `--drive T` using an available letter. You can add
`--expected SHA256` to either command with the full original digest.
Close your files, then use the exact `apfs detach` command printed by
the app. The final filename appears only after successful verification.
Keep the original and the journal next to the new file for recovery.

For a [supported GPT disk image](docs/Architecture.md#saving-a-gpt-disk-copy),
keep `.img` for both filenames. Preview the copy first.
Use the SHA-256 of the **whole file** with `--expected`. The partition
check is separate. A new disk and partition ID help Windows tell the
copies apart. The two versions still share their APFS identifiers.

```powershell
apfs edit-drive --image X:\Lab\original.img --to X:\Lab\edited.img --preview
```

For a partition of 192 MiB or more, choose an uncompressed, unencrypted
NTFS folder. The journal in this example is `edited.img.apfswork`.

This experimental path supports [some flat APFS images](docs/Architecture.md#saving-a-private-revision-of-a-flat-image)
from 4 MiB to 64 GiB, including sizes between whole GiB. Above 512 MiB, choose
an uncompressed, unencrypted NTFS folder. Empty areas can save space.
Moving the copy elsewhere may require its full size. The local space
estimate includes room for the journal and some growth during edits.
The app shows how much you can write now. The total limit leaves room
to recover all edits from the original and journal. Changing the same
data twice can take less space than adding new data.

| APFS capacity | Between saves | Total changes |
| --- | ---: | ---: |
| Below 1 GiB | 128 MiB | 256 MiB |
| 1 GiB to under 4 GiB | 256 MiB | 512 MiB |
| 4 GiB to under 16 GiB | 512 MiB | 1 GiB |
| 16 GiB to 64 GiB | 2 GiB | 4 GiB |

These are upper limits. Names, metadata and space left in the image also count.
Files keep supported Finder tags when you edit or rename them or
change Windows indexing settings. If your app saves by replacing a
tagged file, use **Save As** with a new name. Some entries stay read-only.

**Open one image at a time.** The copy
shares the original APFS identifiers and may contain deleted data.
Physical drives remain read-only. The worker and file operations have
been tested without a live Explorer mount.

### Save a private copy with the original volume identity

In a source build, open **Save as APFS image** for a disconnected image
workspace and choose **Keep the original volume and its history**. Use
the saved check from disconnect and pick a new filename. Both originals
stay unchanged. **The copy may still contain deleted files.** Keep it private.

This option and `apfs save-image --preserve-volume` support a
[limited set of flat images from 4 MiB to 64 GiB](docs/Architecture.md#saving-a-private-revision-of-a-flat-image).
The total change limits above apply when rebuilding a copy from its
journal. The writer counts 4 KiB pages that differ from the original
across the entire session.
Above 512 MiB, choose an uncompressed, unencrypted NTFS folder. Empty
ranges can save space here. Copying the result elsewhere may use its full size.

For a [supported disk image](docs/Architecture.md#saving-a-gpt-disk-copy),
select the original `.img` and its existing changes file in advanced setup.
Choose **Save disk image**, use the saved check and pick a new `.img`
filename. The app keeps the partition size and verifies the entire disk
file. On the command line, use `.img` for both files and include
`--preserve-volume`. For partitions of 192 MiB or more, choose an
uncompressed, unencrypted NTFS folder. New disk and partition IDs
keep the two files distinct. They share the APFS identifiers, so open
one version at a time.

### Interrupted before you saved the check?

Keep the original image, the `.apfswork` file and any unfinished copy.
If you have a check from disconnect, use it. If none was saved, choose
**Preview recovery**. For a flat `.apfs` image, first select **Keep the
original volume and its history**.
The app shows how many files it found and how much space the copy needs.
Choose a new name, acknowledge that **the edits may be out of date** and
select **Save for review**. Inspect the copy before relying on it.
[Recovery details and command-line steps](docs/Architecture.md#recovery-without-a-disconnect-check)

## What does a match prove?

A matching SHA-256 shows that the bytes compared in that operation agreed. It cannot prove the source was complete before you started. Check the report for skipped paths, naming conflicts and missing streams. Compare against an independent original or a trusted digest when you have one. Keep both versions when they differ.

## Development

[Build and test](CONTRIBUTING.md) · [Independent APFS readback](CONTRIBUTING.md#independent-apfs-readback) · [Report a problem safely](SECURITY.md) · [Third-party notices](THIRD_PARTY_NOTICES.md)

The project provides a Windows user-mode file system built on **WinFsp**. The APFS parser, file operations, copy verification and Windows app are developed in this repository.

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos

<https://github.com/winfsp/winfsp>

Original project code is distributed under the [GNU General Public License version 3 only](LICENSE) (`GPL-3.0-only`). This independent project is unaffiliated with Apple Inc.
