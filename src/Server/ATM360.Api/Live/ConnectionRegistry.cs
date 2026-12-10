using System.Collections.Concurrent;

namespace Atm360.Api.Live;

/// <summary>One dashboard connection held by this node.</summary>
public sealed class LiveConnection(string connectionId, string user, DateTime connectedUtc)
{
    private readonly HashSet<string> _groups = new(StringComparer.Ordinal);

    public string ConnectionId { get; } = connectionId;

    public string User { get; } = user;

    public DateTime ConnectedUtc { get; } = connectedUtc;

    public IReadOnlyCollection<string> Groups
    {
        get
        {
            lock (_groups)
            {
                return [.. _groups];
            }
        }
    }

    internal void Add(string group)
    {
        lock (_groups)
        {
            _groups.Add(group);
        }
    }

    internal void Remove(string group)
    {
        lock (_groups)
        {
            _groups.Remove(group);
        }
    }
}

/// <summary>
/// The connections held by this node and the groups each has joined. It is the source of presence reports and of the per-node counts an operator reads.
/// It holds no cross-node state: the database table written by the presence reporter is the cluster-wide view.
/// </summary>
public sealed class ConnectionRegistry(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, LiveConnection> _connections = new(StringComparer.Ordinal);

    public int Count => _connections.Count;

    public void Connected(string connectionId, string user) => _connections[connectionId] = new LiveConnection(connectionId, user, time.GetUtcNow().UtcDateTime);

    public void Disconnected(string connectionId) => _connections.TryRemove(connectionId, out _);

    public void Joined(string connectionId, string group)
    {
        if (_connections.TryGetValue(connectionId, out var c))
        {
            c.Add(group);
        }
    }

    public void Left(string connectionId, string group)
    {
        if (_connections.TryGetValue(connectionId, out var c))
        {
            c.Remove(group);
        }
    }

    public IReadOnlyList<LiveConnection> Snapshot() => [.. _connections.Values];

    public int GroupMembers(string group) => _connections.Values.Count(c => c.Groups.Contains(group));
}
