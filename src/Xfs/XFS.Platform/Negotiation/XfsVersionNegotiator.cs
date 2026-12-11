using System.Collections.Concurrent;
using Atm360.Xfs.Platform.Profiles;

namespace Atm360.Xfs.Platform.Negotiation;

/// <summary>One try during negotiation.</summary>
public sealed record XfsNegotiationAttempt(XfsVersionRange Range, bool Succeeded, int? ResultCode, string? Message);

/// <summary>The value the winning attempt returned, and how it was reached.</summary>
public sealed record XfsNegotiationResult<T>(T Value, XfsVersionRange Range, IReadOnlyList<XfsNegotiationAttempt> Attempts);

/// <summary>
/// Retries a WFSStartUp or WFSOpen with the next version encoding when the manager answers with a version error, so a wrong
/// guess never ends in a bare -47 (ServiceVersionTooLow). The attempt list comes from the vendor profile (Rule 5).
/// </summary>
public interface IXfsVersionNegotiator
{
    /// <summary>
    /// Runs <paramref name="attempt"/> for each range until one succeeds. The range that worked last time for <paramref name="key"/> is tried first.
    /// Non-version errors propagate at once. When every range fails with a version error, the last error propagates.
    /// </summary>
    Task<XfsNegotiationResult<T>> NegotiateAsync<T>(string key, IReadOnlyList<XfsVersionRange> ranges, Func<XfsVersionRange, CancellationToken, Task<T>> attempt, CancellationToken cancellationToken = default);

    /// <summary>The range that worked last for the key, if any.</summary>
    XfsVersionRange? LastWorking(string key);

    /// <summary>The attempts of the most recent negotiation for the key (also after a failure).</summary>
    IReadOnlyList<XfsNegotiationAttempt> LastAttempts(string key);

    bool IsVersionError(int resultCode);
}

public sealed class XfsVersionNegotiator : IXfsVersionNegotiator
{
    private readonly ConcurrentDictionary<string, XfsVersionRange> _working = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<XfsNegotiationAttempt>> _attempts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>-2 and -3 are what some managers return for an unusable version DWORD; -44..-47 are the documented version errors.</summary>
    public bool IsVersionError(int resultCode) =>
        resultCode is -2 or -3 or (int)XfsResultCode.SpiVersionTooHigh or (int)XfsResultCode.SpiVersionTooLow
            or (int)XfsResultCode.ServiceVersionTooHigh or (int)XfsResultCode.ServiceVersionTooLow;

    public XfsVersionRange? LastWorking(string key) => _working.TryGetValue(key, out var r) ? r : null;

    public IReadOnlyList<XfsNegotiationAttempt> LastAttempts(string key) => _attempts.TryGetValue(key, out var a) ? a : [];

    public async Task<XfsNegotiationResult<T>> NegotiateAsync<T>(string key, IReadOnlyList<XfsVersionRange> ranges, Func<XfsVersionRange, CancellationToken, Task<T>> attempt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(attempt);
        if (ranges.Count == 0)
        {
            throw new ArgumentException("At least one version range is required.", nameof(ranges));
        }

        var order = new List<XfsVersionRange>(ranges.Count + 1);
        if (_working.TryGetValue(key, out var cached) && ranges.Contains(cached))
        {
            order.Add(cached);
        }

        order.AddRange(ranges.Where(r => order.Count == 0 || !r.Equals(order[0])));

        var log = new List<XfsNegotiationAttempt>();
        XfsException? last = null;
        foreach (var range in order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var value = await attempt(range, cancellationToken).ConfigureAwait(false);
                log.Add(new XfsNegotiationAttempt(range, true, null, null));
                _attempts[key] = log;
                _working[key] = range;
                return new XfsNegotiationResult<T>(value, range, log);
            }
            catch (XfsException ex) when (IsVersionError(ex.ResultCode))
            {
                log.Add(new XfsNegotiationAttempt(range, false, ex.ResultCode, ex.Message));
                last = ex;
            }
            catch (XfsException ex)
            {
                log.Add(new XfsNegotiationAttempt(range, false, ex.ResultCode, ex.Message));
                _attempts[key] = log;
                throw;
            }
        }

        _attempts[key] = log;
        throw last!;
    }
}
