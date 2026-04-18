# ScribeToPaperless

A Windows virtual printer that sends printed documents directly to a
[paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) instance
over its REST API.

Print from any Windows application → document appears in paperless a
second later. No SaveAs dialogs, no file juggling, no metadata prompts.

## Design

A companion utility to a fork of
[PdfScribe](https://github.com/stchan/PdfScribe) (AGPLv3). PdfScribe
handles the hardest part — being a real Windows printer driver that
turns print jobs into PDFs via Ghostscript. This repo contributes:

- A small CLI, `ScribeToPaperless.exe`, that takes a PDF path, moves it
  into a per-user queue, and uploads everything in the queue to paperless.
- A patch to PdfScribe's `Program.cs` that invokes `ScribeToPaperless.exe`
  instead of popping a SaveAs dialog.
- WiX fragments that extend PdfScribe's installer with a URL + API token
  prompt at install time.

```
    Any Windows app
           │  File → Print → "PDF Scribe"
           ▼
    Microsoft PostScript driver
           │
           ▼
    Redmon (port monitor)
           │
           ▼
    PdfScribe.exe (modified)
           │  Ghostscript → PDF
           ▼
    ScribeToPaperless.exe
           │  moves PDF to queue, POSTs multipart
           ▼
    paperless-ngx  /api/documents/post_document/
```

Uploads are silent. Titles are `Print-<ISO-8601 UTC timestamp>`.
Paperless workflows (Settings → Workflows) are expected to handle
classification, title rewriting, correspondent assignment, etc.

## Features

- **Silent upload** — no dialogs, no notifications at print time.
- **Retry queue** — if paperless is unreachable, the PDF stays in a
  queue under `%LOCALAPPDATA%\ScribeToPaperless\queue\` and every
  subsequent print attempt retries everything in the queue.
- **Per-user config** — `%APPDATA%\ScribeToPaperless\config.json`
  overrides the machine-wide `%ProgramData%\ScribeToPaperless\config.json`,
  which the installer writes.
- **Configurable from the CLI** — `ScribeToPaperless.exe --configure`
  prompts for URL and token, writes the per-user config.
- **Install-time prompt** — MSI asks for URL and token during install;
  leaves them blank if you skip.

## Status

Proof of concept. Works on a single Windows 11 x64 machine with
paperless-ngx 2.x. Not signed. Not tested across users, domains, or
locked-down group policy.

## Install

1. Grab the latest MSI from the releases page.
2. Run it. When prompted, enter your paperless URL and API token.
   (Get a token from paperless: user menu → My Profile → API token →
   "Regenerate".)
3. Print anything to the "PDF Scribe" printer.

If you skipped the dialog at install time, run from any user's shell:

```powershell
& "C:\Program Files\PDF Scribe\ScribeToPaperless.exe" --configure
```

## Build from source

### Prerequisites

- Windows 10/11 x64
- Visual Studio 2022 with the ".NET desktop development" workload
- [FireGiant HeatWave](https://www.firegiant.com/wix/heatwave/) VS extension
  (WiX v4 tooling)
- .NET SDK 8 (for building `ScribeToPaperless`; the exe itself targets
  .NET Framework 4.8)

### Steps

```powershell
git clone --recurse-submodules https://github.com/YOURNAME/ScribeToPaperless.git
cd ScribeToPaperless

# Clone PdfScribe alongside (not as a submodule — you'll be modifying it)
cd ..
git clone --recurse-submodules https://github.com/stchan/PdfScribe.git

# Apply the patch from ScribeToPaperless/PdfScribe-patch.md to
# PdfScribe/PdfScribe/Program.cs and PdfScribe/PdfScribe/App.config
# (manual merge; see that file for the exact edits).

# Copy the WiX fragments into the PdfScribeInstall project and edit
# Product.wxs per ScribeToPaperless/PdfScribeInstall-integration/README.md

# Build the uploader first so the WiX File element can reference it.
cd ScribeToPaperless
dotnet publish -c Release -f net48 -o bin\Release

# Build PdfScribe + modified installer.
cd ..\PdfScribe
# open PdfScribe.sln in Visual Studio, Build → Build Solution (Release, x64)
```

Resulting MSI lands in `PdfScribe/PdfScribeInstall/bin/x64/Release/en-us/`.

## Troubleshooting

**Printed but nothing appears in paperless.** First stop:
`%LOCALAPPDATA%\ScribeToPaperless\upload.log`. The uploader logs every
attempt there. Second stop: `%LOCALAPPDATA%\ScribeToPaperless\queue\`.
Anything sitting there means ghostscript worked but the upload didn't.

**"Waiting for printer connection" dialog.** Usually a stuck spool from
a previous failed job. As admin:

```powershell
Stop-Service Spooler -Force
Remove-Item "$env:SystemRoot\System32\spool\PRINTERS\*" -Force
Start-Service Spooler
```

**Token works from curl but not from here.** Check `PAPERLESS_URL`
doesn't have a trailing slash and uses `https://` not `http://`.
Check the Windows machine's certificate store trusts the paperless
cert if it's self-signed.

**Multiple users on the same machine.** Each Windows user gets their
own `%APPDATA%\ScribeToPaperless\config.json`. Each can run
`--configure` to set their own token (useful if you want each user's
prints to show up as a different paperless user). If no per-user
config exists, the machine-wide one the installer wrote is used.

## Contributing

This is a hobby project. PRs welcome, but response time may be slow.

## License

**AGPL-3.0-or-later**, same as PdfScribe and Ghostscript. The WiX
fragments and the CLI uploader are a single work with the patched
PdfScribe, so the whole thing inherits the license.

See `LICENSE.txt` for the full text. In short: if you run a modified
version of this as a service that other people use over a network,
you owe them the source. For private/personal use there's nothing
to do.

## Acknowledgements

- [stchan/PdfScribe](https://github.com/stchan/PdfScribe) — does all
  the hard work of being a real Windows printer driver.
- [paperless-ngx](https://github.com/paperless-ngx/paperless-ngx) —
  the document management system this bridges to.
- [Ghostscript](https://www.ghostscript.com/) — PostScript-to-PDF
  conversion.
- [Redmon](http://www.columbia.edu/~em36/windows/printing/redmon.html) —
  port monitor (bundled via PdfScribe's submodule).
