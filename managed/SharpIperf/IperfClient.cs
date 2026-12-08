using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SharpIperf;

/// <summary>Connection and test settings for a TCP iPerf3 session.</summary>
/// <param name="Host">The server hostname or IPv4 or IPv6 address.</param>
public sealed record IperfOptions(string Host)
{
    /// <summary>Gets the server TCP port. The default is 5201.</summary>
    public int Port { get; init; } = 5201;
    /// <summary>Gets the transfer duration in whole seconds, from 1 to 3600.</summary>
    public int DurationSeconds { get; init; } = 10;
    /// <summary>Gets the number of concurrent TCP streams, from 1 to 128.</summary>
    public int ParallelStreams { get; init; } = 1;
    /// <summary>Gets whether the server sends data to the client.</summary>
    public bool Reverse { get; init; }
}

/// <summary>Transfer counters measured by one endpoint.</summary>
/// <param name="Bytes">The number of payload bytes transferred.</param>
/// <param name="Duration">The measurement interval.</param>
public sealed record IperfMeasurement(long Bytes, TimeSpan Duration)
{
    /// <summary>Gets the average throughput in bits per second.</summary>
    public double BitsPerSecond => Duration > TimeSpan.Zero ? Bytes * 8d / Duration.TotalSeconds : 0;
}

/// <summary>Sender and receiver measurements for one data stream.</summary>
/// <param name="Id">The iPerf3 protocol stream identifier.</param>
/// <param name="Sender">The measurement reported by the transmitting endpoint.</param>
/// <param name="Receiver">The measurement reported by the receiving endpoint.</param>
public sealed record IperfStreamResult(int Id, IperfMeasurement Sender, IperfMeasurement Receiver);
/// <summary>The aggregate and per-stream results of a completed test.</summary>
/// <param name="Reverse">Whether the server was the sender.</param>
/// <param name="Sender">Total bytes and the longest measurement interval on the sending endpoint.</param>
/// <param name="Receiver">Total bytes and the longest measurement interval on the receiving endpoint.</param>
/// <param name="Streams">The individual stream results in connection order.</param>
public sealed record IperfResult(bool Reverse, IperfMeasurement Sender, IperfMeasurement Receiver,
    IReadOnlyList<IperfStreamResult> Streams);

/// <summary>Runs managed TCP throughput tests against iPerf3 servers.</summary>
public static class IperfClient
{
    private const int BlockSize = 128 * 1024;
    private const int MaxJsonSize = 1024 * 1024;

    private enum State : byte
    {
        Start = 1,
        Running = 2,
        End = 4,
        Parameters = 9,
        CreateStreams = 10,
        ServerTerminated = 11,
        ExchangeResults = 13,
        DisplayResults = 14,
        Done = 16,
        AccessDenied = 255,
        ServerError = 254
    }

