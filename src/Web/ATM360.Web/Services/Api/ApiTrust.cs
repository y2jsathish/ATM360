using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Atm360.Web.Configuration;

namespace Atm360.Web.Services.Api;

public static class ApiTrust
{
    /// <summary>
    /// With a private CA configured the server certificate must chain to exactly that CA and match the host name; otherwise null, which means the OS trust
    /// store applies. Certificate validation is never turned off. Revocation is not checked on the private-CA path because DEV CAs publish no CRL.
    /// </summary>
    public static RemoteCertificateValidationCallback? Validator(PortalOptions.ApiSection api)
    {
        if (string.IsNullOrWhiteSpace(api.TrustedCaFile))
        {
            return null;
        }

        var ca = X509CertificateLoader.LoadCertificateFromFile(api.TrustedCaFile);
        return (_, cert, _, errors) =>
        {
            if (cert is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(new X509Certificate2(cert));
        };
    }

    public static HttpMessageHandler CreateHandler(PortalOptions.ApiSection api)
    {
        var h = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var v = Validator(api);
        if (v is not null)
        {
            h.SslOptions.RemoteCertificateValidationCallback = v;
        }

        return h;
    }
}
