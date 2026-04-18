// ScribeToPaperless.cs
//
// CLI bridge between PdfScribe and paperless-ngx.
//
// Invocations:
//   ScribeToPaperless.exe <pdf-path>       Enqueue a PDF and try to flush the queue
//   ScribeToPaperless.exe --flush          Try to upload anything currently in the queue
//   ScribeToPaperless.exe --configure      Interactive CLI to set URL + token
//   ScribeToPaperless.exe --version        Print version
//
// Config precedence (first match wins):
//   1. Env vars:           PAPERLESS_URL, PAPERLESS_TOKEN
//   2. Per-user JSON:      %APPDATA%\ScribeToPaperless\config.json
//   3. Machine-wide JSON:  %ProgramData%\ScribeToPaperless\config.json
//
// Queue directory: %LOCALAPPDATA%\ScribeToPaperless\queue\
// Log file:        %LOCALAPPDATA%\ScribeToPaperless\upload.log

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace ScribeToPaperless
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0)
                {
                    PrintUsage();
                    return 2;
                }

                switch (args[0])
                {
                    case "--configure":
                        return Configure.Run();
                    case "--flush":
                        return FlushQueueOnly();
                    case "--version":
                        Console.WriteLine(Assembly.GetExecutingAssembly()
                            .GetName().Version.ToString());
                        return 0;
                    default:
                        if (args[0].StartsWith("-"))
                        {
                            PrintUsage();
                            return 2;
                        }
                        return EnqueueAndFlush(args[0]);
                }
            }
            catch (Exception ex)
            {
                Log.Error("FATAL: " + ex);
                return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.Error.WriteLine(
                "Usage:\n" +
                "  ScribeToPaperless.exe <pdf-path>     Upload a PDF (and flush queue)\n" +
                "  ScribeToPaperless.exe --flush        Retry everything in the queue\n" +
                "  ScribeToPaperless.exe --configure    Set URL and token interactively\n" +
                "  ScribeToPaperless.exe --version      Show version");
        }

        // === Main path: take the incoming PDF, move it into the queue, flush. ===
        private static int EnqueueAndFlush(string incomingPdf)
        {
            if (!File.Exists(incomingPdf))
            {
                Log.Error("File not found: " + incomingPdf);
                return 3;
            }

            Paths.EnsureDirectories();

            // Move into the queue with a deterministic timestamped name so the
            // paperless title reflects when the user actually printed it, not
            // when the retry eventually succeeded.
            var utc = DateTime.UtcNow;
            var queuedName = utc.ToString("yyyyMMddTHHmmssZ") + "-"
                + Guid.NewGuid().ToString("N").Substring(0, 8) + ".pdf";
            var queuedPath = Path.Combine(Paths.QueueDir, queuedName);

            try
            {
                File.Move(incomingPdf, queuedPath);
                Log.Info($"Queued: {queuedPath} ({new FileInfo(queuedPath).Length} bytes)");
            }
            catch (Exception ex)
            {
                // Move failed — fall back to copy+delete. If we can't even read
                // the file, surface the error and bail.
                try
                {
                    File.Copy(incomingPdf, queuedPath, overwrite: true);
                    try { File.Delete(incomingPdf); }
                    catch (Exception delEx)
                    {
                        Log.Warn($"Copied but couldn't delete source {incomingPdf}: {delEx.Message}");
                    }
                    Log.Info($"Queued (via copy): {queuedPath}");
                }
                catch
                {
                    Log.Error($"Failed to move/copy {incomingPdf} into queue: {ex.Message}");
                    return 4;
                }
            }

            // Now flush the queue. Exit 0 if at least our new doc got through,
            // even if older items failed — the next print will try them again.
            var summary = FlushQueue().GetAwaiter().GetResult();
            Log.Info($"Flush summary: {summary.Uploaded} uploaded, {summary.Failed} failed, " +
                     $"{summary.Remaining} remaining in queue");

            // Only fail if our brand-new job itself didn't upload.
            return summary.NewestUploaded ? 0 : 5;
        }

        private static int FlushQueueOnly()
        {
            Paths.EnsureDirectories();
            var summary = FlushQueue().GetAwaiter().GetResult();
            Log.Info($"Flush-only summary: {summary.Uploaded} uploaded, {summary.Failed} failed, " +
                     $"{summary.Remaining} remaining");
            return 0;
        }

        // === Queue flushing ===
        private class FlushSummary
        {
            public int Uploaded;
            public int Failed;
            public int Remaining;
            public bool NewestUploaded;
        }

        private static async Task<FlushSummary> FlushQueue()
        {
            var summary = new FlushSummary();
            var config = Config.Load();
            if (!config.IsValid)
            {
                Log.Error("No valid config. Run `ScribeToPaperless.exe --configure` or set "
                    + "PAPERLESS_URL and PAPERLESS_TOKEN env vars. "
                    + "Files will stay in the queue.");
                summary.Remaining = Directory.GetFiles(Paths.QueueDir, "*.pdf").Length;
                return summary;
            }

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            var pending = Directory.GetFiles(Paths.QueueDir, "*.pdf")
                .OrderBy(p => p) // filename starts with UTC timestamp, so alpha == chronological
                .ToList();

            if (pending.Count == 0) return summary;

            // The "newest" job for EnqueueAndFlush's return code purposes is the
            // last (lexicographically largest) file.
            var newest = pending.Last();

            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            {
                http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Token", config.Token);

                foreach (var pdfPath in pending)
                {
                    try
                    {
                        var taskId = await UploadOne(http, config.Url, pdfPath)
                            .ConfigureAwait(false);
                        Log.Info($"OK: {Path.GetFileName(pdfPath)} → task {taskId}");
                        TryDelete(pdfPath);
                        summary.Uploaded++;
                        if (pdfPath == newest) summary.NewestUploaded = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Retry later: {Path.GetFileName(pdfPath)}: {ex.Message}");
                        summary.Failed++;
                    }
                }
            }

            summary.Remaining = Directory.GetFiles(Paths.QueueDir, "*.pdf").Length;
            return summary;
        }

        private static async Task<string> UploadOne(HttpClient http, string baseUrl, string pdfPath)
        {
            // Reconstruct the UTC timestamp from the filename prefix so the
            // paperless title matches when the user actually printed.
            var fileName = Path.GetFileName(pdfPath);
            var stamp = fileName.Length >= 16 ? fileName.Substring(0, 16) : null;
            string title, created;
            if (stamp != null && DateTime.TryParseExact(stamp, "yyyyMMddTHHmmssZ",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal |
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                title = "Print-" + parsed.ToString("yyyy-MM-ddTHH-mm-ssZ");
                created = parsed.ToString("yyyy-MM-dd HH:mm:ss") + "+00:00";
            }
            else
            {
                var now = DateTime.UtcNow;
                title = "Print-" + now.ToString("yyyy-MM-ddTHH-mm-ssZ");
                created = now.ToString("yyyy-MM-dd HH:mm:ss") + "+00:00";
            }

            using (var form = new MultipartFormDataContent())
            using (var fileStream = File.OpenRead(pdfPath))
            {
                var fileContent = new StreamContent(fileStream);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                form.Add(fileContent, "document", fileName);
                form.Add(new StringContent(title), "title");
                form.Add(new StringContent(created), "created");

                var endpoint = baseUrl.TrimEnd('/') + "/api/documents/post_document/";
                using (var resp = await http.PostAsync(endpoint, form).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception(
                            $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {body}");
                    return body.Trim('"', ' ', '\r', '\n');
                }
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) { Log.Warn("Could not delete queued file: " + ex.Message); }
        }
    }

    // ------------- helpers -------------

    internal static class Paths
    {
        public static readonly string AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ScribeToPaperless");

        public static readonly string QueueDir = Path.Combine(AppDataDir, "queue");
        public static readonly string LogFile = Path.Combine(AppDataDir, "upload.log");

        public static readonly string UserConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ScribeToPaperless", "config.json");

        public static readonly string MachineConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ScribeToPaperless", "config.json");

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(AppDataDir);
            Directory.CreateDirectory(QueueDir);
        }
    }

    internal class Config
    {
        public string Url;
        public string Token;
        public bool IsValid =>
            !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Token);

        public static Config Load()
        {
            // 1. environment
            var envUrl = Environment.GetEnvironmentVariable("PAPERLESS_URL");
            var envTok = Environment.GetEnvironmentVariable("PAPERLESS_TOKEN");
            if (!string.IsNullOrWhiteSpace(envUrl) && !string.IsNullOrWhiteSpace(envTok))
                return new Config { Url = envUrl.Trim(), Token = envTok.Trim() };

            // 2. per-user
            var userConfig = ReadJson(Paths.UserConfigPath);
            if (userConfig != null && userConfig.IsValid) return userConfig;

            // 3. machine-wide
            var machineConfig = ReadJson(Paths.MachineConfigPath);
            if (machineConfig != null && machineConfig.IsValid) return machineConfig;

            return new Config();
        }

        public static void SaveUser(Config cfg)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Paths.UserConfigPath));
            File.WriteAllText(Paths.UserConfigPath, ToJson(cfg));
        }

        private static Config ReadJson(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var text = File.ReadAllText(path);
                var url = ExtractJsonString(text, "url");
                var tok = ExtractJsonString(text, "token");
                return new Config { Url = url, Token = tok };
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to read config at {path}: {ex.Message}");
                return null;
            }
        }

        private static string ToJson(Config cfg) =>
            "{\n" +
            "  \"url\": \""   + JsonEscape(cfg.Url ?? "")   + "\",\n" +
            "  \"token\": \"" + JsonEscape(cfg.Token ?? "") + "\"\n" +
            "}\n";

        // Hand-rolled minimal JSON helpers so we don't pull in Newtonsoft
        // or the oddly-missing-on-net48 System.Text.Json.
        private static string JsonEscape(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"':  sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string ExtractJsonString(string json, string key)
        {
            // Looks for `"key"` then the next quoted string. Not a general
            // JSON parser, but sufficient for our 2-key config files.
            var needle = "\"" + key + "\"";
            var i = json.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return null;
            i = json.IndexOf('"', i + needle.Length);
            if (i < 0) return null;
            i++;
            var sb = new StringBuilder();
            while (i < json.Length)
            {
                var c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    var next = json[i + 1];
                    switch (next)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'u':
                            if (i + 5 < json.Length)
                            {
                                var hex = json.Substring(i + 2, 4);
                                if (int.TryParse(hex,
                                    System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out var code))
                                {
                                    sb.Append((char)code);
                                    i += 4; // skip the 4 hex digits; +2 for \u added below
                                }
                            }
                            break;
                        default: sb.Append(next); break;
                    }
                    i += 2;
                }
                else if (c == '"') return sb.ToString();
                else { sb.Append(c); i++; }
            }
            return null; // unterminated
        }
    }

    internal static class Configure
    {
        public static int Run()
        {
            Console.WriteLine("ScribeToPaperless configuration");
            Console.WriteLine("(values will be saved to " + Paths.UserConfigPath + ")");
            Console.WriteLine();

            var existing = Config.Load();
            var defaultUrl = existing.Url;
            var promptUrl = string.IsNullOrWhiteSpace(defaultUrl)
                ? "Paperless URL (e.g. https://paperless.example.com): "
                : $"Paperless URL [{defaultUrl}]: ";

            Console.Write(promptUrl);
            var url = (Console.ReadLine() ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url)) url = defaultUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                Console.Error.WriteLine("URL required. Aborting.");
                return 2;
            }

            Console.Write("API token: ");
            var token = ReadMasked();
            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Error.WriteLine("Token required. Aborting.");
                return 2;
            }

            Config.SaveUser(new Config { Url = url, Token = token });
            Console.WriteLine();
            Console.WriteLine("Saved. Test with a print, or try:");
            Console.WriteLine("  ScribeToPaperless.exe --flush");
            return 0;
        }

        private static string ReadMasked()
        {
            // Mask tokens at the console. Falls back to plain read if console
            // isn't a TTY (e.g. being piped or run from MSI custom action).
            try
            {
                var sb = new StringBuilder();
                while (true)
                {
                    var k = Console.ReadKey(intercept: true);
                    if (k.Key == ConsoleKey.Enter) { Console.WriteLine(); break; }
                    if (k.Key == ConsoleKey.Backspace)
                    {
                        if (sb.Length > 0) sb.Length--;
                        continue;
                    }
                    if (k.KeyChar >= 0x20) sb.Append(k.KeyChar);
                }
                return sb.ToString().Trim();
            }
            catch
            {
                return (Console.ReadLine() ?? "").Trim();
            }
        }
    }

    internal static class Log
    {
        private static readonly object Lock = new object();

        public static void Info(string msg)  => Write("INFO",  msg);
        public static void Warn(string msg)  => Write("WARN",  msg);
        public static void Error(string msg) => Write("ERROR", msg);

        private static void Write(string level, string msg)
        {
            var line = $"{DateTime.UtcNow:O}  {level}  {msg}";
            try { Console.Error.WriteLine(line); } catch { }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.LogFile));
                lock (Lock) { File.AppendAllText(Paths.LogFile, line + Environment.NewLine); }
            }
            catch { }
        }
    }
}
