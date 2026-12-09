using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.Xfs.Events;

namespace XfsTests;

internal sealed class Harness : IAsyncDisposable
{
    public Harness(Action<XfsOptions>? configure = null)
    {
        Api = new FakeXfsNativeApi();
        Pump = new FakeMessagePump(Api);
        Dispatcher = new XfsEventDispatcher(new XfsEventDispatcherOptions { DropReportInterval = TimeSpan.FromMilliseconds(50) });
        Decoders = new XfsEventDecoderRegistry();
        Options = new XfsOptions
        {
            DefaultCallTimeout = TimeSpan.FromMilliseconds(300),
            WatchdogGrace = TimeSpan.FromMilliseconds(150),
            CancelGrace = TimeSpan.FromMilliseconds(150),
            CloseTimeout = TimeSpan.FromMilliseconds(300),
        };
        configure?.Invoke(Options);
        Manager = new XfsManager(Api, Pump, Dispatcher, Decoders, Options);
    }

    public FakeXfsNativeApi Api { get; }

    public FakeMessagePump Pump { get; }

    public XfsEventDispatcher Dispatcher { get; }

    public XfsEventDecoderRegistry Decoders { get; }

    public XfsOptions Options { get; }

    public XfsManager Manager { get; }

    public async Task<IXfsSession> OpenAsync(string name = "CDM30", XfsServiceClass cls = XfsServiceClass.Cdm)
    {
        var session = await Manager.OpenSessionAsync(new XfsOpenOptions { LogicalName = name, ServiceClass = cls });
        await session.RegisterAsync(XfsEventClass.All);
        return session;
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        await Dispatcher.DisposeAsync();
    }
}

internal static class Wait
{
    public static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return condition();
    }
}
