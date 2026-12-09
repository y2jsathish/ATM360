using System.Collections.Immutable;

namespace Atm360.Monitoring;

/// <summary>Observer fan-out with subscriber isolation: a throwing subscriber cannot affect the publisher or other subscribers.</summary>
internal sealed class Broadcaster<T> : IObservable<T>
{
    private ImmutableArray<IObserver<T>> _observers = [];

    public IDisposable Subscribe(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        ImmutableInterlocked.Update(ref _observers, static (arr, o) => arr.Add(o), observer);
        return new Subscription(this, observer);
    }

    public void Publish(T value)
    {
        foreach (var observer in _observers)
        {
            try
            {
                observer.OnNext(value);
            }
            catch (Exception)
            {
                // isolation rule
            }
        }
    }

    private sealed class Subscription(Broadcaster<T> owner, IObserver<T> observer) : IDisposable
    {
        public void Dispose() => ImmutableInterlocked.Update(ref owner._observers, static (arr, o) => arr.Remove(o), observer);
    }
}
