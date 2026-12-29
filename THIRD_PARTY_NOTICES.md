# Third-party notices

The original APFS Reader source is distributed under [GPL-3.0-only](LICENSE).
The components below retain their own notices and terms. No third-party
installer, downloaded disk image or prebuilt decoder is tracked here.

## WinFsp

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos

<https://github.com/winfsp/winfsp>

APFS Reader uses the .NET interface of an existing WinFsp installation.
Install WinFsp separately to use drive letters. The application does not
install the WinFsp driver. See the [WinFsp license and exception](https://github.com/winfsp/winfsp/blob/master/License.txt).
A portable build includes the installed license in `runtime/licenses/WinFsp.txt`.

## Native decoders

The [native build](tools/build-native.py) obtains the following sources,
checks the pinned revision or archive digest, and links their decoder code
into `Apfs.Decode.dll`. It copies the corresponding upstream notices alongside
the DLL. Keep those files with any redistributed binaries.

| Project | Source used | Copyright | Notice in the runtime directory |
| --- | --- | --- | --- |
| LZFSE and LZVN | [lzfse/lzfse at e634ca5](https://github.com/lzfse/lzfse/tree/e634ca58b4821d9f3d560cdc6df5dec02ffc93fd) | Copyright (c) 2015-2016, Apple Inc. All rights reserved. | `LICENSE-lzfse.txt` |
| bzip2 | [bzip2 1.0.8](https://sourceware.org/pub/bzip2/bzip2-1.0.8.tar.gz) | Copyright (C) 1996-2019 Julian R Seward. All rights reserved. | `LICENSE-bzip2.txt` |
| XZ Embedded | [tukaani-project/xz-embedded at 52f2742](https://github.com/tukaani-project/xz-embedded/tree/52f2742ffcc8e19ad8fed94c03b8b16337b28bd0) | Copyright (C) The XZ Embedded authors and contributors | `LICENSE-xz-embedded.txt` |

## .NET

Framework-dependent builds use the installed .NET and Windows Desktop
runtimes. Self-contained builds carry their corresponding license and
third-party files in `runtime/licenses/`. See the [.NET runtime](https://github.com/dotnet/runtime)
and [Windows Desktop](https://github.com/dotnet/windowsdesktop) repositories.

## Test data and references

The optional fixtures profile downloads test inputs separately from their
upstream repositories. Check the terms at the source before redistributing
test data. The files are excluded from the Git tree and application packages.

- [dissect.apfs](https://github.com/fox-it/dissect.apfs) supplies APFS test images.
- [go-apfs](https://github.com/blacktop/go-apfs) and [node-udif](https://github.com/mikalv/node-udif) supply DMG examples.
- [libzbitmap](https://github.com/eafer/libzbitmap) supplies bitmap test vectors.
- [Keramics](https://github.com/keramics/keramics) supplies sparse image samples.
- [ewfprobe](https://github.com/abrignoni/ewfprobe) supplies segmented image fixtures.

The build generates its own demo image. The format reference is the
[Apple File System Reference](https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf).
