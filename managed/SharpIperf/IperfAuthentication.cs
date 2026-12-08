using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SharpIperf;

/// <summary>Credentials and server public key used for iPerf3 authentication.</summary>
public sealed class IperfClientAuthentication
{
    /// <summary>Creates credentials for a stock or managed iPerf3 server.</summary>
    /// <param name="username">The authorized username.</param>
    /// <param name="password">The password for that user.</param>
    /// <param name="publicKeyPem">The server RSA public key in PEM format.</param>
    public IperfClientAuthentication(string username, string password, string publicKeyPem)
    {
        ArgumentException.ThrowIfNullOrEmpty(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
        if (username.Any(char.IsWhiteSpace) || password.Any(char.IsWhiteSpace) ||
            username.Contains('\0') || password.Contains('\0'))
            throw new ArgumentException("iPerf3 credentials cannot contain whitespace or null characters.");

        Username = username;
        Password = password;
        PublicKeyPem = publicKeyPem;
    }

    internal string Username { get; }
    internal string Password { get; }
    internal string PublicKeyPem { get; }
}

/// <summary>Requires credentials encrypted to the listener's RSA key using iPerf3 RSA-OAEP.</summary>
public sealed class IperfServerAuthentication
{
    /// <summary>Creates an authentication policy from an RSA private key and authorized user hashes.</summary>
    /// <param name="privateKeyPem">The listener RSA private key in PEM format.</param>
    /// <param name="authorizedUsers">Username-to-hex SHA-256 hashes in the stock iPerf3 format.</param>
    public IperfServerAuthentication(string privateKeyPem, IReadOnlyDictionary<string, string> authorizedUsers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        ArgumentNullException.ThrowIfNull(authorizedUsers);
        if (authorizedUsers.Count == 0)
            throw new ArgumentException("At least one authorized user is required.", nameof(authorizedUsers));

        PrivateKeyPem = privateKeyPem;
        Hashes = authorizedUsers.ToDictionary(pair => pair.Key, pair => Convert.FromHexString(pair.Value), StringComparer.Ordinal);
        if (Hashes.Values.Any(hash => hash.Length != 32))
            throw new ArgumentException("Authorized user hashes must contain 32 bytes.", nameof(authorizedUsers));
    }

    internal string PrivateKeyPem { get; }
    internal IReadOnlyDictionary<string, byte[]> Hashes { get; }
}

internal static class IperfAuthentication
{
    internal const int ClockSkewSeconds = 10;

    internal static string CreateToken(IperfClientAuthentication authentication)
    {
        using var key = RSA.Create();
        key.ImportFromPem(authentication.PublicKeyPem);
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] plaintext = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"user: {authentication.Username}\npwd:  {authentication.Password}\nts:   {timestamp}"));
        try
        {
            // Stock iPerf3's RSA-OAEP uses OpenSSL's default SHA-1 OAEP parameters.
            return Convert.ToBase64String(key.Encrypt(plaintext, RSAEncryptionPadding.OaepSHA1));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static bool Authorize(JsonElement parameters, IperfServerAuthentication authentication, RSA privateKey)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("authtoken", out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { } token ||
            token.Length > ((privateKey.KeySize / 8 + 2) / 3) * 4 + 16)
            return false;

        try
        {
            byte[] plaintext = privateKey.Decrypt(Convert.FromBase64String(token), RSAEncryptionPadding.OaepSHA1);
            try
            {
                var fields = Encoding.UTF8.GetString(plaintext).Split('\n');
                if (fields.Length != 3 || !fields[0].StartsWith("user: ", StringComparison.Ordinal) ||
                    !fields[1].StartsWith("pwd:  ", StringComparison.Ordinal) ||
                    !fields[2].StartsWith("ts:   ", StringComparison.Ordinal) ||
                    !long.TryParse(fields[2].AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out long timestamp))
                    return false;

                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string username = fields[0][6..];
                if (timestamp < now - ClockSkewSeconds || timestamp > now + ClockSkewSeconds ||
                    !authentication.Hashes.TryGetValue(username, out var expected))
                    return false;

                byte[] salted = Encoding.UTF8.GetBytes($"{{{username}}}{fields[1][6..]}");
                try
                {
                    return CryptographicOperations.FixedTimeEquals(SHA256.HashData(salted), expected);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(salted);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
