using System.Text;
using System.Text.Json;
using Atm360.Api.Services;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Atm360.Api.Live;

/// <summary>One message on the relay: what to send, to which groups, and who sent it (so the sender does not deliver it twice).</summary>
public sealed record RelayEnvelope(string Node, string Method, string[] Groups, JsonElement Payload, DateTime SentUtc);

/// <summary>
/// ATM360's relay over a RabbitMQ fanout exchange. Every node publishes what it delivers locally and delivers what the other nodes publish.
/// Messages are transient and short-lived: a dashboard that missed one while a node or the broker was down reloads from the REST API on reconnect
/// (the client already does this on its Resynchronise event), so durability would only add cost.
/// A node that only publishes (the agent site, which holds no hub) sets <c>consume</c> to false.
/// </summary>
public sealed class RabbitMqRelay(IOptions<LiveOptions> options, IHubDelivery local, bool consume, TimeProvider time, ILogger<RabbitMqRelay> log) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly LiveOptions _o = options.Value;
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private IConnection? _connection;
    private IChannel? _publishChannel;
    private long _published;
    private long _received;
    private long _skippedOwn;
    private long _publishFailures;

    public bool IsConnected => _connection is { IsOpen: true } && _publishChannel is { IsOpen: true };

    public long Published => Interlocked.Read(ref _published);

    public long Received => Interlocked.Read(ref _received);

    public long SkippedOwn => Interlocked.Read(ref _skippedOwn);

    public long PublishFailures => Interlocked.Read(ref _publishFailures);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAsync(ct);
                log.LogInformation("RabbitMQ relay connected to {Host}:{Port} as node {Node} (consume: {Consume}).", _o.RabbitMq.Host, _o.RabbitMq.Port, _o.NodeName, consume);
                // The client library recovers a dropped connection and its topology by itself. This loop only starts over when recovery has not
                // succeeded for a minute, for example after a broker restart that lost the user or the virtual host.
                DateTime? downSince = null;
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), time, ct);
                    if (IsConnected)
                    {
                        downSince = null;
                        continue;
                    }

                    downSince ??= time.GetUtcNow().UtcDateTime;
                    if (time.GetUtcNow().UtcDateTime - downSince > TimeSpan.FromMinutes(1))
                    {
                        throw new InvalidOperationException("The RabbitMQ connection did not recover for one minute.");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "RabbitMQ relay could not connect; retrying in 5 s. Pushes from this node reach only its own clients meanwhile.");
                await DisposeConnectionAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), time, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        await DisposeConnectionAsync();
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var r = _o.RabbitMq;
        var factory = new ConnectionFactory
        {
            HostName = r.Host,
            Port = r.Port,
            VirtualHost = r.VirtualHost,
            UserName = r.UserName,
            Password = r.Password,
            Ssl = new SslOption { Enabled = r.UseTls, ServerName = r.Host },
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(3),
            ClientProvidedName = "atm360-" + _o.NodeName,
        };
        var connection = await factory.CreateConnectionAsync(ct);
        var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.ExchangeDeclareAsync(r.Exchange, ExchangeType.Fanout, durable: false, autoDelete: false, cancellationToken: ct);
        if (consume)
        {
            var queue = (await channel.QueueDeclareAsync(queue: string.Empty, durable: false, exclusive: true, autoDelete: true, cancellationToken: ct)).QueueName;
            await channel.QueueBindAsync(queue, r.Exchange, string.Empty, cancellationToken: ct);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, ea) => await OnReceivedAsync(ea.Body.ToArray());
            await channel.BasicConsumeAsync(queue, autoAck: true, consumer, ct);
        }

        _connection = connection;
        _publishChannel = channel;
    }

    private async Task OnReceivedAsync(byte[] body)
    {
        try
        {
            var env = JsonSerializer.Deserialize<RelayEnvelope>(body, Json);
            if (env is null)
            {
                return;
            }

            if (string.Equals(env.Node, _o.NodeName, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _skippedOwn);
                return;
            }

            Interlocked.Increment(ref _received);
            await local.SendAsync(env.Groups, env.Method, env.Payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "A relayed dashboard message could not be delivered and was dropped.");
        }
    }

    /// <summary>Best effort: a broker outage or a slow broker never blocks or fails the caller. Returns whether the message was handed to the broker.</summary>
    public async Task<bool> PublishAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct)
    {
        var channel = _publishChannel;
        if (channel is not { IsOpen: true })
        {
            Interlocked.Increment(ref _publishFailures);
            return false;
        }

        var env = new RelayEnvelope(_o.NodeName, method, [.. groups], JsonSerializer.SerializeToElement(payload, Json), time.GetUtcNow().UtcDateTime);
        var body = JsonSerializer.SerializeToUtf8Bytes(env, Json);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await _publishGate.WaitAsync(timeout.Token);
            try
            {
                await channel.BasicPublishAsync(_o.RabbitMq.Exchange, string.Empty, mandatory: false, new BasicProperties { Expiration = "15000", DeliveryMode = DeliveryModes.Transient }, body, timeout.Token);
            }
            finally
            {
                _publishGate.Release();
            }

            Interlocked.Increment(ref _published);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _publishFailures);
            log.LogWarning(ex, "Could not relay a dashboard message to the other nodes. This node's own clients still received it.");
            return false;
        }
    }

    private async Task DisposeConnectionAsync()
    {
        var c = _connection;
        _connection = null;
        _publishChannel = null;
        if (c is not null)
        {
            try
            {
                await c.CloseAsync();
                c.Dispose();
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }
}

/// <summary>Delivers to this node's clients and relays to the other nodes.</summary>
public sealed class RelayingDelivery(IHubDelivery local, RabbitMqRelay relay) : IHubDelivery
{
    public async Task SendAsync(IReadOnlyList<string> groups, string method, object payload, CancellationToken ct)
    {
        await local.SendAsync(groups, method, payload, ct);
        await relay.PublishAsync(groups, method, payload, ct);
    }
}
