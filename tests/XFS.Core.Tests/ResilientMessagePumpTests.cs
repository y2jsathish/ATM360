using Atm360.Xfs.Native;

namespace XfsTests;

public sealed class ResilientMessagePumpTests
{
    private sealed class ScriptedPump(bool messageOnly, bool startFails, bool selfTestPasses) : IXfsMessagePump, IXfsPumpSelfTest, IXfsPumpDiagnostics
    {
        public bool MessageOnly { get; } = messageOnly;

        public bool Disposed { get; private set; }

        public nint WindowHandle => MessageOnly ? 0x1111 : 0x2222;

        public bool IsRunning { get; private set; }

        public bool IsMessageOnly => MessageOnly;

        public IReadOnlyDictionary<uint, long> MessageCounts { get; } = new Dictionary<uint, long> { [0x401] = 3, [0x402] = 4 };

        public event Action<Exception>? Faulted;

        public void Start(Action<XfsWindowMessage> handler)
        {
            if (startFails)
            {
                throw new InvalidOperationException("window creation failed");
            }

            IsRunning = true;
        }

        public bool SelfTest(TimeSpan timeout) => selfTestPasses;

        public void Dispose() => Disposed = true;

        public void Raise(Exception ex) => Faulted?.Invoke(ex);
    }

    private static (ResilientMessagePump Pump, List<ScriptedPump> Created) Make(bool requireTopLevel, Func<bool, (bool StartFails, bool SelfTest)> script)
    {
        var created = new List<ScriptedPump>();
        var pump = new ResilientMessagePump(messageOnly =>
        {
            var (fails, test) = script(messageOnly);
            var p = new ScriptedPump(messageOnly, fails, test);
            created.Add(p);
            return p;
        }, requireTopLevel);
        return (pump, created);
    }

    [Fact]
    public void A_healthy_message_only_window_is_used_and_nothing_else_is_created()
    {
        var (pump, created) = Make(false, _ => (false, true));

        pump.Start(_ => { });

        Assert.Single(created);
        var health = pump.Health();
        Assert.Equal(PumpWindowMode.MessageOnly, health.ActiveMode);
        Assert.True(health.SelfTestPassed);
        Assert.False(health.FellBack);
        Assert.Equal(7, health.MessagesSeen);
        Assert.Equal(0x1111, pump.WindowHandle);
    }

    [Fact]
    public void When_the_message_only_window_cannot_be_created_the_hidden_top_level_window_is_used()
    {
        var (pump, created) = Make(false, messageOnly => (messageOnly, true));

        pump.Start(_ => { });

        Assert.Equal(2, created.Count);
        Assert.True(created[0].Disposed);
        var health = pump.Health();
        Assert.Equal(PumpWindowMode.TopLevelHidden, health.ActiveMode);
        Assert.True(health.FellBack);
        Assert.Equal([false, true], health.Attempts.Select(a => a.Mode == PumpWindowMode.TopLevelHidden).ToArray());
        Assert.Contains("window creation failed", health.Attempts[0].Failure, StringComparison.Ordinal);
    }

    [Fact]
    public void A_window_that_starts_but_fails_the_self_test_is_discarded()
    {
        var (pump, created) = Make(false, messageOnly => (false, !messageOnly));

        pump.Start(_ => { });

        Assert.True(created[0].Disposed);
        Assert.Equal(PumpWindowMode.TopLevelHidden, pump.Health().ActiveMode);
        Assert.False(pump.Health().Attempts[0].SelfTestPassed);
    }

    [Fact]
    public void A_profile_that_needs_a_top_level_window_never_tries_message_only()
    {
        var (pump, created) = Make(true, _ => (false, true));

        pump.Start(_ => { });

        Assert.Single(created);
        Assert.False(created[0].MessageOnly);
        Assert.False(pump.Health().FellBack);
    }

    [Fact]
    public void When_every_window_fails_start_throws_and_names_each_attempt()
    {
        var (pump, created) = Make(false, _ => (true, true));

        var ex = Assert.Throws<InvalidOperationException>(() => pump.Start(_ => { }));

        Assert.Contains("MessageOnly", ex.Message, StringComparison.Ordinal);
        Assert.Contains("TopLevelHidden", ex.Message, StringComparison.Ordinal);
        Assert.All(created, p => Assert.True(p.Disposed));
        Assert.False(pump.IsRunning);
    }

    [Fact]
    public void Faults_are_forwarded_and_dispose_releases_the_active_window()
    {
        var (pump, created) = Make(false, _ => (false, true));
        var faults = new List<Exception>();
        pump.Faulted += faults.Add;
        pump.Start(_ => { });

        created[0].Raise(new InvalidOperationException("boom"));
        pump.Dispose();

        Assert.Single(faults);
        Assert.True(created[0].Disposed);
    }
}
