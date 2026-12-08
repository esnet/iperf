using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpIperf;

internal static class AdmissionChecks
{
    internal static async Task RunAsync(IPAddress address, int port)
    {
        var endpoint = new IPEndPoint(address, port);
        using (var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var server = IperfServer.ListenConfiguredAsync(endpoint, new() { AllowedNetworks = [] }, stopped.Token);
            try
            {
                using var client = new TcpClient(address.AddressFamily);
                await client.ConnectAsync(endpoint, stopped.Token);
                if (await client.GetStream().ReadAsync(new byte[1], stopped.Token) != 0)
                    throw new InvalidOperationException("Empty allowlist admitted a client.");
            }
            finally
            {
                stopped.Cancel();
                await server;
            }
        }

        using var rsa = RSA.Create(2048);
        var hash = Convert.ToHexString(SHA256.HashData("{qa}fixture"u8));
        var auth = new IperfServerAuthentication(rsa.ExportPkcs8PrivateKeyPem(), new Dictionary<string, string> { ["qa"] = hash });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = IperfServer.ListenConfiguredAsync(endpoint, new()
        {
            Authentication = auth,
            ConnectTimeout = TimeSpan.FromMilliseconds(250),
            MaxFailedAttempts = 1,
            AttemptWindow = TimeSpan.FromSeconds(2)
        }, deadline.Token);
        string Token()
        {
            var payload = FormattableString.Invariant($"user: qa\npwd:  fixture\nts:   {DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            return Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(payload), RSAEncryptionPadding.OaepSHA1));
        }
        async Task CheckAsync(string credential, bool accepted)
        {
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(endpoint, deadline.Token);
            using var stream = client.GetStream();
            await stream.WriteAsync(new byte[37], deadline.Token);
            var state = new byte[1];
            await stream.ReadExactlyAsync(state, deadline.Token);
            if (state[0] != 9)
                throw new InvalidOperationException("Expected parameter negotiation.");
            var parameters = JsonSerializer.SerializeToUtf8Bytes(new { tcp = true, time = 1, authtoken = credential });
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, parameters.Length);
            await stream.WriteAsync(size, deadline.Token);
            await stream.WriteAsync(parameters, deadline.Token);
            await stream.ReadExactlyAsync(state, deadline.Token);
            if (state[0] != (accepted ? 10 : 254))
                throw new InvalidOperationException("Unexpected admission response.");
            if (!accepted)
            {
                var error = new byte[8];
                await stream.ReadExactlyAsync(error, deadline.Token);
                if (BinaryPrimitives.ReadInt32BigEndian(error) != 142)
                    throw new InvalidOperationException("Expected stock authentication rejection.");
            }
        }
        try
        {
            string used = Token();
            await CheckAsync(used, true);
            await Task.Delay(350, deadline.Token);
            await CheckAsync(used.Insert(4, " "), false);
            await CheckAsync(Token(), false);
            await Task.Delay(2200, deadline.Token);
            await CheckAsync(Token(), true);
            Console.WriteLine("Allowlist, replay rejection, failed-attempt limit and recovery passed.");
        }
        finally
        {
            deadline.Cancel();
            await listener;
        }
    }
}
