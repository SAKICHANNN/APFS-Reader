# How APFS Reader works

A Windows app can reach APFS Reader through a normal drive letter. Explorer
and other programs send file requests through WinFsp. The user-mode host
resolves paths and serves reads from a selected view of the volume. Mounting
does not convert the source to a Windows file system.

```text
 File Explorer or a Windows app                APFS Reader desktop or CLI
              |                                               |
       WinFsp drive letter                             session controls
              |                                               |
              +----------------- Windows host ----------------+
                                     |
                   +-----------------+------------------+
                   |                                    |
           selected APFS view                  optional local changes
                   |                                    |
         +---------+----------+                workspace or new image
         |                    |
    image reader      read-only disk helper
```

## Storage boundaries

| Selection | What Windows sees | What to retain |
| --- | --- | --- |
| Read-only mount | The selected APFS volume, checkpoint or snapshot | The source, including all segments or bundle members |
| Local workspace | A writable view of a supported base, with changes stored separately | The unchanged source, the change file and the matching receipts |
| Indexed device workspace | Local edits over a verified view of a physical partition | The original device, partition index, workspace and device receipt |
| New writable volume | A new file-backed APFS volume with a constrained feature set | The resulting image and saved receipt. Preserve prior versions when continuing an image |
| Verified export | A directory holding the requested files, additional data and an audit record | The whole batch, the digest stored separately and an independent original |

The disk helper reads the selected physical range. It has no general file
writer, formatting operation or mechanism for applying a workspace to the
physical source. A read-only handle here cannot stop another application or
driver from changing the disk.

A writable workspace requires a supported current view and a local NTFS
destination. Applications can create, edit, rename and delete files in that
view. Keep the base available even after compacting a workspace. When a
source and its receipt differ, retain both and investigate before continuing.

The new-volume writer owns the layout of images it creates. It uses a
restricted set of sizes and operations. Space for metadata, earlier versions,
buffers and local staging matters. A 16 GiB image does not fit a 16 GiB
file. See [size selection](../src/Reader/NativeVolumes.cs) and
[workspace operations](../src/Mount/WorkspaceData.cs). Larger experimental
layouts in tests do not establish Windows or macOS compatibility.

For a new flat image, `NativeVolumes.MinimumImageMiB` compares the offered
sizes with the same 4 KiB accounting used for edits. Each file is rounded
up separately. Each name, including an empty file or folder, costs one
additional page. At most 1,536 entries are allowed. The 16 GiB layout has
690,249 pages in this budget. One file can therefore hold 2,827,255,808
bytes. Creating it requires at least 20,404,035,584 free bytes on the host.
A size estimate cannot reserve space or validate names and file attributes.
The host preflight and the per-operation admission checks still apply.

### Temporary folder placement

