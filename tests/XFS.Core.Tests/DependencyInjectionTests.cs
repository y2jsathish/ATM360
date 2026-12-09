using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Microsoft.Extensions.DependencyInjection;

namespace XfsTests;

public class DependencyInjectionTests
{
    [Fact]
    public void Resolving_the_manager_on_non_windows_hosts_fails_with_a_clear_message()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var provider = new ServiceCollection().AddAtm360Xfs().BuildServiceProvider();
        var ex = Assert.Throws<PlatformNotSupportedException>(() => provider.GetRequiredService<IXfsManager>());
        Assert.Contains("Windows", ex.Message);
    }

    [Fact]
    public async Task Test_doubles_registered_first_replace_the_native_layer()
    {
        var services = new ServiceCollection();
        var api = new FakeXfsNativeApi();
        services.AddSingleton<IXfsNativeApi>(api);
        services.AddSingleton<IXfsMessagePump>(new FakeMessagePump(api));
        services.AddAtm360Xfs(o => o.DefaultCallTimeout = TimeSpan.FromSeconds(1));
        await using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<IXfsManager>();
        Assert.Same(manager, provider.GetRequiredService<XfsManager>());
        Assert.Same(provider.GetRequiredService<IXfsEventSource>(), manager.Events);
        await manager.StartAsync();
        Assert.True(manager.IsStarted);
    }

    [Fact]
    public void Default_options_are_read_only_and_conservative()
    {
        var o = new XfsOptions();
        Assert.False(o.EnableExecute);
        Assert.Same(DenyAllExecutePolicy.Instance, o.ExecutePolicy);
        Assert.True(o.DefaultCallTimeout > TimeSpan.Zero);
        Assert.False(new AllowListExecutePolicy([]).IsAllowed(Atm360.Xfs.XfsServiceClass.Cdm, 1));
    }
}
