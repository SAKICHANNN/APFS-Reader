# Contributing

Use generated data for bug reports and automated tests. Try the demo first.
A failing example that others can reproduce without a disk is especially useful.

## Set up a checkout

Use x64 Windows, a local NTFS checkout, Git, Python 3.11+, the .NET 10 SDK,
MSVC x64 build tools with the Windows SDK, and WinFsp 2.x including its
.NET interface. The build finds Visual Studio through `vswhere.exe`.
If needed, set `WinFspDir` to the directory containing `winfsp-msil.dll`.
Run commands from the checkout root in a regular PowerShell session.

```powershell
python -I -B -X utf8 tools/verify.py build --fetch
python -I -B -X utf8 tools/verify.py build
```

The first run can download pinned native sources. The second uses the
local cache. Do not use optimized Python. Assertions are part of the tests.
Use an independent checkout for each concurrent build.

## Pick the smallest relevant test

| Profile | Exercises | Temporary Windows drive letters |
| --- | --- | --- |
| `build` | Native compilation, solution build, component checks and generated samples | None |
| `fixtures` | Public samples, file operations, offline verification, CLI checks and WPF rendering | None |
| `windows` | Live WinFsp and Windows integration, in addition to fixture checks | Yes |

To fetch pinned public test data and run the extended no-mount suite, use
the following command on a fixed local NTFS volume with several GiB free.
Allow additional space for subsequent runs. Test outputs are retained.

```powershell
python -I -B -X utf8 tools/verify.py fixtures --fetch
```

Omit `--fetch` to require a populated cache. The verifier finishes downloads
before starting offline fixture tests. It refuses an inherited
`APFS_LAB_CHECKOUT` that points elsewhere. Test data and logs stay under
`artifacts/`. Look in `artifacts/verification/` for the record from your run.
A nonzero exit means the check failed. Preserve the failing input locally.

### Live integration

Use the `windows` profile only in a dedicated test environment. It creates
temporary drive letters, runs Windows applications and interacts with the
Shell. Close unrelated programs first. Never use a personal disk as a fixture.
Additional driver lab tests require an offline, explicitly selected local
checkout. Do not run them on a shared workstation.

## What to include in a change

- Explain the user-visible behavior, the affected storage boundary and the
  exact tests you ran. Call out skipped live integration tests.
- For file-system operations, cover cancellation and failure as well as a
  successful round trip. Reopen saved results and compare the actual bytes.
- Keep source disks read-only. Do not drop an identity check, reuse an
  existing destination or silently skip a file to make a test pass.
- Keep diagnostic examples synthetic. Never commit device inventories,
  real volume names, logs, media, indexes, receipts or personal paths.
- Keep public docs and commit messages in English. Preserve Unicode tests.
- Review the staged diff. Run `git diff --cached --check` and
  `python -I -B tools/source-scope.py --staged`. For a clean
  committed tree, run the following from PowerShell.

```powershell
python -I -B -X utf8 tools/source-scope.py (git rev-parse HEAD)
```

That check inspects the source export. Review the diff and commit metadata
yourself as well. It cannot prove an archive contains no personal data.

Contributions are made under the project's [GPL-3.0-only license](LICENSE).
Document third-party code and preserve upstream notices.
