using System.Diagnostics;

namespace Atm360.XfsExplorer.Diagnostics;

public sealed record FileFacts(string Path, string? FileVersion, string? Company);

public interface IFileProbe
{
    /// <summary>Full path of a file given as a bare name or a path; searches the given directories and PATH. Null if absent.</summary>
    string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories);

    FileFacts? Describe(string path);
}

public sealed class PhysicalFileProbe : IFileProbe
{
    public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories)
    {
        var expanded = Environment.ExpandEnvironmentVariables(nameOrPath.Trim().Trim('"'));
        if (Path.IsPathRooted(expanded))
        {
            return File.Exists(expanded) ? expanded : null;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in extraDirectories.Concat(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)))
        {
            try
            {
                var candidate = Path.Combine(dir, expanded);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // malformed PATH entry
            }
        }

        return null;
    }

    public FileFacts? Describe(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new FileFacts(path, info.FileVersion, info.CompanyName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Lists modules loaded into this process (after a WFSOpen the XFS manager and service providers appear here).</summary>
public interface IModuleLister
{
    IReadOnlyList<Core.LoadedModule> List();
}

public sealed class ProcessModuleLister : IModuleLister
{
    public IReadOnlyList<Core.LoadedModule> List()
    {
        var list = new List<Core.LoadedModule>();
        try
        {
            using var p = Process.GetCurrentProcess();
            foreach (ProcessModule m in p.Modules)
            {
                string? version = null, company = null;
                try
                {
                    version = m.FileVersionInfo.FileVersion;
                    company = m.FileVersionInfo.CompanyName;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // version info unavailable for this module
                }

                list.Add(new Core.LoadedModule(m.ModuleName, m.FileName, version, company));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // module enumeration can be denied; report an empty list
        }

        return list;
    }
}
