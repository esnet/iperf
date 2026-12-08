using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using static SharpIperf.IperfProtocol;

namespace SharpIperf;

/// <summary>Hosts unauthenticated TCP throughput tests for iPerf3 clients.</summary>
public static class IperfServer
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Listens for timed iPerf3 TCP tests and serves one session at a time.</summary>
    /// <param name="endpoint">The local address and port to bind. Use port 5201 for the iPerf3 default.</param>
    /// <param name="cancellationToken">Stops the listener and closes active connections.</param>
    /// <returns>A task that completes when the listener stops.</returns>
    /// <exception cref="SocketException">The endpoint could not be bound or the listener failed.</exception>
    /// <remarks>Use a loopback endpoint for local tests. An address reachable from other machines allows
    /// clients on that network to run throughput tests without authentication.</remarks>
    public static async Task ListenAsync(IPEndPoint endpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var listener = new TcpListener(endpoint);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            listener.Start();
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await ServeSessionAsync(listener, client, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
                {
                    // A rejected, disconnected, or timed-out peer affects only its own session.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task ServeSessionAsync(TcpListener listener, TcpClient client, CancellationToken token)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(token);
        phase.CancelAfter(HandshakeTimeout);
        client.NoDelay = true;
        var peer = (IPEndPoint)client.Client.RemoteEndPoint!;
        using var control = client.GetStream();
        var cookie = new byte[CookieSize];
        await control.ReadExactlyAsync(cookie, phase.Token).ConfigureAwait(false);
        if (cookie[^1] != 0)
            return;

        await WriteStateAsync(control, State.Parameters, phase.Token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(control, phase.Token).ConfigureAwait(false);
        var settings = ReadSettings(json.RootElement);
        if (settings is null)
        {
            // The upstream client reads two network-order integers after SERVER_ERROR.
            const int NotImplemented = 13;
            var error = new byte[9];
            error[0] = (byte)State.ServerError;
            BinaryPrimitives.WriteInt32BigEndian(error.AsSpan(1), NotImplemented);
            await control.WriteAsync(error, phase.Token).ConfigureAwait(false);
            return;
        }

        var data = new List<TcpClient>(settings.Streams);
        try
        {
            await WriteStateAsync(control, State.CreateStreams, phase.Token).ConfigureAwait(false);
            while (data.Count < settings.Streams)
            {
                data.Add(await AcceptStreamAsync(listener, peer.Address, cookie, settings.NoDelay, phase.Token)
                    .ConfigureAwait(false));
            }

            phase.CancelAfter(TimeSpan.FromSeconds(settings.DurationSeconds) + HandshakeTimeout);
            await WriteStateAsync(control, State.Start, phase.Token).ConfigureAwait(false);
            await WriteStateAsync(control, State.Running, phase.Token).ConfigureAwait(false);
            var measurements = await MeasureAsync(control, data, settings, phase.Token).ConfigureAwait(false);
            foreach (var stream in data)
                stream.Dispose();
            data.Clear();

            if (measurements is null)
                return;

            phase.CancelAfter(HandshakeTimeout);
            await WriteStateAsync(control, State.ExchangeResults, phase.Token).ConfigureAwait(false);
            using var clientResults = await ReadJsonAsync(control, phase.Token).ConfigureAwait(false);
            if (clientResults.RootElement.ValueKind != JsonValueKind.Object)
                return;
            await WriteResultsAsync(control, measurements, settings.Reverse, phase.Token).ConfigureAwait(false);
            await WriteStateAsync(control, State.DisplayResults, phase.Token).ConfigureAwait(false);
            await ExpectAsync(control, State.Done, phase.Token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var stream in data)
                stream.Dispose();
        }
    }

    private static async Task<TcpClient> AcceptStreamAsync(TcpListener listener, IPAddress address, byte[] cookie,
        bool noDelay, CancellationToken token)
    {
        while (true)
        {
            var stream = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            try
            {
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                var endpoint = (IPEndPoint)stream.Client.RemoteEndPoint!;
                var candidate = new byte[CookieSize];
                var network = stream.GetStream();
                if (endpoint.Address.Equals(address))
                {
                    await network.ReadExactlyAsync(candidate, readDeadline.Token).ConfigureAwait(false);
                    if (candidate.AsSpan().SequenceEqual(cookie))
                    {
                        stream.NoDelay = noDelay;
                        return stream;
                    }
                }

                await WriteStateAsync(network, State.AccessDenied, readDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
            {
                // A different peer or a partial cookie must not attach to this test.
            }
            stream.Dispose();
            token.ThrowIfCancellationRequested();
        }
    }

    private static async Task<IperfMeasurement[]?> MeasureAsync(NetworkStream control, List<TcpClient> data,
        TestSettings settings, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        long start = Stopwatch.GetTimestamp();
        var tasks = data.Select(stream => TransferAsync(stream.Client, !settings.Reverse, start,
            settings.BlockSize, transfer.Token)).ToArray();
        var measurements = Task.WhenAll(tasks);
        State state;
        try
        {
            state = await ReadStateAsync(control, token).ConfigureAwait(false);
        }
        finally
        {
            transfer.Cancel();
            await measurements.ConfigureAwait(false);
        }

        if (state == State.ClientTerminated)
            return null;
        if (state != State.End)
            throw new IOException($"Expected iPerf3 state {State.End}, received {state}.");

        // Cancel pending I/O first, then send FIN on reverse streams before the result exchange.
        if (settings.Reverse)
            foreach (var stream in data)
                stream.Client.Shutdown(SocketShutdown.Send);

        return await measurements.ConfigureAwait(false);
    }

    private static TestSettings? ReadSettings(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || !Enabled(json, "tcp") ||
            Enabled(json, "udp") || Enabled(json, "sctp") || Enabled(json, "bidirectional") ||
            Enabled(json, "mptcp") || json.TryGetProperty("authtoken", out _) ||
            Nonzero(json, "omit") || Nonzero(json, "num") || Nonzero(json, "blockcount") ||
            Nonzero(json, "window") || Nonzero(json, "MSS") || Nonzero(json, "TOS") ||
            Nonzero(json, "flowlabel") || Nonzero(json, "get_server_output") ||
            json.TryGetProperty("server_affinity", out _) || json.TryGetProperty("congestion", out _))
            return null;

        bool reverse = Enabled(json, "reverse");
        if (reverse && (Nonzero(json, "bandwidth") || Nonzero(json, "fqrate")))
            return null;

        int duration = ReadInt(json, "time", 10);
        int streams = ReadInt(json, "parallel", 1);
        int blockSize = ReadInt(json, "len", DefaultBlockSize);
        if (duration is < 1 or > 3600 || streams is < 1 or > 128 || blockSize <= 0 ||
            blockSize > DefaultBlockSize)
            return null;

        return new TestSettings(duration, streams, blockSize, reverse, Enabled(json, "nodelay"));
    }

    private static int ReadInt(JsonElement json, string key, int fallback) =>
        !json.TryGetProperty(key, out var value) ? fallback :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : -1;

    private static bool Enabled(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool Nonzero(JsonElement json, string key) => ReadInt(json, key, 0) != 0;

    private sealed record TestSettings(int DurationSeconds, int Streams, int BlockSize, bool Reverse, bool NoDelay);
}
