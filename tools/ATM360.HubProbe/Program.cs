using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

// Usage: ATM360.HubProbe <hubUrl> <jwtFile> <seconds> [group: fleet | atm:<terminalId>] [caFile]
// Prints one JSON line per live message: {"atUtc":..., "kind":"AtmStatusChanged|EventsAccepted|AlertChanged", "payload":{...}}. TLS is always validated; a private CA is trusted by passing its PEM file.
if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: ATM360.HubProbe <hubUrl> <jwtFile> <seconds> [fleet|atm:<terminalId>] [caFile]");
    return 2;
}

var token = (await File.ReadAllTextAsync(args[1])).Trim();
var seconds = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
var group = args.Length > 3 ? args[3] : "fleet";
System.Security.Cryptography.X509Certificates.X509Certificate2? ca = args.Length > 4 ? System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(args[4]) : null;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

var conn = new HubConnectionBuilder().WithUrl(args[0], o =>
{
    o.AccessTokenProvider = () => Task.FromResult<string?>(token);
    o.HttpMessageHandlerFactory = _ =>
    {
        var h = new HttpClientHandler();
        if (ca is not null)
        {
            h.ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None)
                {
                    return true;
                }

                if (cert is null || chain is null)
                {
                    return false;
                }

                chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                return chain.Build(cert);
            };
        }

        return h;
    };
    o.WebSocketConfiguration = ws =>
    {
        ws.RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
        {
            if (errors == System.Net.Security.SslPolicyErrors.None)
            {
                return true;
            }

            if (ca is null || cert is null)
            {
                return false;
            }

            using var c2 = new System.Security.Cryptography.X509Certificates.X509Chain();
            c2.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
            c2.ChainPolicy.CustomTrustStore.Add(ca);
            c2.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
            return c2.Build(new System.Security.Cryptography.X509Certificates.X509Certificate2(cert));
        };
    };
}).Build();

void Emit(string kind, object payload) =>
    Console.WriteLine(JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, kind, payload }, json));

conn.On<JsonElement>("AtmStatusChanged", p => Emit("AtmStatusChanged", p));
conn.On<JsonElement>("EventsAccepted", p => Emit("EventsAccepted", p));
conn.On<JsonElement>("AlertChanged", p => Emit("AlertChanged", p));

await conn.StartAsync();
if (group == "fleet")
{
    await conn.InvokeAsync("JoinFleet");
}
else if (group.StartsWith("atm:", StringComparison.Ordinal))
{
    await conn.InvokeAsync("JoinAtm", group[4..]);
}
else
{
    await conn.InvokeAsync("JoinAlertChannel", group);
}

Console.WriteLine(JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, kind = "Joined", payload = new { group } }, json));
await Task.Delay(TimeSpan.FromSeconds(seconds));
await conn.StopAsync();
return 0;