    /// <summary>Runs a timed TCP test and exchanges measurements with the server.</summary>
    /// <param name="options">The server endpoint and test settings.</param>
    /// <param name="cancellationToken">A token that cancels the session and closes its sockets.</param>
    /// <returns>The aggregate and per-stream results reported by both endpoints.</returns>
    /// <exception cref="IOException">The connection closed or the server rejected or violated the protocol.</exception>
    /// <exception cref="SocketException">A socket connection could not be established.</exception>
    /// <exception cref="TimeoutException">The session exceeded the requested duration plus 30 seconds.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled the session.</exception>
    public static async Task<IperfResult> RunAsync(IperfOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DurationSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.DurationSeconds, 3600);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ParallelStreams, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ParallelStreams, 128);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.DurationSeconds + 30));
        try
        {
            return await RunSessionAsync(options, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The iPerf3 session exceeded its time limit.", exception);
        }
    }

    private static async Task<IperfResult> RunSessionAsync(IperfOptions options, CancellationToken token)
    {
        // The control socket and each data socket share a 37-byte, null-terminated cookie.
        var cookie = Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D") + "\0");
        using var controlClient = await ConnectControlAsync(options, token).ConfigureAwait(false);
        controlClient.NoDelay = true;
        // Keep every data socket on the address selected by the control connection.
        var endpoint = (IPEndPoint)controlClient.Client.RemoteEndPoint!;
        var address = endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address;
        using var control = controlClient.GetStream();

        await control.WriteAsync(cookie, token).ConfigureAwait(false);
        await ExpectAsync(control, State.Parameters, token).ConfigureAwait(false);
        var parameters = new Dictionary<string, object>
        {
            ["tcp"] = true,
            ["time"] = options.DurationSeconds,
            ["parallel"] = options.ParallelStreams,
            ["len"] = BlockSize
        };
        // iPerf3 enables reverse mode when the key is present.
        if (options.Reverse)
            parameters["reverse"] = true;

        await WriteJsonAsync(control, parameters, token).ConfigureAwait(false);
        await ExpectAsync(control, State.CreateStreams, token).ConfigureAwait(false);

        var clients = new List<TcpClient>(options.ParallelStreams);
        try
        {
            for (int i = 0; i < options.ParallelStreams; i++)
            {
                var client = new TcpClient(address.AddressFamily);
                clients.Add(client);
                await client.ConnectAsync(address, endpoint.Port, token).ConfigureAwait(false);
                await client.GetStream().WriteAsync(cookie, token).ConfigureAwait(false);
            }

            await ExpectAsync(control, State.Start, token).ConfigureAwait(false);
            await ExpectAsync(control, State.Running, token).ConfigureAwait(false);
            var local = await MeasureAsync(control, clients, options, token).ConfigureAwait(false);

            await WriteJsonAsync(control, new
            {
                cpu_util_total = 0,
                cpu_util_user = 0,
                cpu_util_system = 0,
                sender_has_retransmits = options.Reverse ? -1 : 0,
                streams = local.Select((measurement, i) => new
                {
                    id = StreamId(i),
                    bytes = measurement.Bytes,
                    retransmits = -1,
                    jitter = 0,
                    errors = 0,
                    packets = 0,
                    start_time = 0,
                    end_time = measurement.Duration.TotalSeconds
                })
            }, token).ConfigureAwait(false);

            using var remoteJson = await ReadJsonAsync(control, token).ConfigureAwait(false);
            var result = ReadResult(remoteJson.RootElement, local, options.Reverse);
            await ExpectAsync(control, State.DisplayResults, token).ConfigureAwait(false);
            await control.WriteAsync(new byte[] { (byte)State.Done }, token).ConfigureAwait(false);
            // The peer closes the control connection once it has consumed IPERF_DONE.
            var trailing = new byte[1];
            if (await control.ReadAsync(trailing, token).ConfigureAwait(false) != 0)
                throw new IOException("The iPerf3 server sent unexpected data after the test completed.");
            return result;
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
        }
    }

    private static async Task<TcpClient> ConnectControlAsync(IperfOptions options, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(options.Host, options.Port, token).ConfigureAwait(false);
                return client;
            }
            catch (SocketException exception) when (attempt < 3 &&
                exception.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset)
            {
                // A stock server may briefly rebind its listener while resetting the preceding test.
                client.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    private static async Task<IperfMeasurement[]> MeasureAsync(NetworkStream control, List<TcpClient> clients,
        IperfOptions options, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        var start = Stopwatch.GetTimestamp();
        var duration = Task.Delay(TimeSpan.FromSeconds(options.DurationSeconds), token);
        var transfers = clients.Select(client =>
            TransferAsync(client.Client, options.Reverse, start, transfer.Token)).ToArray();
        try
        {
            var ended = await Task.WhenAny(transfers.Cast<Task>().Append(duration)).ConfigureAwait(false);
            if (ended != duration)
            {
                await ended.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new IOException("An iPerf3 data connection closed before the test ended.");
            }

            await duration.ConfigureAwait(false);
            if (!options.Reverse)
                transfer.Cancel();

            await control.WriteAsync(new byte[] { (byte)State.End }, token).ConfigureAwait(false);
            await ExpectAsync(control, State.ExchangeResults, token).ConfigureAwait(false);
            // Stock iPerf3 closes its data sockets at TEST_END. Drain queued reverse payload to EOF.
            if (options.Reverse)
                await Task.WhenAll(transfers).ConfigureAwait(false);
        }
        finally
        {
            transfer.Cancel();
            // Observe all transfers before disposing their sockets.
            await Task.WhenAll(transfers).ConfigureAwait(false);
        }

        return await Task.WhenAll(transfers).ConfigureAwait(false);
    }

    private static async Task<IperfMeasurement> TransferAsync(Socket socket, bool reverse, long start,
        CancellationToken token)
    {
        // Allow each parallel stream to start independently, even when socket I/O completes inline.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var buffer = new byte[BlockSize];
        if (!reverse)
            Random.Shared.NextBytes(buffer);

        long bytes = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Socket operations report partial transfers, including a send interrupted between writes.
                int count = reverse
                    ? await socket.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false)
                    : await socket.SendAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                if (count == 0)
                    break;
                bytes += count;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return new IperfMeasurement(bytes, Stopwatch.GetElapsedTime(start));
    }

    // Stock iPerf3 assigns IDs 1, 3, 4, ... in connection order.
    private static int StreamId(int index) => index == 0 ? 1 : index + 2;

    private static IperfResult ReadResult(JsonElement json, IperfMeasurement[] local, bool reverse)
    {
        var remote = new Dictionary<int, IperfMeasurement>();
        try
        {
            foreach (var stream in json.GetProperty("streams").EnumerateArray())
            {
                int id = stream.GetProperty("id").GetInt32();
                long bytes = stream.GetProperty("bytes").GetInt64();
                double seconds = stream.GetProperty("end_time").GetDouble() - stream.GetProperty("start_time").GetDouble();
                if (bytes < 0 || !double.IsFinite(seconds) || seconds < 0 || seconds > 7200 ||
                    !remote.TryAdd(id, new IperfMeasurement(bytes, TimeSpan.FromSeconds(seconds))))
                    throw new IOException("The iPerf3 server returned invalid stream measurements.");
            }
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new IOException("The iPerf3 server returned malformed results.", exception);
        }

        if (remote.Count != local.Length)
            throw new IOException("The iPerf3 server returned an unexpected number of streams.");

        var streams = new List<IperfStreamResult>(local.Length);
        for (int i = 0; i < local.Length; i++)
        {
            int id = StreamId(i);
            if (!remote.TryGetValue(id, out var peer))
                throw new IOException($"The iPerf3 server omitted stream {id}.");

            streams.Add(reverse
                ? new IperfStreamResult(id, peer, local[i])
                : new IperfStreamResult(id, local[i], peer));
        }

        return new IperfResult(reverse, Aggregate(streams.Select(s => s.Sender)),
            Aggregate(streams.Select(s => s.Receiver)), streams.AsReadOnly());
    }

    private static IperfMeasurement Aggregate(IEnumerable<IperfMeasurement> measurements)
    {
        long bytes = 0;
        var duration = TimeSpan.Zero;
        foreach (var measurement in measurements)
        {
            if (measurement.Bytes > long.MaxValue - bytes)
                throw new IOException("The iPerf3 stream byte counts exceed the supported range.");
            bytes += measurement.Bytes;
            if (measurement.Duration > duration)
                duration = measurement.Duration;
        }

        return new IperfMeasurement(bytes, duration);
    }

    private static async Task ExpectAsync(NetworkStream control, State expected, CancellationToken token)
    {
        var state = new byte[1];
        await control.ReadExactlyAsync(state, token).ConfigureAwait(false);
        var actual = (State)state[0];
        if (actual == expected)
            return;
        if (actual == State.ServerError)
        {
            var error = new byte[8];
            await control.ReadExactlyAsync(error, token).ConfigureAwait(false);
            throw new IOException($"iPerf3 server error {BinaryPrimitives.ReadInt32BigEndian(error)} " +
                $"(system error {BinaryPrimitives.ReadInt32BigEndian(error.AsSpan(4))}).");
        }

        throw new IOException(actual switch
        {
            State.AccessDenied => "The iPerf3 server denied the session. It may already be running a test.",
            State.ServerTerminated => "The iPerf3 server terminated the session.",
            _ => $"Expected iPerf3 state {expected}, received {actual}."
        });
    }

    private static async Task WriteJsonAsync<T>(NetworkStream control, T value, CancellationToken token)
    {
        // Control JSON is framed with a four-byte unsigned length in network byte order.
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        await control.WriteAsync(length, token).ConfigureAwait(false);
        await control.WriteAsync(payload, token).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonAsync(NetworkStream control, CancellationToken token)
    {
        var length = new byte[4];
        await control.ReadExactlyAsync(length, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(length);
        if (size is < 1 or > MaxJsonSize)
            throw new IOException($"Invalid iPerf3 JSON frame length {size}.");

        var payload = new byte[size];
        await control.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(payload);
        }
        catch (JsonException exception)
        {
            throw new IOException("The iPerf3 server returned invalid JSON.", exception);
        }
    }
}
