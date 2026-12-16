using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atm360.Setup;

/// <summary>
/// ATM360-Setup.exe: a wizard that drives the scripts of the DEV server package (certificates, install, verify). It sits in the package root next to scripts\.
/// It creates DEV certificates only. Secrets are passed to the scripts by environment variable, never written into the parameters file or onto a command line.
/// </summary>
internal static class Program
{
    private static StreamWriter? log;
    private static bool assumeYes;

    private static int Main(string[] args)
    {
        int rc;
        try { rc = RunSetup(args); }
        catch (Exception e)
        {
            Console.WriteLine("\nERROR: setup stopped unexpectedly: " + e.Message);
            Log("EXCEPTION " + e);
            rc = 1;
        }
        // Keep the window open so the result can be read when the exe was started by double-click.
        if (!assumeYes && !Console.IsInputRedirected)
        {
            Console.WriteLine($"\nSetup ended with code {rc}. Press Enter to close this window.");
            Console.ReadLine();
        }
        return rc;
    }

    private static int RunSetup(string[] args)
    {
        var package = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (package.EndsWith(':')) package += Path.DirectorySeparatorChar;   // a drive root such as D:\ must keep its backslash
        string? hostArg = null, sqlArg = null;
        var dryRunOnly = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--yes": assumeYes = true; break;
                case "--dry-run": dryRunOnly = true; break;
                case "--package" when i + 1 < args.Length: package = args[++i]; break;
                case "--host" when i + 1 < args.Length: hostArg = args[++i]; break;
                case "--sql" when i + 1 < args.Length: sqlArg = args[++i]; break;
                default:
                    Console.WriteLine("ATM360-Setup.exe [--host <name>] [--sql <server>] [--dry-run] [--yes] [--package <folder>]\n  --dry-run  show the install plan and stop (changes nothing)\n  --yes      accept every default; needs --host if the machine name is not what clients use");
                    return args[i] is "-h" or "--help" or "/?" ? 0 : 2;
            }
        }

        Console.WriteLine("ATM360 DEV server setup (DEV certificates, DEV token sign-in; not for production)\n");
        if (!OperatingSystem.IsWindows()) return Fail("This setup installs Windows services and runs on Windows Server only.");
        if (!File.Exists(Path.Combine(package, "scripts", "Install-ATM360Server.ps1")))
            return Fail($"scripts\\Install-ATM360Server.ps1 not found under {package}. Unzip ATM360-Server-DEV.zip completely and run ATM360-Setup.exe from the unzipped folder.");

        var installRoot = Ask("Install folder", @"C:\ATM360");
        // "C:ATM360" (a missing backslash) is a drive-relative path: it works for this program but SQL Server cannot find the CSV files there.
        while (!Path.IsPathFullyQualified(installRoot) || installRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            Console.WriteLine(@"  Please give a full local path with a backslash after the drive, for example C:\ATM360.");
            installRoot = Ask("Install folder", @"C:\ATM360");
        }
        Directory.CreateDirectory(Path.Combine(installRoot, "logs"));
        log = new StreamWriter(Path.Combine(installRoot, "logs", $"setup-{DateTime.Now:yyyyMMdd-HHmmss}.log")) { AutoFlush = true };
        Log($"package={package} installRoot={installRoot}");

        // 1 prerequisites
        Console.WriteLine("\n[1/6] Checking prerequisites");
        var ps5 = Find("powershell.exe");
        var ps7 = Find("pwsh.exe") ?? Find(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"));
        var sqlcmd = Find("sqlcmd.exe");
        var runtimes = Capture(Find("dotnet.exe") ?? "dotnet", "--list-runtimes").output;
        var hasAspNet10 = runtimes.Split('\n').Any(l => l.StartsWith("Microsoft.AspNetCore.App 10.", StringComparison.Ordinal))
            && runtimes.Split('\n').Any(l => l.StartsWith("Microsoft.NETCore.App 10.", StringComparison.Ordinal));
        var problems = new List<string>();
        Log($"powershell={ps5} pwsh={ps7} sqlcmd={sqlcmd} aspnet10={hasAspNet10}");
        Check("Windows PowerShell 5.1 (powershell.exe)", ps5 != null, "Part of Windows.", problems);
        Check("PowerShell 7 (pwsh.exe), for the certificate script", ps7 != null, "Install it: winget install Microsoft.PowerShell", problems);
        Check("sqlcmd", sqlcmd != null, "Install the SQL Server command line utilities (winget install Microsoft.SqlCmd).", problems);
        Check("ASP.NET Core 10 runtime", hasAspNet10, "Install both runtimes (Hosting Bundle is not needed): winget install Microsoft.DotNet.Runtime.10   and   winget install Microsoft.DotNet.AspNetCore.10", problems);
        if (problems.Count > 0)
        {
            Console.WriteLine("\nInstall the missing items above, then run this setup again. Nothing was changed.");
            return 3;
        }

        // 2 questions
        Console.WriteLine("\n[2/6] A few questions (Enter accepts the value in brackets)");
        var hostName = hostArg ?? Ask("Name the ATMs and operators will use to reach this server (goes into the server certificate)", DefaultHostName());
        while (!assumeYes && !Resolves(hostName))
        {
            Console.WriteLine($"  '{hostName}' does not resolve to an address on this network. Clients (and this setup's own health check) use this name, and it goes into the server certificate.");
            hostName = Ask("Type the server name again (Enter keeps the same name)", hostName);
            if (Resolves(hostName)) break;
            if (Confirm("  Still not resolving. Keep it anyway?")) break;
        }
        var sqlServer = sqlArg ?? Ask("SQL Server (server or server\\instance)", "localhost");
        var sqlHost = sqlServer.Split('\\')[0].Split(',')[0].Trim();
        var sqlLocal = sqlHost is "localhost" or "." or "(local)" or "127.0.0.1" || sqlHost.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        var trust = Ask("Trust the SQL Server's own certificate? (yes for a default install, no if it has a CA-issued certificate)", "yes").StartsWith('y');
        var agentPort = AskInt("Agent port (ATMs connect here, mutual TLS)", 5001);
        var userPort = AskInt("Dashboard/API port", 5002);

        var (defData, defLog) = SqlDefaults(sqlcmd!, sqlServer, trust);
        var dataPath = Ask("SQL data folder on the SQL Server", defData ?? @"C:\Program Files\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\DATA\");
        var logPath = Ask("SQL log folder on the SQL Server", defLog ?? dataPath);
        dataPath = WithSlash(dataPath); logPath = WithSlash(logPath);
        string csvDir;
        if (sqlLocal) { csvDir = Path.Combine(installRoot, "csv") + Path.DirectorySeparatorChar; Directory.CreateDirectory(csvDir); }
        else csvDir = Ask(@"Folder the SQL Server can read, as a UNC path (for example \\sqlhost\atm360csv\)", "");
        if (string.IsNullOrWhiteSpace(csvDir)) return Fail("A folder the SQL Server can read is needed to register DN200V-LAB01.");
        csvDir = WithSlash(csvDir);

        // 3 certificates and parameters
        Console.WriteLine("\n[3/6] DEV certificates and settings");
        var certDir = Path.Combine(installRoot, "certs");
        Directory.CreateDirectory(certDir);
        var serverPfx = Path.Combine(certDir, "server.pfx");
        if (File.Exists(serverPfx) && Ask($"Certificates already exist in {certDir}. Reuse them?", "yes").StartsWith('y'))
            Console.WriteLine("  reusing existing certificates");
        else
        {
            var rc = Run(ps7!, new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(package, "certificates-template", "New-Atm360DevCertificates.ps1"), "-ServerName", hostName, "-TerminalId", "DN200V-LAB01", "-OutputPath", certDir }, null);
            if (rc != 0) return Fail("Certificate creation failed. See the output above.");
        }
        var passwords = ReadPasswords(Path.Combine(certDir, "passwords.txt"));
        if (!passwords.TryGetValue("server.pfx", out var serverPw) || !passwords.TryGetValue("client-DN200V-LAB01.pfx", out var clientPw))
            return Fail($"passwords.txt in {certDir} lacks the server or client entry. Delete {certDir} and run again to create new certificates.");
        var keyFile = Path.Combine(certDir, "signing.key");
        if (!File.Exists(keyFile)) File.WriteAllText(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)), Encoding.ASCII);

        var parametersFile = Path.Combine(installRoot, "server-dev.parameters.json");
        File.WriteAllText(parametersFile, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["SqlServer"] = sqlServer, ["Database"] = "ATM360", ["SqlTrustServerCertificate"] = trust ? "True" : "False",
            ["HostName"] = hostName, ["ServerCertSubject"] = hostName, ["AgentPort"] = agentPort, ["UserPort"] = userPort,
            ["LogRoot"] = Path.Combine(installRoot, "logs"), ["AgentRevocationMode"] = "NoCheck", ["AuthMode"] = "DevToken", ["Authority"] = "", ["OpenApi"] = false,
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  settings written to {parametersFile} (no secrets in it)");

        var env = new Dictionary<string, string> { ["ATM360_SERVER_PFX_PASSWORD"] = serverPw, ["ATM360_CLIENT_PFX_PASSWORD"] = clientPw };
        string[] installArgs(bool dry)
        {
            var a = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(package, "scripts", "Install-ATM360Server.ps1"),
                "-ParametersFile", parametersFile, "-PackagePath", package, "-InstallRoot", installRoot, "-CertDirectory", certDir, "-TrustDevCa", "-DevSigningKeyFile", keyFile,
                "-DeployDatabase", "-DataPath", dataPath, "-LogPath", logPath, "-RegisterDn200v", "-CsvDirectory", csvDir, "-OpenFirewall" };
            if (dry) a.Add("-DryRun");
            return a.ToArray();
        }

        // 4 plan
        Console.WriteLine("\n[4/6] Install plan (dry run: nothing is changed)");
        if (Run(ps5!, installArgs(true), env) != 0) return Fail("The dry run failed. Fix the message above and run the setup again.");
        if (dryRunOnly) { Console.WriteLine("\nDry run finished. Run ATM360-Setup.exe again without --dry-run to install."); return 0; }
        if (!Confirm("\nInstall now? This creates the ATM360 database, two Windows services, a firewall rule and imports certificates.")) { Console.WriteLine("Stopped. Nothing was changed."); return 1; }

        // 5 install
        Console.WriteLine("\n[5/6] Installing");
        if (Run(ps5!, installArgs(false), env) != 0)
            return Fail("The install stopped with an error (above). Nothing is half hidden: re-run this setup after fixing it, or undo with scripts\\Rollback-ATM360Server.ps1.");

        // 6 verify
        Console.WriteLine("\n[6/6] Verifying");
        var verifyArgs = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(package, "scripts", "Verify-ATM360Server.ps1"),
            "-ParametersFile", parametersFile, "-PackagePath", package, "-InstallRoot", installRoot, "-SqlServer", sqlServer,
            "-AgentUrl", $"https://{hostName}:{agentPort}", "-UserUrl", $"https://{hostName}:{userPort}",
            "-ProbePfx", Path.Combine(certDir, "client-DN200V-LAB01.pfx"), "-CaCert", Path.Combine(certDir, "dev-ca.crt") };
        if (trust) verifyArgs.Add("-SqlTrustServerCertificate");
        var vrc = Run(ps5!, verifyArgs.ToArray(), env);

        Console.WriteLine($"\n{(vrc == 0 ? "Setup finished: no check failed." : "Setup finished, but at least one verification check FAILED (see above).")}");
        Console.WriteLine($@"
Next steps
  * ATM client certificate: {Path.Combine(certDir, "client-DN200V-LAB01.pfx")} (password: the client-DN200V-LAB01.pfx line in {Path.Combine(certDir, "passwords.txt")}).
  * Keep passwords.txt private; delete it and dev-ca.pfx when the certificates are imported where they are needed.
  * The real DN200V stays disconnected (Agent 0.3.0 has transport disabled) until you enable it on purpose: docs\README-INSTALL.md section 6.
  * Setup log: {((FileStream)log!.BaseStream).Name}");
        return vrc == 0 ? 0 : 4;
    }

    private static bool Resolves(string name)
    {
        try { return System.Net.Dns.GetHostAddresses(name).Length > 0; } catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException) { return false; }
    }

    private static string WithSlash(string p) => p.EndsWith('\\') ? p : p + "\\";

    private static string DefaultHostName()
    {
        var domain = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName;
        return string.IsNullOrWhiteSpace(domain) ? Environment.MachineName.ToLowerInvariant() : $"{Environment.MachineName}.{domain}".ToLowerInvariant();
    }

    private static (string? data, string? log) SqlDefaults(string sqlcmd, string server, bool trust)
    {
        var a = new List<string> { "-S", server, "-E", "-h", "-1", "-W", "-s", "|", "-Q", "SET NOCOUNT ON; SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260)) + '|' + CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(260))" };
        if (trust) a.Insert(0, "-C");
        var (rc, output) = Capture(sqlcmd, a.ToArray());
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains('|') && l.Contains('\\'));
        if (rc != 0 || line == null) { Console.WriteLine("  (could not read the SQL Server's default folders; enter them below)"); return (null, null); }
        var parts = line.Split('|');
        return (parts[0], parts.Length > 1 ? parts[1] : null);
    }

    private static Dictionary<string, string> ReadPasswords(string file) =>
        !File.Exists(file) ? [] : File.ReadAllLines(file).Select(l => l.IndexOf('=')).Zip(File.ReadAllLines(file))
            .Where(t => t.First > 0).ToDictionary(t => t.Second[..t.First], t => t.Second[(t.First + 1)..]);

    private static string? Find(string exe)
    {
        if (Path.IsPathRooted(exe)) return File.Exists(exe) ? exe : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(dir.Trim('"'), exe); if (File.Exists(p)) return p; } catch (ArgumentException) { }
        }
        return null;
    }

    private static (int rc, string output) Capture(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
            return (p.ExitCode, o);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, ""); }
    }

    /// <summary>Runs a script and shows its output live, copying it to the setup log. Secrets travel in the environment of the child process only.</summary>
    private static int Run(string exe, string[] args, Dictionary<string, string>? env)
    {
        Log("RUN " + Path.GetFileName(exe) + " " + string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = new Process { StartInfo = psi };
        void Echo(object _, DataReceivedEventArgs e) { if (e.Data == null) return; lock (psi) { Console.WriteLine("  " + e.Data); Log(e.Data); } }
        p.OutputDataReceived += Echo; p.ErrorDataReceived += Echo;
        p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine(); p.WaitForExit();
        Log($"exit code {p.ExitCode}");
        return p.ExitCode;
    }

    private static void Check(string what, bool ok, string fix, List<string> problems)
    {
        Console.WriteLine($"  {(ok ? "OK     " : "MISSING")} {what}{(ok ? "" : "  ->  " + fix)}");
        if (!ok) problems.Add(what);
    }

    private static string Ask(string question, string def)
    {
        if (assumeYes) return def;
        Console.Write($"  {question} [{def}]: ");
        var s = Console.ReadLine();
        return string.IsNullOrWhiteSpace(s) ? def : s.Trim();
    }

    private static int AskInt(string question, int def) => int.TryParse(Ask(question, def.ToString()), out var v) && v is > 0 and < 65536 ? v : def;

    private static bool Confirm(string q) => assumeYes || Ask(q + " (yes/no)", "no").StartsWith('y');

    private static void Log(string line) => log?.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");

    private static int Fail(string message)
    {
        Console.WriteLine("\nERROR: " + message);
        Log("ERROR " + message);
        return 1;
    }
}
