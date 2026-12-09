using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Monitoring;

namespace MonitoringTests;

internal static class S
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    public static CardReaderStatus Card(DeviceState state = DeviceState.Online, DateTimeOffset? at = null, params DeviceSignal[] signals) => new()
    {
        DeviceClass = DeviceClass.CardReader, State = state, Vendor = VendorType.GenericXfs, ObservedUtc = at ?? T0, Signals = signals,
    };

    public static CashDispenserStatus Cdm(DeviceState state = DeviceState.Online, IReadOnlyList<CashUnitSnapshot>? units = null, bool reported = true, DateTimeOffset? at = null, params DeviceSignal[] signals) => new()
    {
        DeviceClass = DeviceClass.CashDispenser, State = state, Vendor = VendorType.GenericXfs, ObservedUtc = at ?? T0,
        Units = units ?? [], UnitsReported = reported, Signals = signals,
    };

    public static PrinterStatus Printer(DeviceState state = DeviceState.Online, params DeviceSignal[] signals) => new()
    {
        DeviceClass = DeviceClass.ReceiptPrinter, State = state, Vendor = VendorType.GenericXfs, ObservedUtc = T0, Signals = signals,
    };

    public static SiuStatus Siu(DeviceState state = DeviceState.Online, DateTimeOffset? at = null, params DeviceSignal[] signals) => new()
    {
        DeviceClass = DeviceClass.Siu, State = state, Vendor = VendorType.GenericXfs, ObservedUtc = at ?? T0, Signals = signals,
    };

    public static CashUnitSnapshot Unit(int number, int denom, CashState state, int count = 100, CassetteType type = CassetteType.Dispense, string currency = "EUR") => new()
    {
        Number = number, Type = type, Currency = currency, Denomination = denom, Count = count, Maximum = 1000, VendorState = state, DerivedState = state, State = state,
    };

    public static DeviceDescriptor Desc(string id, DeviceClass cls, string atm = "ATM1") => new() { DeviceId = id, AtmId = atm, DeviceClass = cls, LogicalName = id };

    public static DeviceStateCache Cache(TimeProvider? time = null, Func<DeviceClass, TimeSpan>? staleAfter = null) =>
        new(new DeviceHealthCalculator(), staleAfter ?? (_ => TimeSpan.FromSeconds(30)), time);
}

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal static class Wait
{
    public static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(5);
        }

        return condition();
    }
}

internal sealed class Collector<T> : IObserver<T>
{
    private readonly List<T> _items = [];

    public IReadOnlyList<T> Items
    {
        get
        {
            lock (_items)
            {
                return [.. _items];
            }
        }
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    public void OnNext(T value)
    {
        lock (_items)
        {
            _items.Add(value);
        }
    }
}

/// <summary>Scriptable device: each read runs the next behaviour, or repeats the last one.</summary>
internal sealed class FakeDevice(DeviceDescriptor descriptor, Func<int, Task<DeviceStatusSnapshot>> read) : IATMDevice
{
    private readonly Notifier _notifier = new();
    private int _reads;

    public DeviceDescriptor Descriptor => descriptor;

    public DeviceClass DeviceClass => descriptor.DeviceClass;

    public VendorType Vendor => VendorType.GenericXfs;

    public IObservable<DeviceNotification> Notifications => _notifier;

    public int Reads => Volatile.Read(ref _reads);

    public bool Disposed { get; private set; }

    public Task<DeviceStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default) =>
        read(Interlocked.Increment(ref _reads));

    public void Raise(DeviceNotificationKind kind) => _notifier.Publish(new DeviceNotification
    {
        DeviceId = descriptor.DeviceId, DeviceClass = descriptor.DeviceClass, Vendor = VendorType.GenericXfs, Kind = kind, RawEventId = 1, ObservedUtc = DateTimeOffset.UtcNow,
    });

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    private sealed class Notifier : IObservable<DeviceNotification>
    {
        private readonly List<IObserver<DeviceNotification>> _observers = [];

        public IDisposable Subscribe(IObserver<DeviceNotification> observer)
        {
            lock (_observers)
            {
                _observers.Add(observer);
            }

            return new Handle(this, observer);
        }

        public void Publish(DeviceNotification n)
        {
            IObserver<DeviceNotification>[] snapshot;
            lock (_observers)
            {
                snapshot = [.. _observers];
            }

            foreach (var o in snapshot)
            {
                o.OnNext(n);
            }
        }

        private sealed class Handle(Notifier owner, IObserver<DeviceNotification> observer) : IDisposable
        {
            public void Dispose()
            {
                lock (owner._observers)
                {
                    owner._observers.Remove(observer);
                }
            }
        }
    }
}

internal sealed class FakeFactory : IDeviceFactory
{
    private readonly Func<int, DeviceDescriptor, Task<IATMDevice>> _create;
    private int _creates;

    public FakeFactory(Func<int, DeviceDescriptor, Task<IATMDevice>> create) => _create = create;

    public int Creates => Volatile.Read(ref _creates);

    public List<FakeDevice> Devices { get; } = [];

    public Task<IATMDevice> CreateAsync(DeviceDescriptor descriptor, CancellationToken cancellationToken = default) =>
        _create(Interlocked.Increment(ref _creates), descriptor);

    public static FakeFactory Healthy(Func<DeviceDescriptor, DeviceStatusSnapshot> status)
    {
        FakeFactory? f = null;
        f = new FakeFactory((_, d) =>
        {
            var dev = new FakeDevice(d, _ => Task.FromResult(status(d)));
            lock (f!.Devices)
            {
                f.Devices.Add(dev);
            }

            return Task.FromResult<IATMDevice>(dev);
        });
        return f;
    }
}

internal static class FastOptions
{
    public static MonitoringOptions Create()
    {
        var o = new MonitoringOptions
        {
            DefaultPollInterval = TimeSpan.FromMilliseconds(25),
            PollJitter = 0,
            FailureRetryInterval = TimeSpan.FromMilliseconds(10),
            FailuresBeforeRecovery = 3,
            RecoveryInitialBackoff = TimeSpan.FromMilliseconds(10),
            RecoveryMaxBackoff = TimeSpan.FromMilliseconds(40),
            RecoveryJitter = 0,
            UnreachableAfterRecoveryFailures = 3,
            MisconfiguredRetryInterval = TimeSpan.FromMilliseconds(60),
            RefreshDebounce = TimeSpan.FromMilliseconds(5),
            StopTimeout = TimeSpan.FromSeconds(3),
            MinimumStaleAfter = TimeSpan.FromMilliseconds(50),
        };
        o.PollIntervals.Clear();
        return o;
    }
}
