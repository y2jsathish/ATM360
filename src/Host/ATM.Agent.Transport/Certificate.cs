using System.Security.Cryptography.X509Certificates;

namespace Atm360.Agent.Transport;

public sealed class CertificateProblem(string message) : Exception(message);

/// <summary>Finds the agent's client certificate in the Windows store and checks it is usable before it is offered to the server.</summary>
public static class ClientCertificate
{
    public static X509Certificate2 Load(TransportOptions o, TimeProvider time)
    {
        var thumb = TransportOptions.CleanThumbprint(o.CertificateThumbprint);
        var location = Enum.Parse<StoreLocation>(o.CertificateStoreLocation, true);
        var name = Enum.Parse<StoreName>(o.CertificateStoreName, true);
        using var store = new X509Store(name, location);
        try
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException)
        {
            throw new CertificateProblem($"The certificate store {location}\\{name} cannot be opened: {ex.Message}");
        }

        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, validOnly: false);
        if (found.Count == 0)
        {
            throw new CertificateProblem($"No certificate with thumbprint {thumb} in {location}\\{name}.");
        }

        var cert = found[0];
        if (!cert.HasPrivateKey)
        {
            throw new CertificateProblem("The certificate is installed without its private key, so it cannot authenticate. Re-import it with the private key.");
        }

        var now = time.GetUtcNow();
        if (cert.NotAfter.ToUniversalTime() <= now)
        {
            throw new CertificateProblem($"The certificate expired on {cert.NotAfter:u}.");
        }

        if (cert.NotBefore.ToUniversalTime() > now)
        {
            throw new CertificateProblem($"The certificate is not valid until {cert.NotBefore:u}. Check the ATM's clock.");
        }

        return cert;
    }

    /// <summary>Online unless the configuration says otherwise; an unknown value is rejected by <see cref="TransportOptions.Validate"/> and falls back to the strict mode here.</summary>
    public static X509RevocationMode ParseRevocationMode(string? value) =>
        Enum.TryParse<X509RevocationMode>(value, true, out var m) ? m : X509RevocationMode.Online;

    /// <summary>The HTTP client the agent uses in production: TLS 1.2 or 1.3, the machine's trust store for the server (never disabled), our client certificate.</summary>
    public static HttpClient CreateHttpClient(TransportOptions o, X509Certificate2 certificate)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                ClientCertificates = [certificate],
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                CertificateRevocationCheckMode = ParseRevocationMode(o.RevocationCheck),
            },
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),   // pick up a renewed certificate and DNS changes
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        return new HttpClient(handler, disposeHandler: true) { BaseAddress = new Uri(o.ServerUrl.TrimEnd('/') + "/"), Timeout = o.RequestTimeout };
    }
}