The placement check derives a single unused, randomly named child of
the user's local application data folder. It pins the parent chain on
a fixed NTFS volume, checks exact names and requests
[permission to add a subdirectory](https://learn.microsoft.com/en-us/windows/win32/fileio/file-access-rights-constants)
on the held parent. No test file or directory is created. The check
rejects redirected parents, placeholders, case-sensitive destinations
and a conflicting child, including an empty directory.

The placement object can only release its own parent handles. Creation
and removal of the child belong to
[WinFsp's directory mount implementation](https://github.com/winfsp/winfsp/blob/ada6de157df4fa99f5a866b6ac7af66918d6d838/src/dll/mount.c#L439-L537).
There is no cleanup operation by pathname. Run `folder-location` in the
test executable to check placement and late name conflicts without
starting WinFsp.

The identity check opens the junction itself before requesting a handle
to the mounted root. Both names in the
[reparse buffer](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_reparse_data_buffer)
must agree on one local
[WinFsp volume](https://github.com/winfsp/winfsp/blob/ada6de157df4fa99f5a866b6ac7af66918d6d838/src/sys/volume.c#L303-L312).
The root handle must report the expected serial, read-only APFS file
system, stream policy and catalog root ID. The check reads the junction
again through its handle and by name. Later checks can compare the
parent volume, junction ID and target with the first observation.
Run `folder-identity` for offline tests of malformed records, ordinary
directories and volume identity changes.

A single read-only host can take a pinned folder instead of a drive
letter. It asks for a fresh vacancy check immediately before starting
WinFsp. The check for Explorer selections includes the complete local
prefix. An identity failure makes the host unavailable before waiting
for Windows to disconnect. If stopping fails, the parent handles remain
pinned for the next attempt. The `folder-host` test uses a simulated
host, including a stalled stop and a retry. All three folder checks
run as part of the offline build.

The session checks that a catalog is active and requires the same risk
acknowledgement as it would for a drive letter. The folder cannot be
combined with a comparison mount. It participates in the same session
lock, source invalidation and disconnect notifications. A rejected folder
request does not allocate a letter. See the [one-mount Windows test](../CONTRIBUTING.md#windows-file-operations-without-drive-letters).

### Starting a local drive

`LocalDrives.Create` takes a new workspace path such as
`Studio.apfswork`. It creates `Studio.starter.apfs` beside it.
The starter is a 4 MiB empty APFS image. The workspace initially holds
a 4 KiB header bound to that exact image and Windows directory view.
**Keep both files together.** The starter alone has none of your edits.

Both names must be free in a local NTFS folder. The writer publishes
the starter, reopens it, checks the complete contents and verifies
the new workspace before publishing its name. There is no atomic
two-file rename. An interrupted attempt may leave an empty starter
or a `.partial` file. Choose a new name to retry. The initial workspace
digest is for the first connection only. Retain the updated check on
each clean disconnect.

Use `LocalDrives.Connection` with
`DriveController.ReopenImageWorkspaceAsync` and the saved digest.
The manager and worker must both select the local drive mode. The worker
confirms the exact starter layout, validates the journal and checks the
replayed directory against the export rules before attaching to WinFsp.

The Windows drive has a **32 GiB logical budget** including one 4 KiB
page per file or folder and each file's length rounded up to a page.
A single file in the root can use 32 GiB minus 4 KiB. The directory
allows up to 32,768 entries with up to 32 levels and 240 UTF-16 code
units per name. This matches the longest component that survives an
APFS round trip without a Windows alias. Fixed transaction volumes keep
their 120-unit limit and their existing per-item space allowance. The manager and Windows both report
the minimum of the logical space, the usable local journal space and
the data described by the remaining manifest space. Many long names
can make that last constraint significant. Earlier edits use additional
space on the PC. Export also requires space for a separate file.

Call `LocalDrives.CheckSpace` to get the caller's NTFS allowance and
the estimated free space shown by a new Windows drive. Both unused
names, the folder identity and its ability to accept files are checked
through one pinned path. The estimate accounts for journal framing,
the empty pair and the logical limit. A shortfall returns zero usable
bytes. No test file is created and no space is reserved.

Creation checks for at least 166 MiB plus 21 pages of 4 KiB each.
This covers the 4 MiB starter, journal header, one empty file commit,
a framed 64 KiB write, a final publication unit and the live writer’s
34 MiB snapshot allowance and 128 MiB filesystem reserve. The publisher
rechecks free space before writing the journal and again before making
it visible. Concurrent allocations can still reduce available space.

The manager starts this profile with `open-local-drive-v2`. It never
falls back to an earlier worker. A status query can identify an existing
16 GiB session by its original inventory format. A missing inventory
leaves the displayed total unknown. Neither hint grants write access.
Opening an existing pair requires the same starter and last saved check.

The `local-scale` check seeds an in-memory journal with 32,768 files,
edits it at the item limit and reopens a standalone export to compare
every name and the replacement file's bytes. A second directory of long
Unicode names checks reported free space. This measures the supported
directory size. It does not time 32,768 individual creates in Explorer.

### Estimating a batch for an empty local drive

The estimate uses only file names and lengths. It models a single folder
on a fresh local drive. It checks spelling, case-insensitive duplicates,
the item count and one 4 KiB allocation unit per name in addition to
rounded file data. Dense data needs one entry per 64 KiB block in the
workspace index. The estimator charges the UTF-8 names and the root too.

The minimum free space on the PC includes the starter, journal header,
first creation records, framed data, publication unit and snapshot reserve.
Later commits and rewrites can require more. It is an estimate. Neither
creation nor writing depends on a previous space reading.

### Opening a native image

Local setup uses the existing progress messages for the starter, source,
layout, workspace, staged copy, readback and comparison. The manager
recognizes exact labels and whole percentages. Unknown text never drives
the progress bar. A full bar ends a pass. The worker must still confirm
the drive and the manager must find that same session in the refreshed list.

The worker queues updates outside the pipe writer. Slow readers can lose
intermediate values once the queue reaches 32 messages. Each update names
its own pass. On reporting failure the worker cancels and joins preparation
before returning. A queued update cannot replace a later error or result.

### Opening an indexed device workspace

The manager reports two separate byte counts on reopen. One measures
the local partition index table. The other measures the changes file
as the worker computes its opening digest. Both use the bounded queue.
The worker compares the digests with the selected receipt and rechecks
the source before activation. A reporting failure after the last byte
still releases the journal and its exclusive file handle. It cannot
supply an edit receipt. The `device-journal` test exercises both outcomes
on a generated source and a local NTFS workspace without a drive letter.

### Disconnecting a device workspace

The manager sends a confirmation only for a matching release offer and
the latest journal state. Once the full confirmation is sent, the manager
can show that it is waiting for local changes to be checked. The worker
can still refuse if files are in use. The notice adds no messages to the
pipe and cannot extend the deadline. A successful close requires the
verified receipt and a clean exit from that same worker.

### Disconnecting a native image

A manager can ask the worker for two short updates as it disconnects.
The first covers the open-file check and final write. The second follows
a successful flush and precedes the last image checks and publication.
The request uses an existing optional field so older workers can still
return one final response. Other drive types keep their own handshakes.

The manager checks the session and the order of the updates. Neither
update can carry a drive status or receipt, extend the deadline, or
confirm a save. The worker completes the final checks even if it loses
the progress channel after the flush. A successful disconnect requires
a valid final reply from the same worker and a clean process exit.

### Hidden files and folders

A local drive accepts the Windows **Hidden** attribute on files and
directories below the root. The journal retains it across writes and
renames. A standalone export records it as Darwin `UF_HIDDEN` in the
inode's 32-bit `bsd_flags` field at byte 68. The 64-bit internal flags at
byte 48 have a different meaning even where the bit numbers coincide.
See the [Windows file attributes](https://learn.microsoft.com/en-us/windows/win32/fileio/file-attribute-constants),
[Apple File System Reference, inode values](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=74)
and [Darwin's flag definition](https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/sys/stat.h#L491-L492).

Editing a standalone image in a Windows workspace restores Hidden.
The read-only browser and physical recovery views still list hidden
source entries, so a missing Explorer item can be checked there. In
Explorer, enable **View → Show → Hidden items**. Hidden is a display
preference. It provides no access control. Fixed transaction volumes
retain their original attribute restrictions.

### Read-only files on a local drive

A local drive accepts [ReadOnly](https://learn.microsoft.com/en-us/windows/win32/fileio/file-attribute-constants)
on ordinary files, alone or with Hidden and Archive. The creating handle
can finish copying the contents. A new write handle, delete request or
rename over a protected destination fails. A handle with permission to
write attributes can clear ReadOnly.

For standalone images the writer uses regular file mode `0100444` for
ReadOnly and `0100644` otherwise. Only the owner write bit changes. An
image workspace recognizes the exact former mode. The format check still
rejects other noncanonical permissions when saving a new image. See
[APFS file modes](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=99)
and [Darwin permission bits](https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/sys/_types/_s_ifmt.h#L38-L59).

This mapping does not set Windows ACLs, lock a file against administrative
changes or prevent deletion on another operating system. It does not apply
to folders, fixed transaction images or device recovery. The optional
[second reader](../CONTRIBUTING.md#independent-apfs-readback) checks each
file mode in the exported local drive.

### Windows file and folder attributes

A local drive accepts
[System and Not content indexed](https://learn.microsoft.com/en-us/windows/win32/fileio/file-attribute-constants)
on files and non-root folders. For example, Explorer can mark a folder
as System and its [desktop.ini](https://learn.microsoft.com/en-us/windows/win32/shell/how-to-customize-folders-with-desktop-ini)
as both Hidden and System. The filesystem stores these independently.
Only regular files can carry Temporary. An app can write a
draft, flush it, clear Temporary and replace an existing document. Temporary
alone never authorizes deletion. A separate
[delete-on-close request](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew)
takes effect through the normal cleanup callback. Replaying a journal
retains committed bytes if the deletion never committed.

Standalone images preserve these hints in one application-specific
[inline APFS extended attribute](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=82)
named `APFSReader.WindowsFileHints`. Its 12-byte value is an eight-byte
ASCII marker followed by a little-endian unsigned 32-bit mask.

| Marker | Required bit | Optional bits |
| --- | --- | --- |
| `APFSWIN1` | At least one optional bit | `0x100` Temporary on files, `0x2000` Not content indexed |
| `APFSWIN2` | `0x4` System | Same as version 1 |

A zero mask omits the attribute entirely. Clearing System returns to the
original encoding when other hints remain. A version 1 attribute cannot
turn on System. A version 2 value without System is invalid. Unknown markers,
other attributes and unexpected combinations cannot be silently dropped
when saving a standalone image.

Only image editing interprets this attribute. A read-only view still lists
hidden system items. The hints do not change the
journal's flush rules and do not guarantee that an indexing service will
exclude the contents. Other APFS readers may ignore or remove these hints.
Fixed transaction layouts retain their earlier attribute restrictions.

### Inspecting a disconnected local drive

`LocalDrives.OpenReadOnly` takes a workspace path and the latest trusted
check. Passing an explicit `null` requests inspection with no evidence of
freshness. A supplied check must match the entire workspace, or opening
fails. Both modes reject a mismatched starter or an incomplete commit.

The returned `Session` reads a fitted APFS view without creating a new
image file. The planner holds the same two read-only input handles during
verification and use. It checks the allocation map, compares all visible
file bytes against the replayed edits and checks the journal again before
returning. Opening a large workspace can take time even to inspect one
file. Later reads resolve file content on demand and verify the referenced
journal blocks. The session serializes access to the journal position.
Dispose the session to release both files before resuming edits.

The view has temporary volume identifiers. It cannot serve as the base
of an editing workspace and does not issue a check. A clean inspection
without a retained check can still show an intact older revision.

For a managed drive letter, call `DriveController.PreviewLocalAsync`.
The manager and worker use separate startup messages for checked
preview and inspection. The host must confirm the same mode, workspace
name and, when supplied, the exact verified digest before activation.
A checked request cannot fall back to inspection, editing or an empty
starter. `DriveStatus.LocalPreviewChecked` reports the mode. Closing this
read-only drive never issues a workspace check.

### Copying a disconnected local drive

`NativeImages.SaveLocalCopy` reads a closed local drive and creates a
separate, automatically sized sparse APFS image. It checks the exact
4 MiB starter format, the workspace binding, all committed records and the
current directory against the local drive limits. A locked workspace, an
incomplete tail or an unexpected starter stops the export. The publisher
rereads the new image and checks both sources again before giving it the
requested name.

Supply the independently saved workspace digest to check that revision.
A mismatch stops the operation. Passing `null` explicitly requests a
**copy for inspection**. The copy shows what could be read from this pair.
An internally consistent older workspace can pass all local checks. This
mode cannot prove freshness, open an editable drive or issue a replacement
`.apfscheck`. Keep the input files and compare the copy against a trusted
backup before relying on it.

### Fitting a workspace into a standalone image

`NativeImages.SaveFitted` selects the smallest supported image for a
closed workspace. It uses the flat image planner, which needs one current
version. Its capacity differs from a new editable drive. The planner counts
file allocations, directory and extent trees, object maps and an unused
reserve of at least 16 pages or 1% of the image rounded down to a page,
whichever is larger. It tries a larger profile only when the layout runs
out of space. A validation failure stops the export.

The local drive can measure this layout before disconnecting. The estimate
replays the selected journal revision, runs the same catalog and metadata
planner and counts the prefix that a sparse export must budget. Its data
reader always fails if called. An estimate cannot publish an image or
substitute for the later data and allocation checks.

Sizing creates no trial files. Dense and sparse exports select the same
logical size. Both still need the original source and workspace, available
local disk space, and the usual input and output verification. An explicit
size is never increased. Omitting a size in `Save` or `SaveSparse` keeps
the source size as before.

### Locating metadata in an existing volume

`ExistingVolume` reads a private byte copy, a generated page view or a
regular image file held open read-only. It requires a 4 KiB block size
and a single current volume.
It checks the clean header against the latest checkpoint, resolves both
object maps and verifies the allocation totals. Physical tree children
come from checked parent pages. Virtual catalog pages require a unique
mapping, including the mapped transaction identifier.

The inventory separates container metadata from volume allocations.
It rejects unsupported features, snapshots, overlapping claims and shared
physical extents. Two directory entries for a single inode can still share
one owned stream. The inventory alone grants no write access and contains
no physical disk handle. The `existing-volume` fixture check includes both public
catalogs and a generated multi-page extent tree.

Existing images can use different settings for the
[sequential insertion hint](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=130)
on the catalog, extent references and each of the two object maps.
The writer preserves and verifies that bit independently for each tree.
Storage type, key and value widths, alignment and other tree flags still
have to match the supported layout. The app's own format checks keep
their stricter defaults.

### Editing a detached existing volume

The writer opens the current and prior checkpoints separately, checks
both free queues and accounts for every allocation bit. It validates each
chunk index and compares its bitmaps with the allocation rebuilt from the
trees. A missing bitmap is allowed only for a completely free chunk. The
`existing-chunks` tests exercise generated layouts up to 64 GiB with
512 chunks in five index groups. The file save limits below are smaller.
The [space manager](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=162)
locates its internal pool and bitmap slots separately from the checkpoint
ring. Main-device pages can occur between those areas. The writer accounts
for the two reserved intervals separately, keeps their positions fixed
across checkpoints, and splits data extents at the pool boundary. It
rejects overlaps even if the free count would still balance.

New file and tree pages must be free in both retained views.
The retired data and metadata remain available to the retained history.
Both checkpoints must also match the supported free queue limits. The
[Apple reference](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=160)
specifies the fields. The capacity cutoffs follow the independently tested
[apfsprogs profiles](https://github.com/linux-apfs/apfsprogs/blob/b9c4cb404f88ffab6c4f260bbab29a8fb4784907/lib/parameters.c).
A different limit prevents editing. It does not establish corruption.
The writer rotates the pool bitmap and checkpoint map before publishing
the new superblock. A clean copy of block zero comes last.

A freshly formatted volume may have no last edit or unmount time. The
editor also checks the formatter and most recent writer in the
[volume history](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=57)
when choosing a transaction time. This keeps the first save usable when
the formatter's clock was ahead. An unrepresentable time still stops the edit.

An edit can create files and directories, replace file contents, move
a directory, rename or delete an ordinary file, and remove an empty
directory. A replacement save identifies both the temporary file and
its destination by number, parent and original name. No overwritten
destination is released unless the replacement checkpoint can be built.
The stream writer can update both names of a supported hard link.
Namespace operations reject linked files and special metadata. File
numbers keep increasing across removals and identical-name recreations.

On a detached copy, Windows Hidden maps to the
[Darwin visibility flag](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/stat.h)
in the inode's BSD flags. The separate internal flags remain unchanged.
The editor checks the prior value before changing it and compares the
reopened flag with the journal for each name, including hard links.
An ordinary hidden directory can contain editable files. Dot-prefixed
names, additional BSD flags and ambiguous ancestors still block changes.
The volume root has no editable visibility setting.

For a regular file in an editable copy the ReadOnly attribute can
switch between modes `0100644` and `0100444`. This changes only the owner
write bit. Files with other modes keep their permissions and refuse a
lossy conversion. A handle with write-attributes access can clear the
bit before opening a new writer. An already granted writer may finish
a copy across flushes. The protection also applies to a second name of
the same file and to a replacement destination. Editing by a bare file
number has no such grant. The tests in `existing-admission` exercise
reopen, replay and the two case rules without mounting a volume.

Regular files and non-root directories can use the same
[Windows file hints](#windows-file-and-folder-attributes) as a standalone
image. The prior projection must match the entire inline record, including
the flag word, length and marker. A new attribute on an existing item
reserves an extra page. An unrecognized attribute or invalid marker
blocks editing that item. The `existing-hints` test writes and reopens a temporary
draft, changes bytes across a journal window and saves it over a different
file. A temporary file only disappears on an explicit removal or replacement.

An otherwise eligible item can keep one inline Finder tag list
(`com.apple.metadata:_kMDItemUserTags`). The writer requires the
[embedded flag alone and a bounded value](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=95).
It parses the existing XML or binary property list and checks the entire
stored key and value after publication. It never encodes new tags.
Editing the data, renaming an item and adding children to a tagged
folder keep the original tag bytes and file ID. Windows hints can be
added, changed or cleared alongside that list. Both attributes must be
plain inline values. A second unrecognized record, a malformed tag list
or additional flag bits prevent this pairing. The editor rechecks the
original tags and the exact Windows hint separately after each save.
A standalone export still requires at most one recognized hint and
cannot discard a tag list.

The editor refuses deletion or replacement of a tagged destination.
Applications that save by replacing the original may need
**Save As** with a new name. Other metadata can still prevent edits.

The journal adapter resolves swaps, nested moves and replacement saves
as one change set. It compares the committed replay to the live tree and
checks every readable stream against the new image. The writer retains
a page only at the same offset of the same owned stream. Unchanged
journal windows retain their mappings. For a changed window the writer
compares all 4 KiB of each affected page, including zero padding. A small
patch can fit even if a second copy of the file would not. It still needs
room for changed pages, trees and checkpoint metadata.

A file can have different boundaries in the catalog and the
[physical extent tree](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=102).
The editor preserves the logical order and checks physical coverage
separately. A reference can span consecutive pages of the same file.
Each page needs exactly one reference with that file's private ID and
a reference count of one. Missing coverage, overlapping ranges, a
different owner or an extra tail beyond the file prevents the change.

A supported sparse file can contain holes before, between or after its
data pages. The editor requires the sparse flag, a matching
[sparse byte count](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=112)
and complete logical coverage. It accepts the name, data stream and
sparse count in that order. A hole reads as zero without a physical
block reference. Changing one byte in a hole backs only its 4 KiB page.
Writing zeros into an existing hole preserves it. Truncation and removal
retire only real data pages. Filling the last hole clears the flag and
removes the count. This layout is independent of how Windows stores
the image file itself.

When a file grows, each 64 KiB journal window has a known prefix. It
comes from the original file up to its retained length, or from a
committed journal record. Whole APFS pages beyond that prefix become
holes. A partial page keeps its prefix and gets a zero tail. A write at
the end of a window can materialize its entire prefix, including zeros.
The editor makes no inference from the byte value alone. Admission
still budgets for the full resized range until the save is complete.

An existing file's logical size can exceed the free space reported for
edits. The metadata preview and the publication use the same validated
extent map. For a sparse input they charge the smaller of the full file
size and the old physical data plus all changed journal windows. This
keeps a one-byte update from being charged for every inherited hole.
The file length still cannot exceed the volume size. The active and
recovery limits on changed windows and the per-page allocator checks
still apply.

On larger images the allocator first looks for a free page in the same
4 MiB band as the nonzero page being replaced. This can reuse storage
already charged to the sparse copy. It skips pages held by either view
or already reserved in this change set. A full band, an all-zero page
or a newly extended stream uses the ordinary free-page search.

The internal staging target accepts only a publication made from its
current model. Adjacent data pages share a transfer within an aligned
1 MiB window. A gap, a window boundary or a change of stage ends the
transfer. Metadata, retired descriptors and block zero keep individual
4 KiB transfers. The target checks the full old range before a write,
flushes at the end of the stage, then reloads the expected bytes for a
separate readback. Sparse storage still checks each planned page.

During an open session the original primary still locates the ring. At each
checkpoint the reader uses that primary to rediscover the new version
and check the allocation totals. Only the final drain replaces block
zero. A failed barrier, partial transfer, cancellation or reentrant call
retires that target. Run `existing-target` for the in-memory fault tests.
These include incomplete reads on each pass, a false byte count, a short
write, cancellation and a damaged final byte in a full transfer window.

During an active session larger than 16 MiB, every edit compares the
same set of 1 MiB windows before and after the transfer. The set includes
all reserved and allocated pages, deferred frees, prior allocations,
the proposed writes and both ends of the image. One extra free window
rotates on each flush. A repeated flush checks the current protected
set again. A change in a skipped, wholly free window could therefore
remain undetected until a later pass. Opening the target, finishing it
and checking the finished copy always include every byte. The
`existing-audit` test measures transfer sizes on a mostly empty 192 MiB
view and checks faults in live, retained and unused regions.
`existing-wide-audit` uses a virtual 16 GiB source, records actual
transfer addresses and injects damage above 8 GiB before and after
payload writes. It cannot open a filesystem host.

The `existing-stage` test uses private regular files. The staging owner
pins the input for reading, seals a byte-for-byte copy and gives the
target access only to that new file. It flushes the handle to storage
after each group. The final name is a separate step after drain, another
full byte comparison, SHA-256 readback and APFS inspection. The owner
also rechecks the original digest and refuses to replace an existing
name. Leaving the session without publishing keeps the partial file
private. These tests do not emulate loss of power to a drive cache.

At drain, the owner computes the planned SHA-256 as it compares the
complete clean view, in order, with the staging file. It includes each
window once, before reading the corresponding staged bytes. File and
metadata lookups during inspection cannot add bytes to the digest. For
a GPT file a second hash covers both partition tables, the alignment
gaps and the same planned APFS bytes. A failed comparison discards the
result. At release the owner repeats the full comparison with new hash
state. Both measurements must match the same revision. The independent
sealed-file readback and original and journal checks still follow.

The `existing-session` test attaches that owner to the managed Windows
file and volume flush callbacks. Each flush first checks the committed
journal against the live tree. A changed transaction reaches the private
APFS file and passes readback before the callback succeeds. Another
flush at the same generation verifies the copy without adding a version.
During close, the dispatcher must complete the final callback and shut
off further changes. The owner checks that acknowledgement, the journal
handle, generation and complete digest again before releasing the file.
A failure after the last checkpoint still blocks release. The journal
can be checked separately against the original image. These callback
tests assign no drive letter.

The active writer keeps an index of changed 4 KiB pages grouped by
1 MiB ranges. Each new view copies only the top index and the groups
it changes. For payloads supplied by the pinned journal, the index can
refer to the exact record offset, length, SHA-256 and slice. It verifies
the record when loading it, pads the final partial block with zeros and
caches a single decoded 64 KiB block per view. Each planned journal
page carries a SHA-256 of the original padded page instead of another
full data buffer. The writer checks these hashes against the reconstructed
view before moving any data. Transfer and readback use separate 64 KiB
journal buffers. Old, proposed and reread ranges each use at most 1 MiB.
The staging file never supplies its own expected bytes. A closed
workspace save can also borrow records while both inputs stay pinned.
A closed or failed journal invalidates even a cached record. The
separate in-memory rebuild still makes an independent copy of changed
data. Metadata, page references and per-page digests require memory.

`existing-backing` replaces a file twelve times, shrinks and extends it,
then checks three checkpoints after both inputs close. It also injects
a read fault into a superseded journal record and separate faults during
transfer and readback. A mismatch must prevent
further transfers and release, leaving both recovery inputs intact.

The `existing-admission` tests cover refusals before a journal append.
A write handle requires a supported file layout. For namespace edits the
dispatcher previews the proposed tree using the same original keys,
shared bodies and APFS reconciliation rules used at flush. This lets
the session refuse to remove a hard link while still supporting data
writes through either name. Unsupported metadata does not make a readable
file disappear.

The displayed write allowance counts pages free in both protected
generations. It preserves the publisher's free-space floor of 16 pages
or one percent of the image, whichever is larger, and reserves four
metadata rewrites. Those allow a full write, truncation and later
updates while old pages remain in the retirement queue. Run
`existing-pressure` for exact-limit writes followed by truncation and
reuse on three 4 MiB layouts. Pending data is charged
once per stream, in affected 64 KiB journal windows rounded to APFS
pages. This can overestimate a small overwrite. A successful flush
recalculates the allowance from the new allocation map. The estimate
cannot guarantee a fit for every fragmented tree or queue. The complete
planner and readback still have to succeed.

The `existing-host` test uses two pinned handles to the same original.
The Windows dispatcher retains its catalog while the writer derives an
independent model. File path, complete image digest, current checkpoint,
volume and Windows name mapping must agree before staging. Replacing the
live catalog, even with a new selection of the same checkpoint, blocks
release. Only the drained state has an output digest. It must still
match the complete staging readback before the final rename.

The existing-image drive request has its own size and source digest.
The worker validates the request again, reopens the selected regular
file read-only, checks the current volume, and compares the digest
before creating the adjacent journal. Both read-only handles must agree
on the workspace identity and file digest. A one-use handoff keeps the
second handle pinned from that check through staging, including the
space check. Cancelling either source pass leaves no new journal. The
writer binds to the same catalog before accepting an operation. Detach returns three
distinct checks for the original, the journal and the new file. An idle
copy must match every byte of the original. After the first new APFS
checkpoint the two image checks must differ. This mode can export a
workspace check, but cannot issue a generated-volume history receipt.

During preparation the worker reports separate passes for the original
file, the independent workspace identity, the seed write, readback and
the final comparison. Each percentage covers one pass. Slow clients can
miss intermediate updates. The last 100% still requires an authenticated
ready response. The `existing-request` test cancels at both ends of every
pass and checks the original digest and absence of a published file.

Call `NativeVolumes.PreviewCopy` to check the full source digest,
allocation state, destination names and local free space. The returned
`NativeCopyPlan` distinguishes the local space requirement from the
estimated initial payload budget. It holds no file handles and reserves
no space. Only `StartCopyAsync` requests a letter. The worker compares
the inspected version again and exclusively creates both outputs. The
CLI exposes these steps as `edit-drive --preview` and `edit-drive --drive`.
Supply the original digest to `--expected` to require a match across
separate CLI invocations.

For a [supported disk image](#saving-a-gpt-disk-copy), pass two
`.img` filenames to this same API or command. The suffix selects a
parser. The full GPT and APFS checks still apply. With `--json`, the
preview includes `diskImage`, the original `sourceDisk` layout,
`partitionBytes` and `sourcePartitionSha256`. Use `sourceSha256` for
`--expected`, even if the APFS bytes were unchanged at the last save.
The copy gets new GPT IDs only when an edit session is requested.
The flat `.apfs` preview has no disk fields.

The **Edit a copy** dialog keeps the source extension when proposing a
new name. A disk journal still belongs with the original whole file.
The dialog takes a snapshot of the drive manager's
available letters. It excludes known open volumes, invalidates the
plan on an input change and checks a copy saved by the same window
against its recorded digest. This local view cannot rule out another
mount elsewhere. The user must still keep both versions separate.
The image digest and the exportable journal check occupy separate
history rows. A journal check applies to the original and matching
`.apfswork`, even if the new image has since been moved.

The `existing-request` test passes requests and replies through the
actual message encoder in memory. It runs the worker's preparation
step and dispatches file operations directly, without assigning a
letter or starting a filesystem host.

### Saving a private revision of a flat image

`NativeImages.SaveRevision` writes a new, full-size file. It requires an
unmounted, unencrypted single-volume image, its closed workspace, and
the SHA-256 saved when the workspace was closed. Current limits include
4 MiB to 64 GiB and up to 512 allocation chunks in five index blocks.
Snapshots, clones and unsupported volume features prevent a save.
The per-checkpoint limit for an active copy starts at 128 MiB of changed
data. It rises to 256 MiB at 1 GiB, 512 MiB at 4 GiB and 2 GiB at 16 GiB.
A single recovery checkpoint from a pinned journal allows twice the active
limit. Both calculations use 64-bit byte counts before converting to pages.
The writer counts 4 KiB pages. A detached in-memory plan retains the
128 MiB bound.

Before an append the worker checks the proposed view twice. It compares
the change with the last committed APFS state and the combined changes
with the original image. It charges changed 64 KiB journal windows rounded
to 4 KiB pages, with allowances for names and inline hints. Shared data
counts once. A flush resets the first comparison only. The smaller
remaining budget is reported even after an idle flush. A rewrite within
a previously changed window can still fit at the combined limit.
For a proposed write, the estimate counts complete inherited windows
as ranges, then compares stored overrides in logical order. It charges
the pending write once even where it overlaps a changed range. A short
last window is checked separately and rounded up to an APFS page.
Only the estimate uses this shortcut. Publication still checks the actual
pages and compares the saved files with the journal. Fragmentation or
an unsupported metadata layout can still prevent publication.

Free space for metadata and both retained generations can
reduce this further. A few edits to a larger file can fit because unchanged
pages keep their original addresses. **Edit a copy** and journal replay
accept 4 KiB aligned flat images from 4 MiB to 64 GiB. The capacity
check alone does not qualify a volume for editing. The final disconnect
wait for an existing image above 512 MiB allows 15 minutes per started
4 GiB of capacity. Images larger than 12 GiB get one hour. Progress
messages never reset the timer.

Up to 512 MiB, the writer reserves the entire file. Larger saves use
sparse staging automatically and require an uncompressed, unencrypted
NTFS folder. A dense source can still require space for the full image.
The writer plans the entire immutable view in 4 MiB bands, including
unreferenced bytes. Any nonzero byte reserves the whole band, even if only
one page remains. Preview and preparation round the maximum charge up
to the next band boundary. Copying, hashing and hole checks always stop
at the original byte length. Before
each append the writer requires the planned offset, exact length and
SHA-256 or a second all-zero check. It can skip a range only in a fresh,
exclusive NTFS file with a verified empty allocation map. The guard
[queries the planned holes](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_query_allocated_ranges)
before publication and the seal compares both the streamed and reread
digests with the original plan. It never deallocates a range or changes
an input file's storage attributes.

For an active copy, `NativeCopyPlan.ImageBytes` is the logical length.
`SeedBytes` is the initial allocation budget. `UsesSparseStorage`
describes the destination even when a dense original fills every band.
The manager checks both names under one pinned parent. It budgets the
seed, journal records, a full manifest and seal, and a 128 MiB reserve.
For a sparse copy it allows one sequential edit plus 8 MiB for band
edges, capped by the empty bands. This adds up to 136 MiB below 1 GiB,
264 MiB from 1 GiB, 520 MiB from 4 GiB and 2056 MiB from 16 GiB. This is
one opening estimate.
It cannot guarantee enough space for a later change. The worker computes
the allocation again from its own source scan before creating a journal.
It withholds the same growth allowance from local journal writes.

For a private active copy the guard starts tracking growth only after
the seed has been sealed, read back and inspected. It uses the ordered
addresses in the next verified publication. The preflight reserves 4 MiB
for each band that started empty and needs storage in this update. This
includes partially used bands on every later visit.

A band can stay empty if it has never been written and every proposed
page in it is an inline zero data page. One nonzero byte, journal reference
or metadata page requires storage for the band. At each skipped offset
the worker still checks the old bytes, transfer order and proposed bytes,
flushes at the normal barrier and reads back the result. The guard keeps
checking the allocation map of every retained hole through release.
No existing storage is deallocated. Other processes can still consume
space after this check. If space runs out during I/O the copy stays
private and the journal is still needed.

The source stays open for reading throughout. A single initial pass binds
its digest to the catalog and Windows name mapping. The editor compares
journal windows and preserves old data only at the same logical offsets.
Resizing a file also compares the limit on inherited data. After truncation,
extending the file cannot bring back bytes from the old tail.

Run this from the folder containing the image and workspace. Use the
saved disconnect value. Computing a new value from the file in front of
you would also accept a rollback to an older journal.

```powershell
$check = Read-Host "Workspace SHA-256 saved at disconnect"
apfs save-image --preserve-volume --expected-workspace $check `
  --image (Resolve-Path .\Source.apfs).Path `
  --workspace (Resolve-Path .\Edits.apfswork).Path `
  --to (Join-Path $PWD "Private copy.apfs")
```

The command requires a new name. Leave out `--fit`, `--sparse` and
`--size-mib`. The JSON result includes `preserveVolume` and
`mayContainDeletedData` so a caller can identify this kind of copy.

Both inputs stay read-only. The workspace must match the digest of all
source bytes and the exact original Windows name mapping. Saving rebuilds
the committed changes on that base in one transaction. It never adopts
another copy as the base or guesses the current revision from a filename.
After flushing a new private file, the program checks its entire digest,
opens the APFS catalog again and verifies space accounting. It rechecks
both inputs before assigning the requested name without replacement.
An interrupted save can leave a private `.partial` file. Keep the original
pair and retry with a new name.

#### Recovery without a disconnect check

If the app stopped before it could save a check, keep **both originals**
and any unfinished output. `NativeImages.ReviewRevision` opens the source
and the closed journal read-only. It verifies the binding, commit history
and active contents, plans a full copy, then checks both inputs again.
An empty journal, a damaged active record or an uncommitted suffix stops
the review. No destination is required or created.

The returned review ID binds the exact bytes of the source, journal and
proposed copy. `NativeImages.RecoverRevision` repeats the review and
rejects an ID mismatch before creating a staging file. It uses the same
readback, allocation checks and no-replacement publication as a checked
save. It never promotes a `.partial` file.

**The latest version is unknown.** An older, internally consistent
journal can pass this review. The ID only identifies the combination
just reviewed. Keep the copy separate until you check its contents.
When a disconnect check exists, use it with the normal save operation.
Do not switch to recovery to ignore a mismatch.

Run the preview first. It reports the journal version, file count,
space needed on this computer and a review ID. It creates no image.

```powershell
$source = (Resolve-Path -LiteralPath .\Source.apfs).Path
$edits = (Resolve-Path -LiteralPath .\Edits.apfswork).Path
apfs save-image --preserve-volume --image $source --workspace $edits --preview
```

If the details look right, use the ID from that preview and a fresh name.

```powershell
$id = Read-Host "Review ID"
apfs save-image --preserve-volume --image $source --workspace $edits `
  --review-id $id --to (Join-Path $PWD "Review copy.apfs")
```

With `--json`, the preview returns `review.reviewId` and the planned
digest. The second step returns `result` and `recovery: true`. Both
responses set `freshnessUnknown` to true. A disconnect digest and a
review ID are different inputs and cannot be combined.

**Treat the result as a private disk copy.** It retains the original
container and volume IDs, old file contents in retained checkpoints and
bytes in free space. Keep the two images separate and do not distribute
the copy as a clean export. Physical disks have no write path here.

The [independent reader
test](../CONTRIBUTING.md#rewriting-files-on-existing-apfs-samples) checks
both directory rules before and after the checkpoint becomes visible.
The [cut tests](../CONTRIBUTING.md#power-cuts-during-native-checkpoint-writes)
require the identical input and transaction to reconstruct a result.

### Filename rules for existing catalogs

The existing-catalog experiments use the [Unicode 9.0 repertoire described
by Apple](https://developer.apple.com/library/archive/documentation/FileManagement/Conceptual/APFS_Guide/FAQ/FAQ.html).
Code points are checked before decomposition. For case-insensitive names the
comparison uses [canonical caseless matching](https://www.unicode.org/versions/Unicode16.0.0/core-spec/chapter-3/#G53523)
with the full default [Unicode 9 case mappings](https://www.unicode.org/Public/9.0.0/ucd/CaseFolding.txt).
The runtime supplies [stable canonical decomposition](https://www.unicode.org/reports/tr15/#Versioning).
Only the hash input changes. Stored names keep their original UTF-8 bytes.

Both experimental policies reject tied hashes within one directory.
The checked-in samples exercise both settings, including the micro sign.
These tests do not establish agreement with every Apple implementation.
Existing standalone image and receipt formats retain their prior rules.
See the [reproduction steps](../CONTRIBUTING.md#unicode-9-filename-checks).

### Distinct names with the same directory hash

The directory hash uses 22 bits. A shared value is possible even for
unrelated names in the same folder. The
[Apple File System Reference](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=79)
describes the packed length and hash fields. For the secondary order,
we use the stored UTF-8 bytes, consistent with
[Linux APFS key comparison](https://github.com/linux-apfs/linux-apfs-rw/blob/9b5630a00531b96db73a3fee9dcae1011ed24ff6/key.c#L58-L70)
and [APFS-FUSE directory comparison](https://github.com/sgan81/apfs-fuse/blob/66b86bd525e8cb90f9012543be89b1f092b75cf3/ApfsLib/ApfsDir.cpp#L770-L784)
and its [byte comparison](https://github.com/sgan81/apfs-fuse/blob/66b86bd525e8cb90f9012543be89b1f092b75cf3/ApfsLib/Util.cpp#L282-L297).
This is an implementation choice based on those readers.

The standalone catalog writer and local drive opt in. Names sharing a hash
must be distinct and already in Unicode NFC. Exact duplicates and
canonical aliases are refused. A local drive additionally checks sibling
names with the Windows case-insensitive comparison before committing an
edit. Earlier transaction layouts keep the
stricter admission rule. The `standalone-names` test includes unequal
UTF-8 lengths, multiple folders, independent payloads and a multi-page
catalog. Local readback cannot establish macOS interoperability.

### Large files across checkpoints

The image compiler, file admission check, history replay and workspace
import use the same slot budget. Six slots share the main allocation area.
Each keeps 16 pages for the catalog before charging rounded file lengths
and one page per name. The import planner checks that both the largest
file and the worst-case combined page table fit a single manifest. The
`new-drive-space` test compares the exact last byte and an extra byte
against independently specified limits on all six layouts.

| Flat image | Maximum single file | Minimum free space on the PC for a new drive |
| --- | ---: | ---: |
| 4 GiB | 705,683,456 bytes | 5,231,407,104 bytes |
| 16 GiB | 2,827,255,808 bytes | 20,404,035,584 bytes |
| 64 GiB | 11,318,484,992 bytes | 81,032,683,520 bytes |

The experimental 64 GiB layout uses 2,763,303 payload pages per slot.
A flat image uses 22 bits for each retained slot length in the history
receipt. The writer only creates new images on local NTFS.

The GPT disk option adds 1 MiB at each end. It has the same APFS file
limits. These larger profiles are experimental.

| APFS partition | Disk file length in bytes | Minimum free bytes on the PC |
| --- | ---: | ---: |
| 4 GiB | 4,297,064,448 | 5,233,504,256 |
| 16 GiB | 17,181,966,336 | 20,406,132,736 |
| 64 GiB | 68,721,573,888 | 81,034,780,672 |

The budget includes the full disk length and the sparse starter's
allocation limit. The two headers and both partition arrays follow
[UEFI 2.11, chapter 5](https://uefi.org/specs/UEFI/2.11/05_GUID_Partition_Table_Format.html).
Both 512-byte and 4096-byte sectors are supported. The reader checks
all bytes outside the partition, including alignment space, and verifies
separate whole-file and APFS digests. Resuming creates new disk and
partition IDs. See the [offline checks](../CONTRIBUTING.md#whole-disk-images).

#### Saving a GPT disk copy

Use the same save command with `.img` for the source and destination.
The application checks the complete file before saving. A renamed flat
image, a different disk or a missing journal cannot substitute for
the originals.

```powershell
$source = (Resolve-Path -LiteralPath .\Source.img).Path
$edits = (Resolve-Path -LiteralPath .\Edits.apfswork).Path
$check = Read-Host "Workspace SHA-256 saved at disconnect"
apfs save-image --preserve-volume --image $source --workspace $edits `
  --expected-workspace $check --to (Join-Path $PWD "Private copy.img")
```

The GPT writer requires the same single APFS partition layout. The reader can list one APFS volume
on a disk that also contains other partitions. Before reusing a journal,
the writer reconstructs the expected headers, both tables, protective
MBR and alignment gaps and compares every byte outside the APFS range.
A second partition or custom boot data prevents an edit. The workspace
identity covers the full disk digest, geometry, partition ID and the
selected APFS view. A journal for the extracted partition or for another
disk containing the same APFS bytes cannot be replayed here.

`NativeImages.SaveDiskRevision` requires a closed journal and the saved
workspace digest. For an existing regular `.img` file, the APFS partition
can be any multiple of 4096 bytes from 4 MiB to 64 GiB. It must fill the
space between the two standard 1 MiB GPT regions and pass the full APFS
checks. Sectors can be 512 or 4096 bytes. The writer creates a separate file with new
disk and partition IDs, verifies the complete disk and the APFS bytes
separately and rechecks both inputs before publication. Keep this copy
private. It preserves the APFS identities, old checkpoints and unused
bytes, which may include deleted data. Keep it separate from the
original when opening volumes by UUID.

If an interruption left no saved check, `NativeImages.ReviewDiskRevision`
returns a read-only preview. Its ID binds the full source disk, journal
and planned APFS partition. The source fixes the sector size and partition
geometry. `NativeImages.RecoverDiskRevision` repeats the checks and refuses
a changed input or plan before creating a file. Each copy has fresh GPT
identifiers and CRCs, so the preview reports the APFS partition digest.
The save receipt adds the digest of the actual disk file. As with
[flat image recovery](#recovery-without-a-disconnect-check), the journal
may be older than the last edits. A retained check takes precedence.

In the desktop app, **Save disk image** opens a fixed-size dialog for
a single closed `.img` and its changes file. The app does not offer a
flat export or a resize in this dialog. The review includes both GPT
regions in the space estimate. The final file size and SHA-256 cover
the entire new image. A different destination cancels consent. A failed
check never enables recovery as a fallback.

The same `--preview` and `--review-id` steps apply here. Use `.img`
for both filenames. JSON output marks disk operations with `diskImage`.
Compare `review.plannedPartitionSha256` with `result.partitionSha256`.
`result.sha256` covers the whole disk, including the two new GPT IDs.

The 4, 16, 64 and 128 MiB profiles use a dense copy. Other partition
sizes use a sparse file on uncompressed, unencrypted NTFS. The full
scan charges every 4 MiB APFS band containing even one nonzero byte.
A short last band always counts in full, even when empty. This keeps
[NTFS allocation queries](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_query_allocated_ranges)
away from the backup GPT when the filesystem rounds a requested range.
The last write and both digests stop at the exact partition boundary
before handling the backup table. The reservation includes both 1 MiB
GPT edges and the 128 MiB free-space reserve. Empty bands are checked
again during transfer. Allocation queries on the exclusive staging
handle add the partition start to each gap. This is specific to copying
a verified existing image. A new blank GPT editing session still budgets
for arbitrary future writes across the entire partition.

The durable editor can also stage consecutive checkpoints in a private
GPT copy. Its journal and dispatcher bind the original file digest and
partition geometry. The APFS transaction sees a bounded slice starting
at zero. The staging file checks every range before adding the partition
offset and compares both GPT regions after each durable flush. The
clean primary stays at the start of the partition. Drain derives separate
partition and disk digests from the planned bytes. Release checks the
journal, original and saved bytes and verifies both digests again before
naming the file. [The session test](../CONTRIBUTING.md#edit-a-private-gpt-copy)
runs these steps without a mount.

The copy request carries the original disk layout and partition digest
in `NativeExistingDisk`. The worker rechecks them before creating a
journal. `NativeExistingBytes` measures APFS capacity. The preview's
`ImageBytes` and `SeedBytes` include both GPT regions. `NativeExistingSha256`
always covers the entire source file. On release, `NativeDiskSha256`
covers the new file and `NativeSha256` covers its APFS partition. An idle
edit preserves the partition digest but still changes the disk digest.
The generated-volume continuation receipt excludes these edited copies.

The [managed edit test](../CONTRIBUTING.md#rewriting-a-large-recording)
rewrites data across 4 GiB and 8 GiB and reads both versions back. The
offline import, sparse history and independent reader tests exercise
different parts of the same layout. They do not establish a complete
64 GiB Windows application session, crash durability or macOS acceptance.

A review-only session can reconstruct history in memory. Its source
cannot start a new workspace, supply edits, or create a working image.
These checks also apply to image sizes that are available for editing
through a separate, verified opening. The continuation tests check the
directory before and after each refused operation.

The [offline readback test](../CONTRIBUTING.md#large-file-readback-without-reserving-64-gib)
uses the transaction writer's complete 64 GiB layout. An empty checkpoint
is followed by a file near the single-file capacity of the next checkpoint.
The generator compares the full file through the internal reader before
serving any bytes. A second APFS implementation sees only a seekable byte
stream. Its own directory lookup, extent parsing and reads must reproduce
the file, including the final partial block. The pipe exchanges byte ranges,
never filenames, catalog entries or a map of extents.

This isolates layout and offset handling. Storage allocation, Windows
application behavior and restart after interrupted writes need separate
tests.

### Publishing a native checkpoint

A multi-chunk local image stays under a private temporary name while the
drive is in use. At each changed flush the writer retires the oldest
descriptor if necessary, writes file data, objects, allocation state, the
checkpoint map and finally the new checkpoint. Each phase has a flush and
readback boundary. The original block zero stays byte-for-byte unchanged
throughout these checkpoints. APFS uses it to locate the descriptor area
and finds the latest state there. See the [mount procedure in the Apple
File System Reference](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf#page=26).

The reader first discovers the latest checkpoint in the actual staging
file. A separate check compares the proposed finished image, substituting
the final header in memory only after matching the original bytes. A
changed or torn primary fails the check. On final drain a changed image
gets one clean copy of block zero, a flush and a full on-disk verification.
The existing publication checks still require the whole image digest,
any GPT envelope and a successful host shutdown.

This reduces exposure to an interrupted block-zero write. The final write
can still tear. An incomplete stage is never a published image. Preserve
the base and journal for recovery and leave partial files alone. See the
[sector cut tests](../CONTRIBUTING.md#power-cuts-during-native-checkpoint-writes).

### Reconstructing one native transaction in memory

The internal change record captures a checked transaction on a 4 to
128 MiB image. It holds at most 4,096 page transfers. Each entry stores
its stage, page address, original 4 KiB and proposed 4 KiB. A descriptor
retired and then reused has two entries with identical original bytes.
The header binds the original transaction ID, container and volume IDs,
size and both complete image hashes. The caller must keep a trusted
SHA-256 of the record separately. The record can contain deleted data.

Recovery requires the observed image bytes, the record and that trusted
digest. It reconstructs two private views, checks both full hashes,
opens both APFS checkpoints and validates allocation and identity. It
also checks that one global interrupted stage explains every observed
512-byte sector. A mismatch outside the transfer set or a completed
later stage with missing earlier writes fails the check. Several stages
can look identical if they write the same bytes. The reported stage is
the last compatible one. Separate digest comparisons establish whether
either complete image is already present.

The record is experimental and private. It provides no path to a device,
no repair command and no authority to overwrite an observed file.

### Ordering the recovery record before data

The internal single-use target requires a detached original, a detached
revision, an exact opening copy and two empty stores. It appends, flushes
and reads back the change record before saving the separate 32-byte
digest in the same way. Before any page changes it also exercises
reconstruction on the original. It checks both stores at the start
of each nonempty stage and after each image flush. Each transfer must
match the next recorded stage, offset and bytes, even when adjacent
payload pages travel together. A successful result includes the digest
of a final sequential read of the entire image.

A failed or reentered operation retires the target. An error can leave
changed pages, even a complete new image if the last check failed.
Recovery requires the exact surviving record and an independently
trusted digest. The caller must keep all three stores exclusive,
distinct and stable. The callback interface cannot establish physical
independence, device flush behavior or protection from a power loss.

### Repeated recorded flushes

A lab adapter attaches the recorded transfer to the existing workspace
barrier. It requires a detached 4 MiB image and the matching exclusive
journal. The workspace still performs ordinary name, data, attribute
and space admission. It replays and validates the pending generation
before handing any change to the adapter. Each changed flush uses new stores for the
record, its digest and a prepared intent. It verifies the new native
primary header before returning. An unchanged flush compares the whole image without issuing
a transfer. Every step binds the journal generation, length and fingerprint to
the opening image digest, APFS transaction number and transfer receipt.

Before continuing, the adapter verifies the last stored change and
its separate digest. A final drain verifies the full retained history
and current image before releasing receipts. Reentry, failed storage
or cancellation retires the session. The caller retains all stores
until shutdown. This adapter has no device opener, drive letter or
public switch. Normal copy sessions keep their existing staged drain.

### Preparing an interrupted session for verification

The lab session accepts up to 128 native changes. Each has a 256-byte
intent stored separately from the change record and its digest. The
intent binds the APFS transaction number, journal generation and
length, page count, image hashes, journal and record hashes, and
the preceding intent hash. The owner must retain the latest hash
independently before image writes begin. The application can refuse
the handoff by throwing. A prepared intent does not establish that
any pages were written or that a Windows save was acknowledged.

After storing, flushing and reading the intent back, the session hands
its hash to the owner and rechecks the journal and recovery stores.
It checks the intent again before each image transfer and after each
image flush. The read-only verifier follows the digests back to the
first transaction. A missing link, a different order, a discontinuous
image or an older final hash fails verification. The test owner keeps
the last hash outside the target. A real deployment would need its own
durable, independent place to retain that value.

Recorded sessions use the same verification limits as the reader.
Before starting another transaction, admission checks whether even
one more page could fit. At the 128-step limit it reports no space
for new changes while the last image remains available to drain.
Once the exact page plan and committed journal length are known, the
writer checks aggregate record bytes and replay work again before
opening any new change stores. A late refusal can leave a newer
workspace, so both the journal and preceding records must be kept.

### Reconstructing an ordered window of changes

The read-only history operation takes an observation, trusted opening
and proposed image hashes, and a separate ordered list of trusted
record hashes. It copies the observation and pins before loading records.
It works backwards from the newest change. Only that change can be
partially present. Every earlier result must match the next opening
byte for byte, including its checkpoint. The first reconstructed image
must match the independent opening hash.

The check accepts at most 128 steps, 256 MiB of records and 1 GiB of
image size times step count per call. A shorter window needs its own
trusted endpoints. The operation returns detached views of the first
image and both sides of the newest change. It never writes the result
over the input and cannot select a trusted history on its own.

The journal also supports an independent forward check. Starting at
the first image, the recorded editor opens each committed generation
as a read-only prefix and rebuilds the next native transaction from
the workspace. It carries forward the previous name bindings and
allocation state. This keeps file identities consistent through
replacement and removal. The forward pass reads no stored change
pages. Every generated record hash, transfer count and whole image
hash must agree with the receipts. The last receipt must cover the
whole journal. Replaying just the last directory tree in a single
commit would omit intermediate allocations and identifiers.

The combined verifier takes a read-only observation and independent
terminal intent hash. With the expected final version and count, it
loads the linked intents, checks each record against its pin, walks
back to the first image and reprojects the closed workspace. It then
rereads every intent, record and pin and rechecks the observation and
journal. The storage owner must keep the inputs stable throughout.
A result distinguishes the actual observed bytes from the proposed
checkpoint. Verification never promotes a proposed edit.

### When the workspace is ahead of the image

Strict verification requires the last intent to cover the complete
journal. A separate read-only review can inspect a later committed
workspace after an exit before the next intent. It requires the last
witnessed image to be fully present, a separate full journal digest
and an intact journal with a higher generation and length. It replays
all witnessed steps against their original workspace prefixes before
projecting the remaining workspace state in memory. File identifiers
and allocations continue from the last verified native checkpoint.

The review returns the verified history and a separate candidate.
The candidate is never installed or written back. Its freshness
remains unknown. A fingerprint measured after an interruption cannot
prove that the journal contains every edit. An incomplete last native
transaction, a mismatched journal or an uncommitted tail stops review.

### Keeping file contents stable during a native write

A multi-chunk transaction can read its proposed file and its expected
contents through two views of the same provider. A second comparison alone
can miss a change shared by both views. During the first full comparison
the writer records a SHA-256 digest per 512 KiB window. Each file starts a
new sequence. The last window stops at EOF and the writer separately checks
that the remaining bytes in the page are zero.

Before each payload write, the writer checks the proposed bytes against
that earlier digest. It also compares the retained checkpoints against their
original digests on each full verification. A disagreement stops publication
even if a later revision removed the affected file. A sampled comparison
cannot authorize a write. These in-memory checks still require a stable
source and the final whole-image receipt. They cannot detect a change made
before the first comparison.

### Avoiding redundant file data writes

Before submitting a payload window to Windows, the writer compares each
4 KiB page with the existing bytes in the destination slot. It combines
adjacent changed pages into one write. A final short page includes its
zero padding, so shrinking a file cannot leave the old tail visible.
Metadata and checkpoint barriers keep their original ordering. The writer
still reads back the entire proposed payload after the flush, including
every page it skipped.

Savings depend on the previous contents of the destination slot. The
six-slot rotation can place an older revision there. In the synthetic
`gpt-chunk-stage` test, revisions 8 and 9 each compare 90,112 payload
bytes and submit one 4,096-byte page. This measures bytes passed to the
file stream. It excludes metadata, journal writes and any amplification
by the host file system or storage device.

### Sparse images on NTFS

A new, empty starter file can leave its unused tail unallocated. The
initializer only marks a freshly created, exclusive staging file as sparse.
It requires a fixed NTFS destination without compression or encryption. It
checks the [allocated ranges](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_query_allocated_ranges)
before writing, and checks the unused tail again before publishing. The
compared SHA-256 covers every logical byte, including the zero-filled tail.

| Empty starter size | Upper bound for the initial region | New writable drive |
| --- | --- | --- |
| 4 GiB | 32 MiB | Yes |
| 16 GiB | 64 MiB | Yes |
| 64 GiB | 128 MiB | Experimental flat and GPT images |

These bounds apply to the starter alone. A writable drive still checks for
space for the full image and a journal. The logical size of a [sparse file](https://learn.microsoft.com/en-us/windows/win32/fileio/sparse-files)
can exceed its physical allocation. Allow full space for a copy that
materializes the unused ranges.

For a new GPT disk with a partition of 192 MiB or larger, the worker
checks that the whole new sparse file has no allocated ranges before
writing either partition table. During the first sequential pass it can
skip zero-filled 1 MiB windows inside the partition. The file position
includes the primary GPT region. Subsequent edits write even all-zero
bytes so a write can clear old contents. The partition digest and the
whole-disk digest both include the logical zeroes. Existing disks are
never marked sparse.

The worker checks space again after verifying the seed or rebuilding
history. It includes the whole output file, the initial journal, both GPT
padding regions when present, and the safety margin. If importing files
from a previous image, it repeats this check after verifying that source
and before creating the journal. These checks do not reserve space against
other programs. Individual writes still check available space.

For standalone images, `NativeImages.CreateSparse` and
`NativeImages.SaveSparse` use the same flat APFS format and verification as
dense output. The fresh image planner lays out its referenced data and
metadata first. The writer budgets this entire region rounded up to a
4 MiB boundary, plus the usual 128 MiB safety margin. A file full of zeroes
still contributes its length to that budget. Only the first sequential
write to a new file can skip all-zero windows. A nonzero write beyond
the planned region stops publication. An ordinary live image workspace
retains its full-size preflight.

A local drive uses automatic sizing and sparse output when disconnecting
and saving in one action. The worker reports two lengths for the current
revision. The manager checks the destination against the planned prefix
before sending a disconnect confirmation. Only the manager sees this
destination. A changed revision stops the handoff, including a write
between the last status query and the final lock. The exporter checks
the revision, source identity, whole journal digest and free space again
before writing the new image.

### Checking a workspace before reconnecting

`DriveController.ReopenImageWorkspaceAsync` takes the full workspace
SHA-256 saved at a previous clean disconnect. The image host checks the
same exclusive file handle it will use for editing. It checks the source
identity, replays the directory, refuses any incomplete tail and compares
the full journal digest before requesting a drive letter from WinFsp.
The ordinary startup scan supplies this digest. The host keeps updating
the running hash as it records new edits.

The checked request has a distinct startup message. A host that cannot
handle it must refuse the request. The manager requires a matching reply
before confirming activation. This opening digest is never a receipt for
later edits. Without an independently retained value, a clean but older
journal can be internally consistent. Keep the latest trusted record away
from the workspace.

An `.apfscheck` file stores this expected journal digest. The canonical
192-byte ASCII record has three CRLF-terminated lines. The first names
format version 1. The second is `WorkspaceSHA256=` and 64 uppercase
hexadecimal digits. The third is `Check=` followed by the SHA-256 of the
first two lines including their line endings. No filenames, directory
paths, volume identifiers or contents appear in the file. This checksum
detects accidental changes. It cannot establish who created the file or
whether a newer version exists. Select only an independently kept record.
A record is never a backup of the edits themselves.

### Remembering a local check on this PC

`LocalDriveChecks` is optional. It keeps ordinary 192-byte check files in
`APFS Reader Checks` under the current user's
[local application data folder](https://learn.microsoft.com/en-us/dotnet/api/system.environment.specialfolder?view=net-10.0).
Looking up a check does not create a directory or open either drive file.
A clean disconnect from the same local session is required to save one.
The manager's opening digest, the final digest, byte count and generation
must describe a consistent transition.

The store pins a fixed NTFS directory, rejects redirected or ambiguous
paths and uses the same staged, no-replace publication as a manual check.
A lookup uses the SHA-256 of the exact UTF-8 workspace path. Each filename
contains that key, a sequence number and the preceding workspace digest.
No drive label or literal workspace path is stored. Someone who knows a
possible path could test it against the key. Treat the folder as private.

The reader checks the sequence, links and contents before returning the
last record. Gaps, repeated digests, a stale starting point or malformed
records stop the operation. Unchanged workspaces reuse the last record.
The limit is 4,096 records per path. Renaming or moving the workspace,
changing Windows profiles or losing access to this directory requires a
separately saved check. As with any local history, losing a complete suffix
or restoring the entire profile from an older backup can hide a newer
version. Keep the most recent check separately for important work.

The `local-checks` suite uses isolated directories under the checkout.
It does not use your profile. The `local-drive` suite also reopens an
actual generated journal from two successive checks without mounting it.

### Publishing a compact workspace

Compaction checks a supplied reference against the original journal
before creating a staging file. It verifies the same open source again
before publishing the result. Each surviving block is read back, the new
journal is replayed and the full readback digest must match the hash
accumulated during writing. Only then can a handle-relative rename give
the file its selected name. The rename cannot replace an existing file.
Failure can leave an unverified `.partial` file. Keep the original.

### What a successful edit commits

A local write appends file data and a complete manifest or a delta against
a checkpoint. The journal flushes before and after the commit record.
Only then can the new version replace the previous in-memory view. A
prepared save cannot be used twice or applied to a later log position.

For a dense page table the encoder reuses unchanged groups of 256 entries.
A rewrite invalidates every group it touches. A gap or a resize discards
the cached encoding. Every commit still checks all physical ranges across
files, hashes the entire manifest and preserves the active checkpoint.
For prepared saves of at least 64 KiB, one incremental SHA-256 pass
produces both checksums. The first covers the body. The second also
covers the 32-byte trailer. A delta still carries its own checksum.
Reopening verifies the stored bytes independently.

#### Repeated directory checks

Each immutable name records its Windows validity, UTF-8 length and
eligibility for standalone export. Replacing the string, including in
a record copy, computes new values. Every full directory check still
rebuilds the key and sibling sets and verifies the parent chain. Only
empty table storage can be reused. The encoder snapshots its input and
checks the order of both tables before deciding whether to sort them.
A content-only edit keeps the current path map. The first addition,
removal or rename in a revision takes a separate copy.

A local drive keeps its last committed manifest private. For a write
or resize of one existing file it copies only the array of content
references for the draft. The editor checks that the old row is still
the exact one in the tree and the private manifest. The complete encoder
still takes its own input snapshots and verifies every block range.
Only after both flushes can the live file, manifest and free space
advance together. If either barrier fails, the session stops accepting
edits. Reopening examines the actual seal before selecting a revision.

#### Large directory updates

A single create can move two different regions of the manifest. The
name list grows before the content list and the new file also adds a
content record. Matching only the start or end of the checkpoint can
therefore miss a large unchanged region in the middle.

On local drives with more than 1,536 entries, the writer can walk both
sorted tables by record type and key. These matches only suggest copy
positions. Every reused segment is compared byte for byte.
When this saves at least one additional page, a `COMMIT03` seal allows
a fourth instruction in the delta. Opcode 3 stores a 32-bit little-endian
absolute byte offset into the same full checkpoint. The reader bounds
each copy, requires at least one such instruction and checks the digest
of the reconstructed manifest. This seal is limited to the original
64-delta interval. The payload limit and flush barriers are unchanged.

Older readers refuse a journal containing this seal. This reader still
accepts both earlier formats. Ordinary workspaces and fixed-size
volumes continue writing the earlier formats. Standalone APFS exports
do not contain workspace records.

### Large files in a local workspace

A workspace stores a replacement for each changed 64 KiB page. Unchanged
pages can still come from a much larger source file. An ordinary workspace
allows 262,144 changed pages per file (16 GiB) within a shared 16 MiB
metadata budget. A new local drive allows 524,288 pages and a 32 MiB
metadata budget. A full table costs 13 or 26 MiB, respectively, before
file headers and names. Touching one byte in many different pages can
reach those limits with much less data.

The host reserves 128 MiB plus room for a complete manifest and 2 MiB
for framing. Earlier versions need additional storage. For example,
the [full local transfer](../CONTRIBUTING.md#full-local-file-transfer)
uses about 34.6 GiB of journal records for just under 32 GiB of data.
The actual cost depends on the size and number of writes.

Windows and the drive manager estimate space for new sequential writes.
Each complete 64 KiB page costs 17 journal records of 4 KiB each. Partial
pages count only whole Windows allocation units. Ordinary workspaces also
reserve metadata for new files and pending removals. Projected images use
their own admission quota. A space query during publication rechecks live
backing space without waiting for the journal scan. Actual writes check
their exact cost separately, so a zero estimate still allows operations
such as truncating an existing file when the commit fits.

If an app supplies an allocation size when creating or overwriting a file,
the workspace checks that a dense write could fit the per-file page count,
journal framing and remaining manifest budget before changing the directory
or truncating the old file. Explicit allocation growth checks the cost of
appending from the end of the file to the requested allocation boundary.
It includes a rewrite of the last partial page and reuses its table entry
when present. Earlier holes and untouched source pages stay as they are.
A program that supplies no size can still run out of space partway through
writing. Logical file extensions can include large holes, so those remain
subject to the usual per-write checks.

When reading edited files, the driver groups up to sixteen adjacent full
64 KiB blocks into a single journal request. It stops at a gap, a short
record or a change in physical order. Each block still has its own framing,
address, length and SHA-256 check. If any check fails, the read fails and
clears the requested output. Nothing is cached across requests.

The file size reported to Windows is the logical end of the data. A
separate allocation hint is shared by all names and handles of a file
during the session. Setting it below the end truncates the file. Writes
that pass the allocation grow it to the next 4 KiB boundary. A WinFsp
cleanup request can release unused units. This hint does not preallocate
NTFS clusters, guarantee future writes or survive a remount. Each real
write still needs room for the journal and any image quota. See the
[Windows allocation rules](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_allocation_information)
and [WinFsp file size and cleanup callbacks](https://github.com/winfsp/winfsp/blob/master/inc/winfsp/winfsp.h).

Every revision uses the smallest manifest version that fits. The field
widths and digest coverage stay the same across the three versions.

| Manifest | Most page records in one file | Maximum encoded size |
| --- | ---: | ---: |
| `APFSMAN1` | 65,536 | 16 MiB |
| `APFSMAN2` | 262,144 | 16 MiB |
| `APFSMAN3` | 524,288 | 32 MiB |

Version 3 is restricted to local drives that began empty. It allows at
most 32,768 entries and one additional root record. When a checkpoint
or its target exceeds 16 MiB, the delta uses 512-byte segments. All
other pairs keep 256-byte segments. Absolute positions are always in
bytes. A delta is still limited to 1 MiB and references a full checkpoint.

For a version 3 target, a local drive can store small direct deltas 65
through 512 using `COMMIT04`. The seal has the same fields as `COMMIT02`
and allows its original three instructions. All deltas in the interval
point to the same full checkpoint. Reopening reads the seal chain, one
checkpoint and at most one patch. It checks the reconstructed digest.
An earlier version uses the same rules at its own boundary.

The writer limits the extended patch to one payload page plus twice
the full snapshot page count divided by the delta ordinal, rounded down.
The 1 MiB cap still applies. A larger change, a smaller manifest version
or edit 513 starts a new checkpoint. An interrupted save still needs a
complete seal. Readers reject a damaged final page, an early or misplaced
extended seal and runs longer than 512. Older readers reject the new tag.
Ordinary workspaces and fixed-size drives keep the original interval.

A smaller later revision can return to an earlier encoding. Keep a
current reader with the journal. Older readers can refuse a larger
checkpoint or an earlier revision even after a file has been removed.
The `workspace-wide` check covers both directions, the saved checks
for earlier versions and a simulated failure at each flush.

These limits concern the local changes file. They do not raise the
capacity of a new APFS image, change the native import profile or enable
writes to a physical disk.

## Earlier workspace versions

`WorkspaceHistory.Preview` checks a closed local workspace against a single
flat image. It requires complete file allocation information. The bundled
demo lacks those records. The physical drive, device receipt and new volume
workflows have their own rules and cannot use this operation.

Each successful filesystem change can add a commit. A single application
save may produce many commits. The most recent earlier commit could still
hold an unfinished file. The journal does not record a save time or prove
that an older document was complete. Inspect recovered files before use.

The reader walks the commit chain again, opens a bounded read-only view on
the same handle and checks both directory states. It checks the records
through the latest commit, including data that newer versions replaced. The
preview identifies the entire journal and the selected prefix by SHA-256.

The preview can show up to three earlier names that have since changed.
It favors deleted or renamed names and file edits. A metadata update can
also appear. A given path might now contain another file. The comparison
counts visible names, including hard link aliases, and does not inspect the
document format. Keep the preview private if the names are sensitive.

`WorkspaceHistory.SaveAs` requires a fresh match to that preview and a new
`.apfswork` name. It reads the whole source again, copies the selected prefix,
checks the copy and replays it before a non-replacing rename. An interruption
can leave a `.partial` file. Keep the original workspace and image. The copy
still depends on the image and can contain older, deleted data. Compacting a
workspace can discard its history. A torn final write needs the separate
interrupted-workspace recovery path.

### Reading an earlier step of a local drive

For a growing local drive, call `WorkspaceHistory.PreviewLocal` with the
path to the closed workspace and the SHA-256 from its latest clean close.
The review compares both directory states with the local drive limits.
Use the selected step with `LocalDrives.OpenEarlierReadOnly`. This opens
the original starter and entire workspace read-only, checks the current
digest, then projects a bounded prefix into a temporary read-only session.
It rechecks the whole workspace before handing out the session.

`Session.LocalPreviewGeneration` identifies the selected step. A successful
`LocalPreviewChecked` applies to the complete input. The digest of an
earlier prefix cannot establish that the rest of the file is intact.
Dispose the session to release both inputs. No disk image, new workspace
or saved check is created by this operation.

A session opened at an earlier local step uses the **Earlier · Read-only**
volume label for both a drive letter and a temporary folder. The label
omits the transaction ID of the synthetic APFS image. That number would
be the same for every step.

For a managed drive letter, `DriveController.PreviewEarlierLocalAsync`
takes the workspace, the latest saved check and the step to open. It uses
a separate startup request. The worker and manager both require the same
step and the digest of the complete workspace before activation. The
step stays on `DriveStatus.LocalPreviewGeneration` until disconnect.
Current previews and existing image requests omit that field. A worker
that lacks support cannot silently open the latest state.

### Earlier edits backed by a Mac disk

`DeviceWorkspaces.PreviewEarlierAsync` requires the selected volume, the
original partition index, the local changes file and the separate receipt
from a confirmed disconnect. The disk remains read-only. The reader checks
the current catalog and allocation records against the verified partition
before inspecting both journal states. It holds the local source open for
exclusive reading, on storage separate from the source disk. Each operation
waits for the device helper to exit. A fault during shutdown can leave a
file on disk without a confirmed result.

`SaveEarlierAsync` repeats those checks against the exact reviewed step.
It stages a separate file and verifies the directory, content references
and digest before publishing the copy. The original receipt continues to
identify the original journal. Opening the copy requires fresh confirmation
and the verified digest of that copy. Disconnect it to get its own device
receipt. Retain the original partition index for both versions.

## Remembering a device edit in one window

`RecentDeviceEdits` keeps the exact changes file and index paths in memory.
A fresh connection uses the matching companion name. A verified reopen
can use a separately selected index. A caller expecting only a changes
path receives no shortcut for a pair with different names or folders. A new
attempt invalidates the old suggestion for that partition. Recording a
shortcut requires a verified opening, an uninterrupted session and an
acknowledged close. The last observed revision is a lower bound on the
closing revision. A missing drive or a matching filename cannot supply
a receipt.

The disk number and drive letter may change. The current hardware token,
disk geometry, partition, container, checkpoint and volume version must
still match. A suggestion supplies inputs to the usual reopen checks.
It provides no authority to attach a drive or skip verification. Keep a
separate receipt for use after the manager closes.

## Checks you can use

- A **catalog** (`.apfsindex`) is a searchable directory listing. It can expose private names and cannot serve file bytes.
- A **partition index** (`.apfsidx`) binds range checks to a selected source. It is required for supported physical workspaces.
- **Workspace and device receipts** (`.apfsreceipt` and `.apfsdevice`) associate a saved version with its matching inputs. Keep them private and together.
- **Verified copy** compares repeated source reads and the destination readback. An old record describes a previous check. Recheck the saved batch after moving it.
- A **snapshot or checkpoint** identifies an available view. Reused blocks, a missing branch or an ambiguous name can prevent a reliable historical read.

## Code map

| Directory | Responsibility |
| --- | --- |
| [src/Core](../src/Core) | APFS containers, checkpoints, volume trees, metadata, extents and image adapters |
| [src/Device](../src/Device) and [native](../native) | Windows device selection, a scoped read helper and native decoder interfaces |
| [src/Mount](../src/Mount) | WinFsp callbacks, handle lifetimes and workspace operations |
| [src/Reader](../src/Reader) | Source binding, sessions, background drives, image creation and receipts |
| [src/Export](../src/Export) | Copying, manifests, offline catalogs and local verification |
| [src/Desktop](../src/Desktop) and [src/Cli](../src/Cli) | The WPF application and the command line |
| [tests](../tests), [checks](../checks) and [tools](../tools) | Parser and file-system tests, desktop workflows, fixture generation and packaging |

## Release boundaries

The [build guide](../CONTRIBUTING.md) separates generated samples, public
fixtures and live Windows integration. A parser test can verify an image
layout without exercising a Windows driver. A successful Windows round trip
alone cannot establish that every Mac will accept a particular image.
