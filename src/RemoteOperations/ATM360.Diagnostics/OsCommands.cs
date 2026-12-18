using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Atm360.RemoteOperations;

namespace Atm360.Diagnostics;

public sealed record ProcessOutput(int ExitCode, string Text, bool Truncated, bool TimedOut);

/// <summary>Runs one fixed program with a fixed argument list. There is no shell, so no operator text is ever parsed as a command line.</summary>
public interface IProcessRunner
{
    Task<ProcessOutput> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, int maxChars, CancellationToken ct);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public async Task<ProcessOutput> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, int maxChars, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        Process p;
        try
        {
            p = Process.Start(psi) ?? throw new InvalidOperationException("The program did not start.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("The program could not be started: " + ex.Message, ex);
        }

        using (p)
        {
            p.StandardInput.Close();
            var sb = new StringBuilder();
            var truncated = false;
            var gate = new object();

            void Add(string? line)
            {
                if (line is null)
                {
                    return;
                }

                lock (gate)
                {
                    if (sb.Length + line.Length + 1 > maxChars)
                    {
                        truncated = true;
                        return;
                    }

                    sb.AppendLine(line);
                }
            }

            p.OutputDataReceived += (_, e) => Add(e.Data);
            p.ErrorDataReceived += (_, e) => Add(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await p.WaitForExitAsync(cts.Token);
                p.WaitForExit();   // flush the asynchronous readers
            }
            catch (OperationCanceledException)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }

                ct.ThrowIfCancellationRequested();
                lock (gate)
                {
                    return new ProcessOutput(-1, sb.ToString(), truncated, true);
                }
            }

            lock (gate)
            {
                return new ProcessOutput(p.ExitCode, sb.ToString(), truncated, false);
            }
        }
    }
}

/// <summary>
/// The allow-listed operating-system diagnostics (hostname, ipconfig /all, systeminfo, sc.exe query, Get-CimInstance, process list). Each maps to a fixed
/// program and fixed arguments chosen in code. The only operator-supplied values are enumerated choices that select between fixed alternatives.
/// There is no way to pass a command string, a script or a path.
/// </summary>
public static class OsCommands
{
    public static readonly IReadOnlyDictionary<string, (string Class, string Properties)> CimClasses = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["Win32_OperatingSystem"] = ("Win32_OperatingSystem", "Caption,Version,BuildNumber,OSArchitecture,LastBootUpTime,FreePhysicalMemory,TotalVisibleMemorySize"),
        ["Win32_ComputerSystem"] = ("Win32_ComputerSystem", "Name,Domain,Manufacturer,Model,NumberOfProcessors,TotalPhysicalMemory"),
        ["Win32_LogicalDisk"] = ("Win32_LogicalDisk", "DeviceID,FileSystem,Size,FreeSpace,DriveType"),
        ["Win32_BIOS"] = ("Win32_BIOS", "Manufacturer,SMBIOSBIOSVersion,ReleaseDate"),
    };

    /// <summary>The fixed program and arguments for a command. Returns null for a type or value that is not allow-listed.</summary>
    public static (string Executable, IReadOnlyList<string> Arguments)? Resolve(string type, IReadOnlyDictionary<string, string> parameters, string systemDirectory)
    {
        string Sys(string name) => Path.Combine(systemDirectory, name);
        switch (type)
        {
            case "diag.hostname":
                return (Sys("hostname.exe"), []);
            case "diag.ipconfig":
                return (Sys("ipconfig.exe"), ["/all"]);
            case "diag.systeminfo":
                return (Sys("systeminfo.exe"), []);
            case "diag.sc.query":
                var state = parameters.GetValueOrDefault("state", "active");
                return CommandCatalogue.ScStates.Contains(state, StringComparer.Ordinal) ? (Sys("sc.exe"), ["query", "state=", state]) : null;
            case "diag.wmi":
                if (!parameters.TryGetValue("class", out var cls) || !CimClasses.TryGetValue(cls, out var def))
                {
                    return null;
                }

                // Built only from the constants above; nothing from the request is placed in the script text.
                var script = $"Get-CimInstance -ClassName {def.Class} | Select-Object {def.Properties} | ConvertTo-Json -Compress";
                return (Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoProfile", "-NonInteractive", "-Command", script]);
            default:
                return null;
        }
    }
}

/// <summary>Runs one fixed OS command, redacts and caps the output, and returns it as a normal diagnostic report.</summary>
public sealed class OsCommandHandler(DiagnosticsContext ctx, string commandType) : DiagnosticsHandler(ctx, commandType)
{
    public const int MaxOutputChars = 256 * 1024;

    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        var plan = OsCommands.Resolve(CommandType, c.Parameters, Ctx.SystemDirectory) ?? throw new InvalidOperationException($"'{CommandType}' with these parameters is not an allow-listed command.");
        var timeout = CommandCatalogue.Default.Find(CommandType)!.Timeout - TimeSpan.FromSeconds(10);
        var run = await Ctx.Runner.RunAsync(plan.Executable, plan.Arguments, timeout, MaxOutputChars, ct);
        var text = Redactor.Scrub(run.Text, out var redactions);
        var notes = new List<string>();
        if (run.TimedOut)
        {
            notes.Add("The command was stopped at its time limit.");
        }

        if (run.Truncated)
        {
            notes.Add($"Output was cut at {MaxOutputChars / 1024} KB.");
        }

        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var report = NewReport(CommandType, c,
        [
            new ReportSection("Result", [new("command", CommandType), new("exit code", run.ExitCode.ToString(CultureInfo.InvariantCulture)), new("redactions", redactions.ToString(CultureInfo.InvariantCulture))]),
            new ReportSection("Output", [], ["Line"], [.. lines.Select(l => (IReadOnlyList<string>)[l])]),
        ], notes);
        return await OutputPackager.PackageAsync(Ctx, c, CommandType.Replace('.', '-'), Format(c), report, [], redactions, notes, false, ct);
    }
}

public sealed class ProcessListHandler(DiagnosticsContext ctx) : DiagnosticsHandler(ctx, "diag.processes")
{
    protected override async Task<OutboundBundle> BuildAsync(HandlerContext c, CancellationToken ct)
    {
        // Names, ids and memory only. Command lines are never read, because they often carry secrets.
        var rows = Ctx.System.Processes().Select(p => (IReadOnlyList<string>)[p.Id.ToString(CultureInfo.InvariantCulture), p.Name, p.WorkingSetMb.ToString(CultureInfo.InvariantCulture), p.StartedUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "-"]).ToList();
        return await OutputPackager.PackageAsync(Ctx, c, "diag-processes", Format(c), NewReport("Process list", c, [new ReportSection("Processes", [], ["Id", "Name", "Memory MB", "Started (UTC)"], rows)]), [], 0, [], false, ct);
    }
}
