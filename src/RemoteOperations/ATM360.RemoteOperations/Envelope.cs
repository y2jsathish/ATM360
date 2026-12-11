using System.Security.Cryptography;
using System.Text;

namespace Atm360.RemoteOperations;

/// <summary>What the agent receives. Everything the agent acts on is in here and is covered by the signature.</summary>
public sealed record CommandEnvelope(
    Guid CommandId,
    Guid CorrelationId,
    string TerminalId,
    string Type,
    RiskLevel Level,
    IReadOnlyDictionary<string, string> Parameters,
    DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc,
    string RequestedBy,
    IReadOnlyList<string> Approvers,
    bool EmergencyOverride,
    int Attempt)
{
    /// <summary>One unambiguous byte string for signing: fixed field order, sorted parameters, every value length-prefixed so no value can imitate a field boundary.</summary>
    public byte[] Canonical()
    {
        var sb = new StringBuilder("ATM360-CMD-v1");
        void F(string name, string value) => sb.Append('\n').Append(name).Append('=').Append(value.Length).Append(':').Append(value);

        F("id", CommandId.ToString("N"));
        F("corr", CorrelationId.ToString("N"));
        F("terminal", TerminalId);
        F("type", Type);
        F("level", ((byte)Level).ToString(System.Globalization.CultureInfo.InvariantCulture));
        F("issued", IssuedUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        F("expires", ExpiresUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        F("by", RequestedBy);
        F("emergency", EmergencyOverride ? "1" : "0");
        F("attempt", Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var a in Approvers.Order(StringComparer.Ordinal))
        {
            F("approver", a);
        }

        foreach (var (k, v) in Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            F("p." + k, v);
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

public sealed record SignedEnvelope(CommandEnvelope Envelope, string KeyId, string Signature);

public enum VerifyOutcome
{
    Valid,
    BadSignature,
    UnknownKey,
    Expired,
    NotYetValid,
    WrongTerminal,
}

/// <summary>
/// Signing keys with identifiers, so a key can be rotated without a flag day: the gateway signs with the newest active key and agents accept every key
/// that has not been retired. The gateway holds private keys; agents hold public keys only (ECDSA P-256), so a stolen agent cannot forge commands.
/// </summary>
public sealed class SigningKeyRing
{
    private readonly Dictionary<string, ECDsa> _verify = new(StringComparer.Ordinal);
    private (string Id, ECDsa Key)? _signer;

    public static SigningKeyRing ForGateway(string keyId, ECDsa privateKey, IEnumerable<(string Id, ECDsa Public)>? previous = null)
    {
        var r = new SigningKeyRing { _signer = (keyId, privateKey) };
        r._verify[keyId] = privateKey;
        foreach (var (id, key) in previous ?? [])
        {
            r._verify[id] = key;
        }

        return r;
    }

    public static SigningKeyRing ForAgent(IEnumerable<(string Id, ECDsa Public)> keys)
    {
        var r = new SigningKeyRing();
        foreach (var (id, key) in keys)
        {
            r._verify[id] = key;
        }

        return r;
    }

    public IReadOnlyCollection<string> KeyIds => _verify.Keys;

    /// <summary>The public half of every key as SubjectPublicKeyInfo, for agents to trust. Never exposes a private key.</summary>
    public IReadOnlyList<(string Id, string SpkiBase64)> PublicKeys() => [.. _verify.Select(k => (k.Key, Convert.ToBase64String(k.Value.ExportSubjectPublicKeyInfo())))];

    public string? SigningKeyId => _signer?.Id;

    public SignedEnvelope Sign(CommandEnvelope envelope)
    {
        if (_signer is null)
        {
            throw new InvalidOperationException("This key ring holds no private signing key.");
        }

        var sig = _signer.Value.Key.SignData(envelope.Canonical(), HashAlgorithmName.SHA256);
        return new SignedEnvelope(envelope, _signer.Value.Id, Convert.ToBase64String(sig));
    }

    public VerifyOutcome Verify(SignedEnvelope signed, string ownTerminalId, DateTimeOffset now, TimeSpan clockSkew)
    {
        if (!_verify.TryGetValue(signed.KeyId, out var key))
        {
            return VerifyOutcome.UnknownKey;
        }

        byte[] sig;
        try
        {
            sig = Convert.FromBase64String(signed.Signature);
        }
        catch (FormatException)
        {
            return VerifyOutcome.BadSignature;
        }

        if (!key.VerifyData(signed.Envelope.Canonical(), sig, HashAlgorithmName.SHA256))
        {
            return VerifyOutcome.BadSignature;
        }

        if (!string.Equals(signed.Envelope.TerminalId, ownTerminalId, StringComparison.Ordinal))
        {
            return VerifyOutcome.WrongTerminal;
        }

        if (signed.Envelope.IssuedUtc - clockSkew > now)
        {
            return VerifyOutcome.NotYetValid;
        }

        return now > signed.Envelope.ExpiresUtc + clockSkew ? VerifyOutcome.Expired : VerifyOutcome.Valid;
    }
}
