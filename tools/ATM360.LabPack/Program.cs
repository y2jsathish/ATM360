using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atm360.LabPack;

/// <summary>
/// ATM360-LabPack.exe: a small helper for the Phase 20 lab test pack (docs/architecture/phase20/lab-pack). Test data only.
/// Writes only inside the folders you name. It never deletes a file, never overwrites a file, and the API checks are GET requests that change nothing.
/// TLS validation is never turned off: if this machine does not trust the lab CA, the API checks say so and stop.
/// </summary>
internal static class Program
{
    private const string PullFile = "ATM360 lab pull test file\r\nThis file contains no customer data.\r\nLine 3 of 3\r\n";
    private const string PushFile = "ATM360 lab push test file\r\nThis file contains no customer data.\r\nIf you can read this on the ATM, push worked.\r\n";
    private const string EjBlock1 = "ATM360 EJ test record 0001 power-up check OK\r\nATM360 EJ test record 0002 test card 4111111111111111 inserted\r\nATM360 EJ test record 0003 test card 4111 1111 1111 1111 again with spaces\r\nATM360 EJ test record 0004 non-card number 1234567890123456 must stay unchanged\r\nATM360 EJ test record 0005 end of first block\r\n";
    private const string EjBlock2 = "ATM360 EJ test record 0006 second block after restart\r\nATM360 EJ test record 0007 second block line two\r\n";
    private static readonly string[] Forbidden = ["device.reset", "os.reboot", "shell", "exec", "powershell", "cmd"];
    private static readonly string[] LogNeedles = ["ATM360 EJ test record", "4111"];
    private static int pass, fail;
    private static readonly StringBuilder Report = new();

