namespace Atm360.Api.Live;

public enum Backplane
{
    /// <summary>One process delivers to its own clients only. Fine for a single user-site node whose pushes all originate in that process.</summary>
    None = 0,

    /// <summary>Microsoft's StackExchange.Redis backplane. Every node publishes to Redis and delivers what it receives to its own clients.</summary>
    Redis,

    /// <summary>Azure SignalR Service. Clients hold their connections with the service; nodes only hold a small number of server connections.</summary>
    AzureSignalR,

    /// <summary>ATM360's own relay over a RabbitMQ fanout exchange: a node delivers locally and publishes; every other node delivers what it receives.</summary>
    RabbitMq,
}

/// <summary>Configuration section "Live". Everything defaults to a single node with no backplane, the behaviour before Phase 15A.</summary>
public sealed class LiveOptions
{
    public const string SectionName = "Live";

    public Backplane Backplane { get; set; } = Backplane.None;

    /// <summary>Identifies this node in presence reports and in relay messages. Defaults to the machine name.</summary>
    public string NodeName { get; set; } = Environment.MachineName;

    public RedisOptions Redis { get; set; } = new();

    public AzureOptions Azure { get; set; } = new();

    public RabbitMqOptions RabbitMq { get; set; } = new();

    public PresenceOptions Presence { get; set; } = new();

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(NodeName) || NodeName.Length > 64)
        {
            e.Add("Live:NodeName must be 1 to 64 characters.");
        }

        switch (Backplane)
        {
            case Backplane.Redis:
                if (string.IsNullOrWhiteSpace(Redis.ConnectionString))
                {
                    e.Add("Live:Redis:ConnectionString is required for the Redis backplane (supply it from a secret, not a file).");
                }

                if (string.IsNullOrWhiteSpace(Redis.ChannelPrefix))
                {
                    e.Add("Live:Redis:ChannelPrefix must not be empty.");
                }

                break;
            case Backplane.AzureSignalR:
                if (string.IsNullOrWhiteSpace(Azure.ConnectionString))
                {
                    e.Add("Live:Azure:ConnectionString is required for Azure SignalR Service (supply it from a secret, not a file).");
                }

                break;
            case Backplane.RabbitMq:
                if (string.IsNullOrWhiteSpace(RabbitMq.Host))
                {
                    e.Add("Live:RabbitMq:Host is required for the RabbitMQ relay.");
                }

                if (RabbitMq.Port is < 1 or > 65535)
                {
                    e.Add("Live:RabbitMq:Port must be 1 to 65535.");
                }

                if (string.IsNullOrWhiteSpace(RabbitMq.Exchange))
                {
                    e.Add("Live:RabbitMq:Exchange must not be empty.");
                }

                break;
        }

        if (Presence.FlushInterval < TimeSpan.FromSeconds(5) || Presence.StaleAfter < Presence.FlushInterval * 2)
        {
            e.Add("Live:Presence:FlushInterval must be at least 5 seconds and StaleAfter at least twice that.");
        }

        return e;
    }
}

public sealed class RedisOptions
{
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Separates ATM360 channels from anything else on the same Redis.</summary>
    public string ChannelPrefix { get; set; } = "atm360";
}

public sealed class AzureOptions
{
    public string ConnectionString { get; set; } = string.Empty;
}

public sealed class RabbitMqOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 5672;

    public string VirtualHost { get; set; } = "/";

    public string UserName { get; set; } = "atm360";

    /// <summary>Supply from a secret store or an environment variable (Live__RabbitMq__Password). Never commit it.</summary>
    public string Password { get; set; } = string.Empty;

    public bool UseTls { get; set; }

    public string Exchange { get; set; } = "atm360.live";
}

public sealed class PresenceOptions
{
    /// <summary>How often a node writes its connections to the database.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A session not refreshed for this long is treated as gone (a node that crashed cannot remove its own rows).</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(2);
}
