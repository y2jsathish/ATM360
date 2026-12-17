using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Atm360.AtmCheck;

/// <summary>
/// ATM360-AtmCheck.exe: runs on the ATM. Default = read-only check of everything the agent needs to talk to the DEV server.
/// --setup additionally imports the DEV CA and client certificate and writes the Transport block (after asking). Validation is never disabled:
/// the server certificate is checked against the Windows store exactly as the agent does it.
/// </summary>
internal static class Program
{
    private const string ServiceName = "ATM360Agent";
    private static readonly string ConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ATM360", "appsettings.Local.json");
    private static int pass, warn, fail;
    private static StreamWriter? log;
    private static bool assumeYes;

    private static int Main(string[] args)
    {
        var rc = 1;
        try { rc = Run(args); }
        catch (Exception e) { Console.WriteLine("\nERROR: stopped unexpectedly: " + e.Message); Log("EXCEPTION " + e); }
        if (!assumeYes && !Console.IsInputRedirected) { Console.WriteLine($"\nEnded with code {rc}. Press Enter to close this window."); Console.ReadLine(); }
        return rc;
    }

    private static int Run(string[] args)
    {
        string? host = null, terminal = "DN200V-LAB01", folder = null; var port = 5001; var setup = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--setup": setup = true; break;
                case "--yes": assumeYes = true; break;
                case "--host" when i + 1 < args.Length: host = args[++i]; break;
                case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
                case "--terminal" when i + 1 < args.Length: terminal = args[++i]; break;
                case "--files" when i + 1 < args.Length: folder = args[++i]; break;
                default:
                    Console.WriteLine("ATM360-AtmCheck.exe [--setup] [--host <server name>] [--port 5001] [--terminal DN200V-LAB01] [--files <folder with dev-ca.crt and client-*.pfx>] [--yes]\n  no option  read-only check of this ATM\n  --setup    import the DEV certificates and write the Transport settings first (asks before each change)");
                    return args[i] is "-h" or "--help" or "/?" ? 0 : 2;
            }
        }
        Console.WriteLine("ATM360 ATM check (DEV). Sends no transaction or command and never touches XFS hardware.\n");
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("Run this on the ATM (Windows)."); return 2; }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ATM360", "logs");
        Directory.CreateDirectory(dir);
        var logFile = Path.Combine(dir, $"atmcheck-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        log = new StreamWriter(logFile) { AutoFlush = true };
        Console.WriteLine($"Log: {logFile}\n");

        host ??= Ask("Server name (as in the server certificate, e.g. desktop-8fpju0l)", ReadConfig()?.Host);
        if (string.IsNullOrWhiteSpace(host)) return Fail("No server name given.");
        if (Uri.CheckHostName(host) == UriHostNameType.IPv4 || Uri.CheckHostName(host) == UriHostNameType.IPv6)
            Console.WriteLine("  note: an IP address will not match the server certificate; use the server's name.");

        if (setup) { var s = Setup(host, port, terminal!, folder); if (s != 0) return s; Console.WriteLine(); }

        Check(host, port, terminal!);
        Console.WriteLine($"\nResult: {pass} passed, {warn} warnings, {fail} failed.");
        Console.WriteLine(fail == 0 ? "The ATM side looks ready. Heartbeats should appear on the server within about a minute (core.Heartbeat)." : "Fix the FAIL lines above (each says what to do), then run this again.");
        return fail == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- checks
    private static void Check(string host, int port, string terminal)
    {
        var cfg = ReadConfig();
        // 1 agent service
        var qc = Sc("qc " + ServiceName);
        string? exe = null;
        if (qc.Contains("does not exist", StringComparison.OrdinalIgnoreCase) || qc.Contains("1060")) Bad("agent service", $"Service {ServiceName} not found: install the agent first (deploy\\atm, MSI).");
        else
        {
            var line = qc.Split('\n').FirstOrDefault(l => l.Contains("BINARY_PATH_NAME"));
            exe = line is null ? null : line[(line.IndexOf(':') + 1)..].Trim().Trim('"');
            if (exe is not null && exe.Contains(".exe", StringComparison.OrdinalIgnoreCase)) exe = exe[..(exe.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + 4)].Trim('"');
            var st = Sc("query " + ServiceName);
            if (st.Contains("RUNNING")) Ok("agent service", $"{ServiceName} is running ({exe})"); else Bad("agent service", $"{ServiceName} is not running. After the checks below pass: Restart-Service {ServiceName}.");
        }
        // 2 config
        if (cfg is null) Bad("transport config", $"{ConfigPath} not found or has no Transport block. Run: ATM360-AtmCheck.exe --setup");
        else
        {
            if (!cfg.Enabled) Bad("transport config", "Transport.Enabled is false (agent runs local-only). Set it to true (or run --setup).");
            else Ok("transport config", $"enabled, ServerUrl {cfg.Url}, TerminalId {cfg.Terminal}");
            if (!string.Equals(cfg.Terminal, terminal, StringComparison.OrdinalIgnoreCase)) Bad("terminal id", $"config TerminalId '{cfg.Terminal}' is not '{terminal}'.");
            if (cfg.Host is not null && !string.Equals(cfg.Host, host, StringComparison.OrdinalIgnoreCase)) Bad("server url", $"config points to '{cfg.Host}' but you are checking '{host}'.");
            if (cfg.Port is not null && cfg.Port != port) Bad("server url", $"config port is {cfg.Port}, expected {port}.");
        }
        // 3 certificates
        var thumb = cfg?.Thumbprint;
        X509Certificate2? client = null;
        using (var my = new X509Store(StoreName.My, StoreLocation.LocalMachine)) using (var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
        {
            my.Open(OpenFlags.ReadOnly); root.Open(OpenFlags.ReadOnly);
            if (string.IsNullOrWhiteSpace(thumb)) Bad("client certificate", "No CertificateThumbprint in the config.");
            else
            {
                client = my.Certificates.OfType<X509Certificate2>().FirstOrDefault(c => string.Equals(c.Thumbprint, thumb.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
                if (client is null) Bad("client certificate", $"Thumbprint {thumb} is not in LocalMachine\\My. Import client-{terminal}.pfx there (or run --setup).");
                else
                {
                    var cn = client.GetNameInfo(X509NameType.SimpleName, false);
                    if (!string.Equals(cn, terminal, StringComparison.OrdinalIgnoreCase)) Bad("client certificate", $"CN is '{cn}', must be '{terminal}'.");
                    else if (!client.HasPrivateKey) Bad("client certificate", "Certificate has no private key; import the .pfx, not the .crt.");
                    else if (client.NotAfter < DateTime.Now || client.NotBefore > DateTime.Now) Bad("client certificate", $"Not valid now (valid {client.NotBefore:yyyy-MM-dd} to {client.NotAfter:yyyy-MM-dd}).");
                    else Ok("client certificate", $"CN={cn}, private key present, valid until {client.NotAfter:yyyy-MM-dd}");
                    if (client.NotAfter < DateTime.Now.AddDays(30) && client.NotAfter >= DateTime.Now) Warn("client certificate", "expires within 30 days");
                }
            }
            var issuer = client?.Issuer;
            var ca = issuer is null ? null : root.Certificates.OfType<X509Certificate2>().FirstOrDefault(c => c.Subject == issuer);
            if (client is not null && ca is null) Bad("CA trust", $"The issuer ({issuer}) is not in LocalMachine\\Root, so the server certificate will not be trusted. Import dev-ca.crt there (or run --setup).");
            else if (ca is not null) Ok("CA trust", $"issuer {ca.Subject} is trusted on this ATM");
        }
        // 4 network
        System.Net.IPAddress[] ips = [];
        try { ips = System.Net.Dns.GetHostAddresses(host); Ok("name resolution", $"{host} -> {string.Join(", ", ips.Select(a => a.ToString()))}"); }
        catch (Exception e) { Bad("name resolution", $"Cannot resolve {host} ({e.Message}). Add it to C:\\Windows\\System32\\drivers\\etc\\hosts or DNS."); }
        if (ips.Length == 0) return;
        try
        {
            using var tcp = new TcpClient(); var t = tcp.ConnectAsync(host, port); if (!t.Wait(5000)) throw new TimeoutException("no answer in 5 s");
            Ok("tcp port", $"{host}:{port} reachable");
        }
        catch (Exception e) { Bad("tcp port", $"Cannot connect to {host}:{port} ({Inner(e)}). Check the server firewall rule \"ATM360 Agent site\" and any network firewall."); return; }
        // 5 mutual TLS handshake + clock
        TlsProbe(host, port, client, Enum.TryParse<X509RevocationMode>(cfg?.Revocation, true, out var rm) ? rm : X509RevocationMode.Online);
    }

    private static void TlsProbe(string host, int port, X509Certificate2? client, X509RevocationMode revocation)
    {
        try
        {
            using var tcp = new TcpClient(); tcp.ConnectAsync(host, port).Wait(5000);
            using var ssl = new SslStream(tcp.GetStream(), false);
            var opts = new SslClientAuthenticationOptions { TargetHost = host, ClientCertificates = client is null ? null : new X509CertificateCollection { client }, CertificateRevocationCheckMode = revocation };
            // default validation = Windows chain + name check; nothing is disabled
            ssl.AuthenticateAsClientAsync(opts).Wait(8000);
            var sc = ssl.RemoteCertificate is null ? "?" : new X509Certificate2(ssl.RemoteCertificate).Subject;
            Ok("server certificate", $"trusted and matches {host} ({sc}); TLS {ssl.SslProtocol}; revocation check: {revocation} (same as the agent)");
            if (client is null) { Warn("mutual TLS", "skipped: no usable client certificate"); return; }
            var req = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");
            ssl.Write(req); ssl.Flush();
            var buf = new byte[4096]; var n = ssl.Read(buf, 0, buf.Length);
            var head = Encoding.ASCII.GetString(buf, 0, Math.Max(n, 0));
            var status = head.Split('\n').FirstOrDefault()?.Trim() ?? "(no response)";
            if (n <= 0) Bad("mutual TLS", "Server closed the connection after the handshake: it did not accept the client certificate (wrong CA, wrong CN or not registered).");
            else Ok("mutual TLS", $"server accepted the client certificate ({status})");
            var dl = head.Split('\n').FirstOrDefault(l => l.StartsWith("Date:", StringComparison.OrdinalIgnoreCase));
            if (dl is not null && DateTimeOffset.TryParse(dl[5..].Trim(), out var srv))
            {
                var skew = Math.Abs((DateTimeOffset.UtcNow - srv).TotalSeconds);
                if (skew > 240) Bad("clock", $"ATM clock differs from the server by {skew:0} s; limit is 5 minutes. Fix time sync (w32tm /resync).");
                else if (skew > 60) Warn("clock", $"differs from the server by {skew:0} s");
                else Ok("clock", $"within {skew:0} s of the server");
            }
        }
        catch (Exception e)
        {
            var m = Inner(e);
            if (m.Contains("Revocation", StringComparison.OrdinalIgnoreCase))
                Bad("revocation check", m + ". The DEV CA publishes no revocation list, so the agent cannot confirm the server certificate. LAB fix: update the agent with Update-Atm360AgentFiles.ps1 -SetRevocationNoCheck (Transport.RevocationCheck = NoCheck). Production keeps Online and needs a CRL/OCSP.");
            else
            Bad("TLS handshake", m + (m.Contains("certificate", StringComparison.OrdinalIgnoreCase) || m.Contains("authentication", StringComparison.OrdinalIgnoreCase)
                ? ". If the server certificate is untrusted: import dev-ca.crt into LocalMachine\\Root and use the server name, not an IP. If the server refused this ATM: check CN, CA and the registered terminal id."
                : ""));
        }
    }

    // ---------------------------------------------------------------- setup
    private static int Setup(string host, int port, string terminal, string? folder)
    {
        Console.WriteLine("SETUP: import the DEV certificates and write the Transport settings\n");
        folder ??= Ask("Folder holding dev-ca.crt and client-" + terminal + ".pfx (copied from the server's C:\\ATM360\\certs)", AppContext.BaseDirectory.TrimEnd('\\'));
        var caFile = Path.Combine(folder!, "dev-ca.crt"); var pfx = Path.Combine(folder!, $"client-{terminal}.pfx");
        if (!File.Exists(caFile)) return Fail($"{caFile} not found.");
        if (!File.Exists(pfx)) return Fail($"{pfx} not found.");
        Console.Write($"Password of {Path.GetFileName(pfx)} (from the server's passwords.txt; input is hidden): ");
        var pw = ReadHidden();
        X509Certificate2 c;
        try { c = X509CertificateLoader.LoadPkcs12FromFile(pfx, pw, X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet); }
        catch (Exception e) { return Fail("Cannot open the PFX (wrong password?): " + e.Message); }
        var cn = c.GetNameInfo(X509NameType.SimpleName, false);
        if (!string.Equals(cn, terminal, StringComparison.OrdinalIgnoreCase)) return Fail($"The certificate CN is '{cn}', not '{terminal}'.");
        Console.WriteLine($"  certificate {c.Subject}, thumbprint {c.Thumbprint}");
        if (!Confirm($"Import dev-ca.crt into LocalMachine\\Root (this ATM will trust the DEV CA) and the client certificate into LocalMachine\\My?")) return Fail("Cancelled; nothing changed.");
        var ca = X509CertificateLoader.LoadCertificateFromFile(caFile);
        using (var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine)) { root.Open(OpenFlags.ReadWrite); root.Add(ca); }
        using (var my = new X509Store(StoreName.My, StoreLocation.LocalMachine)) { my.Open(OpenFlags.ReadWrite); my.Add(c); }
        Console.WriteLine("  imported.");
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        JsonNode root0 = File.Exists(ConfigPath) ? JsonNode.Parse(File.ReadAllText(ConfigPath)) ?? new JsonObject() : new JsonObject();
        if (File.Exists(ConfigPath)) { File.Copy(ConfigPath, ConfigPath + $".bak-{DateTime.Now:yyyyMMddHHmmss}"); Console.WriteLine("  backup of the existing config saved next to it."); }
        root0["Transport"] = new JsonObject
        {
            ["Enabled"] = true, ["ServerUrl"] = $"https://{host}:{port}/", ["TerminalId"] = terminal, ["CertificateThumbprint"] = c.Thumbprint,
            ["CertificateStoreLocation"] = "LocalMachine", ["CertificateStoreName"] = "My", ["HeartbeatInterval"] = "00:00:30", ["BatchSize"] = 200,
        };
        File.WriteAllText(ConfigPath, root0.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  wrote the Transport block to {ConfigPath}");
        Console.WriteLine("\nNow delete the copied .pfx/.crt files from this ATM (the key stays in the certificate store).");
        var qc = Sc("qc " + ServiceName); var exe = qc.Split('\n').FirstOrDefault(l => l.Contains("BINARY_PATH_NAME"));
        if (exe is not null)
        {
            var path = exe[(exe.IndexOf(':') + 1)..].Trim().Trim('"'); if (path.Contains(".exe", StringComparison.OrdinalIgnoreCase)) path = path[..(path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + 4)].Trim('"');
            var v = Exec(path, "--validate-config", 30);
            Console.WriteLine("  agent --validate-config: " + (v.Code == 0 ? "OK" : $"exit {v.Code}") + "\n    " + v.Output.Trim().Replace("\n", "\n    "));
            Log(v.Output);
            if (v.Code != 0) return Fail("The agent rejects this configuration; fix it before restarting the service.");
            if (Confirm($"Restart the {ServiceName} service now?")) { Sc("stop " + ServiceName); Thread.Sleep(3000); Console.WriteLine("  " + Sc("start " + ServiceName).Split('\n').FirstOrDefault(l => l.Contains("STATE"))?.Trim()); Thread.Sleep(3000); }
        }
        return 0;
    }

    // ---------------------------------------------------------------- helpers
    private sealed record Cfg(bool Enabled, string? Url, string? Terminal, string? Thumbprint, string? Host, int? Port, string Revocation);
    private static Cfg? ReadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return null;
            var t = JsonNode.Parse(File.ReadAllText(ConfigPath))?["Transport"]; if (t is null) return null;
            var url = (string?)t["ServerUrl"]; Uri.TryCreate(url, UriKind.Absolute, out var u);
            return new Cfg((bool?)t["Enabled"] ?? false, url, (string?)t["TerminalId"], (string?)t["CertificateThumbprint"], u?.Host, u?.Port, (string?)t["RevocationCheck"] ?? "Online");
        }
        catch (Exception e) { Log("config read: " + e.Message); return null; }
    }
    private static (int Code, string Output) Exec(string file, string args, int seconds)
    {
        var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true }) ?? throw new InvalidOperationException("cannot start " + file);
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(seconds * 1000)) { p.Kill(); return (-1, "timed out"); }
        return (p.ExitCode, o.Result + e.Result);
    }
    private static string Sc(string args) => Exec("sc.exe", args, 15).Output;
    private static string Inner(Exception e) { while (e.InnerException is not null) e = e.InnerException; return e.Message; }
    private static string Ask(string q, string? d) { if (assumeYes && d is not null) return d; Console.Write(d is null ? $"{q}: " : $"{q} [{d}]: "); var s = Console.ReadLine()?.Trim(); return string.IsNullOrEmpty(s) ? d ?? "" : s; }
    private static bool Confirm(string q) { if (assumeYes) return true; Console.Write(q + " [y/N] "); return Console.ReadLine()?.Trim().StartsWith('y') == true; }
    private static string ReadHidden()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var sb = new StringBuilder();
        for (ConsoleKeyInfo k; (k = Console.ReadKey(true)).Key != ConsoleKey.Enter;) { if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; } else sb.Append(k.KeyChar); }
        Console.WriteLine(); return sb.ToString();
    }
    private static int Fail(string m) { Console.WriteLine("ERROR: " + m); Log("ERROR " + m); return 1; }
    private static void Ok(string id, string d) { pass++; Console.ForegroundColor = ConsoleColor.Green; Console.Write("  PASS "); Console.ResetColor(); Console.WriteLine($"{id}: {d}"); Log($"PASS {id}: {d}"); }
    private static void Warn(string id, string d) { warn++; Console.ForegroundColor = ConsoleColor.Yellow; Console.Write("  WARN "); Console.ResetColor(); Console.WriteLine($"{id}: {d}"); Log($"WARN {id}: {d}"); }
    private static void Bad(string id, string d) { fail++; Console.ForegroundColor = ConsoleColor.Red; Console.Write("  FAIL "); Console.ResetColor(); Console.WriteLine($"{id}: {d}"); Log($"FAIL {id}: {d}"); }
    private static void Log(string s) => log?.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
}