    private static int Main(string[] args)
    {
        var interactive = args.Length == 0 && !Console.IsInputRedirected;
        int rc;
        try { rc = interactive ? Menu() : Dispatch(args); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or ArgumentException)
        {
            Say("ERROR: " + e.Message);
            rc = 1;
        }

        if (Report.Length > 0)
        {
            var path = Path.Combine(Environment.CurrentDirectory, $"lab-pack-results-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, Report.ToString());
            Console.WriteLine($"\nA copy of this output was saved to {path}");
        }

        if (interactive) { Console.WriteLine("\nPress Enter to close."); Console.ReadLine(); }
        return rc;
    }

    private static int Menu()
    {
        Console.WriteLine("ATM360 lab pack helper (test data only)\n");
        while (true)
        {
            Console.WriteLine("\n 1  Prepare the ATM test folders and files");
            Console.WriteLine(" 2  Prepare the server test folders, audit key file and upload files");
            Console.WriteLine(" 3  Append EJ test block 1 to the ATM test journal");
            Console.WriteLine(" 4  Append EJ test block 2");
            Console.WriteLine(" 5  Check the ATM files (pull source, push result)");
            Console.WriteLine(" 6  Scan log folders for test text (must find none)");
            Console.WriteLine(" 7  Read-only API checks");
            Console.WriteLine(" 0  Exit");
            switch (Ask("Choose"))
            {
                case "1": PrepareAtm(Ask("ATM lab folder", @"C:\ATM360Lab")); break;
                case "2": PrepareServer(Ask("Server lab folder", @"D:\ATM360\lab"), Ask("EJ audit key file", @"D:\ATM360\ej-access.key")); break;
                case "3": AppendEj(Ask("ATM lab folder", @"C:\ATM360Lab"), 1); break;
                case "4": AppendEj(Ask("ATM lab folder", @"C:\ATM360Lab"), 2); break;
                case "5": CheckFiles(Ask("ATM lab folder", @"C:\ATM360Lab")); break;
                case "6": ScanLogs(Ask("Log folders, separated by ;").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "7": ApiChecks(Ask("API base address, e.g. https://desktop-8fpju0l:5002"), Secret("Bearer token (hidden)")).GetAwaiter().GetResult(); break;
                case "0": return fail == 0 ? 0 : 1;
                default: Say("Choose a number from the list."); break;
            }
        }
    }

    private static int Dispatch(string[] a)
    {
        string Opt(string name, string fallback) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback; }
        switch (a[0])
        {
            case "prepare-atm": PrepareAtm(Opt("--root", @"C:\ATM360Lab")); break;
            case "prepare-server": PrepareServer(Opt("--root", @"D:\ATM360\lab"), Opt("--key-file", @"D:\ATM360\ej-access.key")); break;
            case "ej-append": AppendEj(Opt("--root", @"C:\ATM360Lab"), Opt("--block", "1") == "2" ? 2 : 1); break;
            case "check-files": CheckFiles(Opt("--root", @"C:\ATM360Lab")); break;
            case "scan-logs": ScanLogs(a.Skip(1).ToArray()); break;
            case "api": ApiChecks(Opt("--url", string.Empty), Environment.GetEnvironmentVariable("ATM360_LAB_TOKEN") ?? Opt("--token", string.Empty)).GetAwaiter().GetResult(); break;
            default:
                Say("Commands: prepare-atm, prepare-server, ej-append --block 1|2, check-files, scan-logs <folder>..., api --url <base> (token in ATM360_LAB_TOKEN). Add --root <folder> where shown.");
                return 2;
        }

        return fail == 0 ? 0 : 1;
    }

    private static void PrepareAtm(string root)
    {
        foreach (var d in new[] { "Logs", "Inbox", "EJ" }) { Directory.CreateDirectory(Path.Combine(root, d)); }
        WriteNew(Path.Combine(root, "Logs", "pull-test.log"), PullFile);
        Say($"Created {Path.Combine(root, "Logs")}, {Path.Combine(root, "Inbox")} and {Path.Combine(root, "EJ")}.");
        Say("Point the agent's FileTransfer roots at Logs (read only) and Inbox (AllowWrite), and the EJ root at EJ, as in the lab guide, then restart the agent.");
    }

    private static void PrepareServer(string root, string keyFile)
    {
        foreach (var d in new[] { "outbound", "transfers", "upload-files" }) { Directory.CreateDirectory(Path.Combine(root, d)); }
        WriteNew(Path.Combine(root, "upload-files", "push-test.txt"), PushFile);
        if (File.Exists(keyFile)) { Say($"Kept the existing key file {keyFile}."); }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFile))!);
            File.WriteAllText(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            Say($"Created the EJ access audit key {keyFile}. Allow only the API service account to read it, and back it up with the database.");
        }

        Say($"Upload {Path.Combine(root, "upload-files", "push-test.txt")} on the portal's File transfers page (Push library). Its SHA-256 is {Sha(Encoding.UTF8.GetBytes(PushFile))} if the file was not changed.");
    }

    private static void AppendEj(string root, int block)
    {
        var dir = Path.Combine(root, "EJ");
        if (!Directory.Exists(dir)) { throw new InvalidOperationException($"{dir} does not exist. Run the ATM preparation first."); }
        var path = Path.Combine(dir, "TEST.jrn");
        File.AppendAllText(path, block == 1 ? EjBlock1 : EjBlock2, Encoding.Latin1);
        Say($"Appended test block {block} to {path}. Wait about 30 seconds, then look at the portal's EJ page.");
    }

    private static void CheckFiles(string root)
    {
        var pull = Path.Combine(root, "Logs", "pull-test.log");
        Check("Pull source file exists and is unchanged", File.Exists(pull) && File.ReadAllText(pull) == PullFile, pull);
        var pushed = Path.Combine(root, "Inbox", "push-test.txt");
        if (File.Exists(pushed)) { Check("Pushed file arrived with the expected content", File.ReadAllText(pushed) == PushFile, $"SHA-256 {Sha(File.ReadAllBytes(pushed))}"); }
        else { Say("INFO  No pushed file in Inbox yet (expected before test L11)."); }
        var leftovers = Directory.Exists(Path.Combine(root, "Inbox")) ? Directory.GetFiles(Path.Combine(root, "Inbox"), "*.part").Length : 0;
        Check("No half-written .part files left in Inbox", leftovers == 0, $"{leftovers} found");
        var ej = Path.Combine(root, "EJ", "TEST.jrn");
        if (File.Exists(ej)) { Check("EJ test journal still present (the agent never deletes it)", true, $"{new FileInfo(ej).Length} bytes"); }
    }

    private static void ScanLogs(string[] folders)
    {
        if (folders.Length == 0) { Say("Give at least one log folder."); fail++; return; }
        foreach (var f in folders)
        {
            if (!Directory.Exists(f)) { Check($"Log folder exists: {f}", false, "not found"); continue; }
            var hits = new List<string>();
            foreach (var file in Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories).Where(x => new FileInfo(x).Length < 500L * 1024 * 1024))
            {
                try
                {
                    using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var r = new StreamReader(s, Encoding.Latin1);
                    string? line; var n = 0;
                    while ((line = r.ReadLine()) is not null) { n++; if (LogNeedles.Any(x => line.Contains(x, StringComparison.Ordinal))) { hits.Add($"{file}:{n}"); break; } }
                }
                catch (IOException) { Say($"WARN  Could not read {file}"); }
            }

            Check($"No test journal text in logs under {f}", hits.Count == 0, hits.Count == 0 ? "clean" : "found in " + string.Join(", ", hits.Take(5)));
        }
    }

    private static async Task ApiChecks(string url, string token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps) { Say("Give the API address, starting with https://."); fail++; return; }
        if (string.IsNullOrWhiteSpace(token)) { Say("A bearer token is needed (set ATM360_LAB_TOKEN)."); fail++; return; }
        using var http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        try
        {
            var cat = await GetJson(http, "api/v1/operations/catalogue");
            if (cat is { ValueKind: JsonValueKind.Array } c)
            {
                var enabled = c.EnumerateArray().Where(e => e.GetProperty("enabled").GetBoolean()).Select(e => e.GetProperty("type").GetString() ?? string.Empty).Order().ToList();
                Say("INFO  Enabled types: " + string.Join(", ", enabled));
                var bad = c.EnumerateArray().Select(e => e.GetProperty("type").GetString() ?? string.Empty).Where(t => Forbidden.Any(x => t.Contains(x, StringComparison.OrdinalIgnoreCase))).ToList();
                Check("L02 catalogue has no reset, reboot or shell type", bad.Count == 0, bad.Count == 0 ? "none" : string.Join(", ", bad));
            }

            var audit = await GetJson(http, "api/v1/operations/audit/verify");
            Check("L05 command audit chain is intact", audit is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("intact", out var ok) && ok.GetBoolean(), audit?.ToString() ?? "no answer");
            var ej = await GetJson(http, "api/v1/ej/access-audit/verify");
            Check("L20 EJ access audit chain is intact", ej is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty("ok", out var eok) && eok.GetBoolean(), ej?.ToString() ?? "no answer");
            var lib = await GetJson(http, "api/v1/operations/transfer-library");
            if (lib is { ValueKind: JsonValueKind.Array } l) { Say($"INFO  Push library holds {l.GetArrayLength()} file(s): " + string.Join("; ", l.EnumerateArray().Select(f => $"{f.GetProperty("name").GetString()} {f.GetProperty("sha256").GetString()}"))); }
            var tr = await GetJson(http, "api/v1/operations/transfers");
            if (tr is { ValueKind: JsonValueKind.Array } t) { Say($"INFO  {t.GetArrayLength()} transfer(s): " + string.Join("; ", t.EnumerateArray().Take(10).Select(x => $"{x.GetProperty("direction").GetString()} {x.GetProperty("relativeName").GetString()} {x.GetProperty("state").GetString()}"))); }
            var src = await GetJson(http, "api/v1/ej/sources");
            if (src is { ValueKind: JsonValueKind.Array } s) { Say($"INFO  {s.GetArrayLength()} EJ source(s): " + string.Join("; ", s.EnumerateArray().Select(x => $"{x.GetProperty("terminalId").GetString()}/{x.GetProperty("sourceFileName").GetString()} batches={x.GetProperty("batches").GetInt64()} gaps={x.GetProperty("gapBatches").GetInt64()}"))); }
        }
        catch (HttpRequestException e)
        {
            Check("API reachable with a trusted certificate", false, e.InnerException?.Message ?? e.Message);
        }
    }

    private static async Task<JsonElement?> GetJson(HttpClient http, string path)
    {
        using var r = await http.GetAsync(path);
        if (!r.IsSuccessStatusCode) { Check($"GET {path}", false, $"HTTP {(int)r.StatusCode}"); return null; }
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void WriteNew(string path, string content)
    {
        if (File.Exists(path)) { Say($"Kept the existing {path} (this tool never overwrites)."); return; }
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static void Check(string name, bool ok, string detail)
    {
        if (ok) { pass++; } else { fail++; }
        Say($"{(ok ? "PASS" : "FAIL")}  {name} ({detail})");
    }

    private static void Say(string line) { Console.WriteLine(line); Report.AppendLine(line); }

    private static string Ask(string prompt, string? fallback = null)
    {
        Console.Write(fallback is null ? $"{prompt}: " : $"{prompt} [{fallback}]: ");
        var v = Console.ReadLine()?.Trim();
        return string.IsNullOrEmpty(v) ? fallback ?? string.Empty : v;
    }

    private static string Secret(string prompt)
    {
        Console.Write(prompt + ": ");
        var sb = new StringBuilder();
        while (Console.ReadKey(true) is var k && k.Key != ConsoleKey.Enter)
        {
            if (k.Key == ConsoleKey.Backspace && sb.Length > 0) { sb.Length--; }
            else if (!char.IsControl(k.KeyChar)) { sb.Append(k.KeyChar); }
        }

        Console.WriteLine();
        return sb.ToString();
    }
}
