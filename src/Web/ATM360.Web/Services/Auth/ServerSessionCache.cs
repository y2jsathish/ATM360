using System.Collections.Concurrent;

namespace Atm360.Web.Services.Auth;

/// <summary>
/// Holds API access tokens on the server, keyed by a random session id. The auth cookie carries only that id, so no access token ever reaches the browser,
/// its cookies, its storage or the rendered page. A restart empties it and users sign in again, which is the safe direction to fail.
/// </summary>
public sealed class ServerSessionCache(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset? Expires)> _map = new();

    public string Put(string token, DateTimeOffset? expires)
    {
        Purge();
        var sid = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        _map[sid] = (token, expires);
        return sid;
    }

    public bool TryGet(string? sid, out string token, out DateTimeOffset? expires)
    {
        token = string.Empty;
        expires = null;
        if (string.IsNullOrEmpty(sid) || !_map.TryGetValue(sid, out var v))
        {
            return false;
        }

        token = v.Token;
        expires = v.Expires;
        return true;
    }

    public void Remove(string? sid)
    {
        if (!string.IsNullOrEmpty(sid))
        {
            _map.TryRemove(sid, out _);
        }
    }

    public int Count => _map.Count;

    private void Purge()
    {
        var now = time.GetUtcNow();
        foreach (var kv in _map.Where(kv => kv.Value.Expires is { } e && e < now.AddHours(-1)).ToList())
        {
            _map.TryRemove(kv.Key, out _);
        }
    }
}
