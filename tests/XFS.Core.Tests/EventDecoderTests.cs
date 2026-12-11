using Atm360.Xfs;
using Atm360.Xfs.Events;
using System.Runtime.InteropServices;
using Atm360.Xfs.Events.Decoding;

namespace XfsTests;

public sealed class EventDecoderTests : IDisposable
{
    private readonly List<nint> _memory = [];

    public void Dispose()
    {
        foreach (var m in _memory)
        {
            Marshal.FreeHGlobal(m);
        }
    }

    /// <summary>A WFSRESULT shaped like the manager's (event id at offset 26, buffer pointer at 30) with the given payload bytes.</summary>
    private nint Result(uint eventId, byte[]? payload = null)
    {
        var result = Marshal.AllocHGlobal(64);
        _memory.Add(result);
        for (var i = 0; i < 64; i++)
        {
            Marshal.WriteByte(result, i, 0);
        }

        Marshal.WriteInt32(result, XfsResultView.OffsetCommandOrEventId, unchecked((int)eventId));
        if (payload is { Length: > 0 })
        {
            var buffer = Marshal.AllocHGlobal(payload.Length);
            _memory.Add(buffer);
            Marshal.Copy(payload, 0, buffer, payload.Length);
            Marshal.WriteIntPtr(result, XfsResultView.OffsetBuffer, buffer);
        }

        return result;
    }

    private static byte[] DevStatus(uint state)
    {
        var b = new byte[(2 * nint.Size) + 4];
        BitConverter.GetBytes(state).CopyTo(b, 2 * nint.Size);
        return b;
    }

    private static XfsEventDecoderRegistry Registry(bool classes)
    {
        var r = new XfsEventDecoderRegistry();
        StandardEventDecoders.RegisterSystemAndUnknown(r);
        if (classes)
        {
            StandardEventDecoders.RegisterClassDecoders(r);
        }

        return r;
    }

    [Fact]
    public void A_system_device_status_event_is_decoded_for_any_service_class()
    {
        var registry = Registry(classes: false);
        foreach (var cls in new[] { XfsServiceClass.Idc, XfsServiceClass.Cdm, XfsServiceClass.Siu })
        {
            var native = Result(XfsSystemEventIds.DeviceStatus, DevStatus(4));
            var view = new XfsResultView(native);
            Assert.True(registry.TryDecode(cls, XfsEventClass.System, XfsSystemEventIds.DeviceStatus, in view, out var payload));
            var p = Assert.IsType<CanonicalPayload>(payload);
            Assert.Equal("System.DeviceStatus", p.Name);
            Assert.Equal("4", p.Fields["state"]);
        }
    }

    [Fact]
    public void An_event_nobody_decodes_becomes_an_Unknown_payload_not_nothing()
    {
        var registry = Registry(classes: false);
        var native = Result(9999);
        var view = new XfsResultView(native);

        Assert.True(registry.TryDecode(XfsServiceClass.Cdm, XfsEventClass.Service, 9999, in view, out var payload));
        var p = Assert.IsType<CanonicalPayload>(payload);
        Assert.Equal("Unknown", p.Name);
        Assert.Equal("9999", p.Fields["eventId"]);
        Assert.Equal("false", p.Fields["hasBuffer"]);
    }

    [Fact]
    public void A_decoder_with_no_buffer_gives_empty_fields_instead_of_reading_null()
    {
        var registry = Registry(classes: true);
        var native = Result(205); // Idc.CardAction has a field, but the buffer is null
        var view = new XfsResultView(native);

        Assert.True(registry.TryDecode(XfsServiceClass.Idc, XfsEventClass.Service, 205, in view, out var payload));
        Assert.Empty(Assert.IsType<CanonicalPayload>(payload).Fields);
    }

    [Fact]
    public void Class_decoders_are_off_until_registered()
    {
        var native = Result(205, BitConverter.GetBytes((ushort)2));
        var view = new XfsResultView(native);

        Assert.Equal("Unknown", Assert.IsType<CanonicalPayload>(Decode(Registry(classes: false), XfsServiceClass.Idc, XfsEventClass.Service, 205, in view)).Name);
        Assert.Equal("Idc.CardAction", Assert.IsType<CanonicalPayload>(Decode(Registry(classes: true), XfsServiceClass.Idc, XfsEventClass.Service, 205, in view)).Name);
    }

    private static object? Decode(XfsEventDecoderRegistry r, XfsServiceClass c, XfsEventClass e, uint id, scoped in XfsResultView v)
    {
        r.TryDecode(c, e, id, in v, out var payload);
        return payload;
    }

    [Fact]
    public void Every_class_decoder_entry_is_flagged_unverified_and_listed_for_certification()
    {
        var unverified = StandardEventDecoders.Unverified();

        Assert.NotEmpty(unverified);
        Assert.DoesNotContain(unverified, u => u.Decoder == nameof(SystemEventDecoder));
        Assert.All(StandardEventDecoders.ClassDecoders.SelectMany(d => d.Events), e => Assert.False(e.VerifiedAgainstSpec));
    }

    [Fact]
    public void No_two_decoder_entries_share_a_class_and_event_key()
    {
        var keys = StandardEventDecoders.ClassDecoders.SelectMany(d => d.Events.Select(e => (d.ServiceClass, e.EventClass, e.EventId))).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public async Task Canonical_events_round_trip_through_the_replay_log_and_bad_lines_are_skipped()
    {
        var events = new[]
        {
            new CanonicalEvent("Idc.CardAction", XfsServiceClass.Idc, XfsEventClass.Service, 205, new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero), 0, true, new Dictionary<string, string> { ["action"] = "2" }),
            new CanonicalEvent("Cdm.7777", XfsServiceClass.Cdm, XfsEventClass.Service, 7777, new DateTimeOffset(2026, 12, 11, 8, 0, 1, TimeSpan.Zero), 0, false, new Dictionary<string, string>()),
        };
        var writer = new StringWriter();
        await CanonicalEventLog.WriteAsync(writer, events);
        var text = writer.ToString() + "this is not json\n";
        var bad = new List<int>();

        var read = CanonicalEventLog.Read(new StringReader(text), bad.Add).ToList();

        Assert.Equal(2, read.Count);
        Assert.Equal("Idc.CardAction", read[0].Name);
        Assert.Equal("2", read[0].Fields["action"]);
        Assert.False(read[1].Decoded);
        Assert.Equal([3], bad);
    }
}
