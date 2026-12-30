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

## Unicode Character Database

The native filename tables in `src/Reader/Images/Unicode9Data.cs` derive
from [Unicode 9.0.0](https://www.unicode.org/Public/9.0.0/ucd/). The
generator selects assigned scalar ranges and full default case mappings.
Unicode data files carry their own [license](https://www.unicode.org/license.txt).
The following notice applies to that data.

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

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
