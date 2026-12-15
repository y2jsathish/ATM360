using System.Collections.Concurrent;

namespace Atm360.Xfs.Events;

/// <summary>Decodes the payload of one XFS event while the native result is still alive. Must not block.</summary>
public delegate object? XfsEventDecoder(scoped in XfsResultView result);

/// <summary>
/// Maps (service class, event class, event id) to a decoder. The Phase 5 class mappers (IDC, CDM, CIM, PTR, PIN, SIU)
/// register their decoders here; events without a decoder are still delivered, with a null payload.
/// </summary>
public sealed class XfsEventDecoderRegistry
{
    private readonly ConcurrentDictionary<(XfsServiceClass, XfsEventClass, uint), XfsEventDecoder> _decoders = new();

    private XfsEventDecoder? _fallback;

    /// <summary>
    /// Decoder used for every event that has no specific decoder. Intended for diagnostic tools that want the raw payload of
    /// events nobody has mapped yet. The Agent does not set one.
    /// </summary>
    public void SetFallback(XfsEventDecoder? decoder) => _fallback = decoder;

    /// <summary>The current fallback, so a class-specific decoder set can wrap it (and still hand everything it does not recognise to the previous one).</summary>
    public XfsEventDecoder? Fallback => _fallback;

    public void Register(XfsServiceClass serviceClass, XfsEventClass eventClass, uint eventId, XfsEventDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        if (!_decoders.TryAdd((serviceClass, eventClass, eventId), decoder))
        {
            throw new InvalidOperationException($"A decoder for {serviceClass}/{eventClass}/{eventId} is already registered.");
        }
    }

    public bool TryDecode(XfsServiceClass serviceClass, XfsEventClass eventClass, uint eventId, scoped in XfsResultView result, out object? payload)
    {
        if (_decoders.TryGetValue((serviceClass, eventClass, eventId), out var decoder))
        {
            payload = decoder(in result);
            return true;
        }

        var fallback = _fallback;
        if (fallback is not null)
        {
            payload = fallback(in result);
            return true;
        }

        payload = null;
        return false;
    }
}
