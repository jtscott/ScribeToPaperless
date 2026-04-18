# PdfScribe/Program.cs patch

Replace the `try { ... }` block in `Main()` that contains the ghostscript
call. This version hands the PDF to ScribeToPaperless.exe (configurable via
`PostProcessExe` app setting, default: installed alongside PdfScribe.exe).

## Prerequisites

- `<Reference Include="System.Configuration" />` in `PdfScribe.csproj`.
- `<appSettings>` block in `PdfScribe.exe.config` (see below).

## Program.cs — replace the try block

Replace this:

```csharp
            try
            {
                using (BinaryReader standardInputReader = new BinaryReader(Console.OpenStandardInput()))
                {
                    using (FileStream standardInputFile = new FileStream(standardInputFilename, FileMode.Create, FileAccess.ReadWrite))
                    {
                        standardInputReader.BaseStream.CopyTo(standardInputFile);
                    }
                }

                StripNoDistill(standardInputFilename);

                if (GetPdfOutputFilename(ref outputFilename))
                {
                    // Remove the existing PDF file if present
                    File.Delete(outputFilename);
                    // Only set absolute minimum parameters, let the postscript input
                    // dictate as much as possible
                    String[] ghostScriptArguments = { "-dBATCH", "-dNOPAUSE", "-dSAFER", "-dAutoRotatePages=/None",  "-sDEVICE=pdfwrite", String.Format("-sOutputFile={0}", outputFilename), standardInputFilename, "-c", @"[/Creator(PdfScribe " + Assembly.GetExecutingAssembly().GetName().Version + " (PSCRIPT5)) /DOCINFO pdfmark", "-f"};
                    GhostScript64.CallAPI(ghostScriptArguments);
                    DisplayPdf(outputFilename);
                }
            }
```

With this:

```csharp
            try
            {
                using (BinaryReader standardInputReader = new BinaryReader(Console.OpenStandardInput()))
                {
                    using (FileStream standardInputFile = new FileStream(standardInputFilename, FileMode.Create, FileAccess.ReadWrite))
                    {
                        standardInputReader.BaseStream.CopyTo(standardInputFile);
                    }
                }

                StripNoDistill(standardInputFilename);

                // --- ScribeToPaperless integration ---
                // Always write to a private temp PDF and hand off to the uploader.
                // No SaveAs dialog, no viewer.
                outputFilename = Path.Combine(
                    Path.GetTempPath(),
                    "pdfscribe-" + Guid.NewGuid().ToString("N") + ".pdf");

                String[] ghostScriptArguments = { "-dBATCH", "-dNOPAUSE", "-dSAFER", "-dAutoRotatePages=/None",  "-sDEVICE=pdfwrite", String.Format("-sOutputFile={0}", outputFilename), standardInputFilename, "-c", @"[/Creator(PdfScribe " + Assembly.GetExecutingAssembly().GetName().Version + " (PSCRIPT5)) /DOCINFO pdfmark", "-f"};
                GhostScript64.CallAPI(ghostScriptArguments);

                InvokeUploader(outputFilename);
                // --- end integration ---
            }
```

## Program.cs — add the helper method

Add this inside the `Program` class (anywhere in the partial class — the
existing file is fine):

```csharp
        private static void InvokeUploader(string pdfPath)
        {
            // Default to an exe sitting next to PdfScribe.exe.
            string defaultPath = Path.Combine(
                Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "",
                "ScribeToPaperless.exe");

            string uploaderExe = System.Configuration.ConfigurationManager.AppSettings["PostProcessExe"];
            if (string.IsNullOrWhiteSpace(uploaderExe)) uploaderExe = defaultPath;

            if (!File.Exists(uploaderExe))
            {
                logEventSource.TraceEvent(TraceEventType.Error, 0,
                    "ScribeToPaperless.exe not found at " + uploaderExe +
                    ". PDF left at " + pdfPath);
                return;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = uploaderExe,
                    Arguments = "\"" + pdfPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                logEventSource.TraceEvent(TraceEventType.Error, 0,
                    "Failed to launch ScribeToPaperless: " + ex);
            }
        }
```

Don't forget `using System.Diagnostics;` at the top of the file (it's
already there in the upstream file, but worth double-checking).

## PdfScribe.exe.config changes

Add inside `<configuration>`, after `</startup>`:

```xml
  <appSettings>
    <!-- Optional. If unset, PdfScribe looks for ScribeToPaperless.exe
         in the same folder as PdfScribe.exe, which is where the MSI puts it. -->
    <!-- <add key="PostProcessExe" value="C:\Program Files\PDF Scribe\ScribeToPaperless.exe" /> -->
  </appSettings>
```

Note: `AskUserForOutputFilename`, `OpenAfterCreating`, and `OutputFile`
in the existing `applicationSettings` block are now ignored. You can
leave them or remove them.
