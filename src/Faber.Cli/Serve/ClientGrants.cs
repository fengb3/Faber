using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Credentials;

namespace Faber.Serve;

internal sealed record ClientGrant(Guid ClientId, string ClientName, string TokenHash);
internal sealed record Pairing(string Code, DateTime ExpiresAt);
internal sealed record Authorization(Guid ClientId, string AccessToken);
internal sealed record ClientInfo(Guid ClientId, string ClientName);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ClientGrant[]))]
[JsonSerializable(typeof(ClientInfo[]))]
[JsonSerializable(typeof(Pairing))]
[JsonSerializable(typeof(Authorization))]
[JsonSerializable(typeof(ServiceInfo))]
[JsonSerializable(typeof(ControlMessage))]
internal sealed partial class ServiceJson : JsonSerializerContext;

// A single service owns this file for its entire lifetime. Local changes arrive on its control pipe.
internal sealed class ClientGrants
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, (string Name, DateTime Expires)> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, HashSet<Action>> active = [];
    private readonly TimeProvider clock;
    private readonly string path;
    private ClientGrant[] grants;
    private DateTime retryAt;
    private int attempts;

    internal ClientGrants(string directory, TimeProvider clock)
    {
        this.clock = clock;
        path = Path.Combine(directory, "clients.json");
        try
        {
            using var file = File.OpenRead(path);
            grants = JsonSerializer.Deserialize(file, ServiceJson.Default.ClientGrantArray) ?? throw new JsonException();
            if (grants.Any(g => g is null || g.ClientId == Guid.Empty || string.IsNullOrWhiteSpace(g.ClientName)
                || g.TokenHash is not { Length: 64 }) || grants.DistinctBy(g => g.ClientId).Count() != grants.Length
                || grants.DistinctBy(g => g.TokenHash, StringComparer.Ordinal).Count() != grants.Length)
                throw new JsonException();
        }
        catch (FileNotFoundException)
        {
            grants = [];
        }
    }

    internal Pairing Issue(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl))
            throw new ArgumentException("请指定 1 至 100 个字符的客户端名称。");
        lock (gate)
        {
            DateTime now = clock.GetUtcNow().UtcDateTime;
            foreach (string key in pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                pending.Remove(key);
            var pairing = new Pairing(Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), now.AddMinutes(5));
            pending.Add(pairing.Code, (name, pairing.ExpiresAt));
            return pairing;
        }
    }

    internal Authorization? Exchange(string code, out int retryAfter)
    {
        lock (gate)
        {
            DateTime now = clock.GetUtcNow().UtcDateTime;
            if (now >= retryAt)
            {
                attempts = 0;
                retryAt = now.AddMinutes(1);
            }
            retryAfter = ++attempts > 30 ? (int)Math.Ceiling((retryAt - now).TotalSeconds) : 0;
            if (retryAfter > 0 || !pending.Remove(code, out var entry) || now >= entry.Expires) return null;

            var auth = new Authorization(Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            Save([.. grants, new(auth.ClientId, entry.Name, Hash(auth.AccessToken))]);
            return auth;
        }
    }

    internal ClientInfo[] Clients()
    {
        lock (gate) return grants.Select(g => new ClientInfo(g.ClientId, g.ClientName)).ToArray();
    }

    internal bool Revoke(Guid id)
    {
        HashSet<Action>? connections;
        lock (gate)
        {
            var remaining = grants.Where(g => g.ClientId != id).ToArray();
            if (remaining.Length == grants.Length) return false;
            Save(remaining);
            active.Remove(id, out connections);
            // Keep Release from returning a context to the server pool before abort completes.
            if (connections is not null)
                foreach (Action abort in connections) abort();
        }
        return true;
    }

    internal Guid? Authorize(string token, Action abort)
    {
        if (token.Length != 64 || !token.All(char.IsAsciiHexDigit)) return null;
        string digest = Hash(token);
        lock (gate)
        {
            var grant = Array.Find(grants, g => g.TokenHash == digest);
            if (grant is null) return null;
            if (!active.TryGetValue(grant.ClientId, out var connections))
            {
                connections = [];
                active.Add(grant.ClientId, connections);
            }
            connections.Add(abort);
            return grant.ClientId;
        }
    }

    internal void Release(Guid id, Action abort)
    {
        lock (gate)
            if (active.TryGetValue(id, out var connections) && connections.Remove(abort) && connections.Count == 0)
                active.Remove(id);
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private void Save(ClientGrant[] updated)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = PrinterCredentialStore.CreatePrivateFile(temporary))
            {
                JsonSerializer.Serialize(file, updated, ServiceJson.Default.ClientGrantArray);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            grants = updated;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
