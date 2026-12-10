using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

public class SafetyTests
{
    [Fact]
    public void Policy_AllowsExactlyTheReadOnlyOperations()
    {
        var denied = Enum.GetValues<XfsOperation>().Where(o => !ReadOnlyPolicy.IsAllowed(o)).Order().ToArray();
        Assert.Equal([XfsOperation.Execute, XfsOperation.AsyncExecute], denied);
        Assert.True(ReadOnlyPolicy.IsAllowed(XfsOperation.GetInfo));
        Assert.True(ReadOnlyPolicy.IsAllowed(XfsOperation.Register));
    }

    [Fact]
    public void Execute_IsBlocked_AndNeverReachesTheNativeApi()
    {
        var fake = new FakeXfsNative();
        var audit = new SafetyAuditLog();
        var api = new ReadOnlyNativeApi(fake, audit);

        var ex = Assert.Throws<ReadOnlyViolationException>(() => api.Execute(1, 301, 0, 1000, out _));
        Assert.Equal(XfsOperation.Execute, ex.Operation);
        var ex2 = Assert.Throws<ReadOnlyViolationException>(() => api.AsyncExecute(1, 302, 0, 1000, 0, out _));
        Assert.Equal(XfsOperation.AsyncExecute, ex2.Operation);

        Assert.Equal(0, fake.ExecuteCalls);
        Assert.Equal(2, audit.DeniedCount);
        Assert.All(audit.Denied(), e => Assert.False(e.Allowed));
    }

    [Fact]
    public void ReadOperations_PassThrough_AndAreAudited()
    {
        var fake = new FakeXfsNative();
        var audit = new SafetyAuditLog();
        var api = new ReadOnlyNativeApi(fake, audit);

        Assert.Equal(0, api.GetInfo(5, 301, 0, 1000, out var result));
        _ = api.FreeResult(result);
        Assert.Equal(0, api.Register(5, XfsEventClass.System, 0));

        Assert.Equal(1, fake.Count("GetInfo:301"));
        Assert.Equal(0, audit.DeniedCount);
        Assert.Equal(3, audit.AllowedCount);
    }

    [Fact]
    public async Task Host_NeverEnablesExecute_AndSessionExecuteIsRefused()
    {
        var fake = new FakeXfsNative();
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        Assert.False(host.Options.EnableExecute);
        Assert.IsType<ReadOnlyNativeApi>(host.Native);

        await host.StartAsync();
        var session = await host.OpenAsync("CDM30", DeviceClassId.Cdm);
        await Assert.ThrowsAnyAsync<Exception>(() => session.AsyncExecuteAsync<int>(301, null, (scoped in XfsResultView _) => 0));
        Assert.Equal(0, fake.ExecuteCalls);
    }

    [Fact]
    public void ExplorerSource_ContainsNoExecuteCallSites()
    {
        var root = FindRepoRoot();
        var srcDir = Path.Combine(root, "tools", "XfsExplorer", "src");
        var allowedFiles = new[] { "ReadOnlyNativeApi.cs", "Safety.cs" };
        var offenders = Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => !allowedFiles.Contains(Path.GetFileName(f)))
            .Where(f =>
            {
                var text = File.ReadAllText(f);
                return text.Contains("AsyncExecute", StringComparison.Ordinal) || text.Contains(".Execute(", StringComparison.Ordinal)
                    || text.Contains("EnableExecute = true", StringComparison.Ordinal) || text.Contains("WFSExecute", StringComparison.Ordinal);
            })
            .Select(Path.GetFileName)
            .ToList();
        Assert.Empty(offenders);
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ATM360.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
