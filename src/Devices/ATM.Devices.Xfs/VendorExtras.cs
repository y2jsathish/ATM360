namespace Atm360.Devices.Xfs;

/// <summary>Result of interpreting a vendor's lpszExtra list.</summary>
public sealed record VendorExtrasInterpretation(IReadOnlyList<DeviceSignal> Signals)
{
    public static VendorExtrasInterpretation None { get; } = new([]);
}

/// <summary>
/// Strategy for turning vendor extension data (the key=value list every XFS status carries in lpszExtra) into common signals.
/// The standard fields are translated identically for every vendor; only this strategy differs per vendor.
/// </summary>
public interface IVendorExtrasStrategy
{
    VendorExtrasInterpretation Interpret(IReadOnlyDictionary<string, string> extras);
}

public sealed class NullVendorExtrasStrategy : IVendorExtrasStrategy
{
    public static NullVendorExtrasStrategy Instance { get; } = new();

    public VendorExtrasInterpretation Interpret(IReadOnlyDictionary<string, string> extras) => VendorExtrasInterpretation.None;
}

/// <summary>"When extra key K has one of these values, raise signal S." Data, not code, so a lab capture can be turned into a rule without a release.</summary>
public sealed record ExtraSignalRule(string Key, IReadOnlyList<string> ActiveValues, DeviceSignal Signal);

public sealed class AliasMapExtrasStrategy : IVendorExtrasStrategy
{
    private readonly IReadOnlyList<ExtraSignalRule> _rules;

    public AliasMapExtrasStrategy(IEnumerable<ExtraSignalRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _rules = [.. rules];
    }

    public VendorExtrasInterpretation Interpret(IReadOnlyDictionary<string, string> extras)
    {
        if (_rules.Count == 0 || extras.Count == 0)
        {
            return VendorExtrasInterpretation.None;
        }

        var signals = new List<DeviceSignal>();
        foreach (var rule in _rules)
        {
            if (extras.TryGetValue(rule.Key, out var value)
                && rule.ActiveValues.Any(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase))
                && !signals.Contains(rule.Signal))
            {
                signals.Add(rule.Signal);
            }
        }

        return new VendorExtrasInterpretation(signals);
    }
}
