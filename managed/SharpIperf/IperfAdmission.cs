using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace SharpIperf;

// Each listener processes one control session at a time and owns its admission state.
internal sealed class IperfAdmission
{
    private readonly IPNetwork[] networks;
    private readonly IperfListenerOptions options;
    private readonly Dictionary<string, DateTimeOffset> tokens = new();
    private readonly Dictionary<IPAddress, (DateTimeOffset Until, int Count)> failures = new();

    internal IperfAdmission(IperfListenerOptions options)
    {
        this.options = options;
        networks = options.AllowedNetworks?.ToArray() ?? [];
        if (options.MaxDataStreams is < 1 or > 256 || options.MaxTestSeconds is < 1 or > 3660 ||
            options.MaxBlockSize is < 1 or > IperfSocketOptions.MaxTcpBlockSize ||
            options.MaxSocketWindow is < 0 or > IperfSocketOptions.MaxBufferSize ||
            options.MaxFixedBytes is < 1 or > IperfSocketOptions.MaxExactJsonInteger ||
            options.MaxFailedAttempts < 1 || options.AttemptWindow <= TimeSpan.Zero ||
            options.AttemptWindow > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid listener admission limits.");
    }

    internal bool Allows(IPAddress address)
    {
        var native = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return options.AllowedNetworks is null || networks.Any(network => network.Contains(native));
    }

    internal bool Authorize(IPAddress peer, JsonElement json, IperfServerAuthentication policy, RSA key)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var address in failures.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray())
            failures.Remove(address);
        if (failures.TryGetValue(peer, out var existing) && existing.Count >= options.MaxFailedAttempts)
            return false;
        if (existing.Count == 0 && failures.Count >= 4096)
            return false;
        foreach (var token in tokens.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            tokens.Remove(token);
        if (tokens.Count >= 4096)
            return false;

        if (IperfAuthentication.Authorize(json, policy, key))
        {
            // Hash decoded ciphertext so alternative Base64 spellings identify the same token.
            byte[] cipher = Convert.FromBase64String(json.GetProperty("authtoken").GetString()!);
            var fingerprint = Convert.ToHexString(SHA256.HashData(cipher));
            if (tokens.TryAdd(fingerprint, now.AddSeconds(2 * IperfAuthentication.ClockSkewSeconds + 1)))
                return true;
        }

        failures[peer] = (existing.Count == 0 ? now + options.AttemptWindow : existing.Until, existing.Count + 1);
        return false;
    }
}
