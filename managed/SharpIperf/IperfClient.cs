using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using static SharpIperf.IperfProtocol;

namespace SharpIperf;

/// <summary>Connection and test settings for an iPerf3 session.</summary>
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
    /// <summary>Gets whether the client and server transmit simultaneously on separate streams.</summary>
    public bool Bidirectional { get; init; }
    /// <summary>Gets optional credentials and the public key for an authenticated iPerf3 listener.</summary>
    public IperfClientAuthentication? Authentication { get; init; }
    /// <summary>Gets whether the test uses UDP data traffic with a TCP control connection.</summary>
    public bool Udp { get; init; }
    /// <summary>Gets UDP target bits per second. The default is one megabit per second.</summary>
    public long UdpBitsPerSecond { get; init; } = IperfUdp.DefaultRate;
    /// <summary>Gets UDP payload length including the iPerf3 header. The default is 1200 bytes.</summary>
    public int UdpDatagramSize { get; init; } = IperfUdp.DatagramSize;
}

/// <summary>Packet counters and interarrival jitter for a UDP stream.</summary>
/// <param name="Packets">Packets sent, or the highest sequence observed by the receiver.</param>
/// <param name="LostPackets">Missing sequence numbers detected by the receiver.</param>
/// <param name="Jitter">The receiver's smoothed packet interarrival variation.</param>
public sealed record IperfUdpStatistics(long Packets, long LostPackets, TimeSpan Jitter);

/// <summary>Transfer counters measured by one endpoint.</summary>
/// <param name="Bytes">The number of payload bytes transferred.</param>
/// <param name="Duration">The measurement interval.</param>
public sealed record IperfMeasurement(long Bytes, TimeSpan Duration)
{
    /// <summary>Gets the average throughput in bits per second.</summary>
    public double BitsPerSecond => Duration > TimeSpan.Zero ? Bytes * 8d / Duration.TotalSeconds : 0;
    /// <summary>Gets packet and jitter counters for UDP measurements.</summary>
    public IperfUdpStatistics? Udp { get; init; }
}

/// <summary>Sender and receiver measurements for one data stream.</summary>
/// <param name="Id">The iPerf3 protocol stream identifier.</param>
/// <param name="Sender">The measurement reported by the transmitting endpoint.</param>
/// <param name="Receiver">The measurement reported by the receiving endpoint.</param>
public sealed record IperfStreamResult(int Id, IperfMeasurement Sender, IperfMeasurement Receiver)
{
    /// <summary>Gets whether this stream transmits from server to client.</summary>
    public bool Reverse { get; init; }
}
/// <summary>The aggregate and per-stream results of a completed test.</summary>
/// <param name="Reverse">Whether the server was the sender.</param>
/// <param name="Sender">Total bytes and the longest measurement interval across the sending streams.</param>
/// <param name="Receiver">Total bytes and the longest measurement interval across the receiving streams.</param>
/// <param name="Streams">The individual stream results in connection order.</param>
public sealed record IperfResult(bool Reverse, IperfMeasurement Sender, IperfMeasurement Receiver,
    IReadOnlyList<IperfStreamResult> Streams)
{
    /// <summary>Gets whether both directions were measured simultaneously.</summary>
    public bool Bidirectional { get; init; }
}

/// <summary>Runs managed TCP and UDP throughput tests against iPerf3 servers.</summary>
public static class IperfClient
{
    /// <summary>Runs a timed TCP or UDP test and exchanges measurements with the server.</summary>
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

        if (options.Reverse && options.Bidirectional)
            throw new ArgumentException("Select reverse or bidirectional mode.", nameof(options));

        if (options.Udp)
        {
            if (options.Bidirectional || options.ParallelStreams != 1)
                throw new ArgumentException("UDP supports one stream in either direction.", nameof(options));
            ArgumentOutOfRangeException.ThrowIfLessThan(options.UdpDatagramSize, 16);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.UdpDatagramSize, 65507);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.UdpBitsPerSecond, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.UdpBitsPerSecond, IperfUdp.MaxRate);
        }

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
            [options.Udp ? "udp" : "tcp"] = true,
            ["time"] = options.DurationSeconds,
            ["parallel"] = options.ParallelStreams,
            ["len"] = options.Udp ? options.UdpDatagramSize : DefaultBlockSize
        };
        // iPerf3 enables reverse mode when the key is present.
        if (options.Reverse)
            parameters["reverse"] = true;

        if (options.Udp)
        {
            parameters["bandwidth"] = options.UdpBitsPerSecond;
            parameters["udp_counters_64bit"] = 1;
        }

        if (options.Bidirectional)
            parameters["bidirectional"] = true;
        if (options.Authentication is { } auth)
            parameters["authtoken"] = IperfAuthentication.CreateToken(auth);

        await WriteJsonAsync(control, parameters, token).ConfigureAwait(false);
        await ExpectAsync(control, State.CreateStreams, token).ConfigureAwait(false);

        int streamCount = options.ParallelStreams * (options.Bidirectional ? 2 : 1);
        var clients = new List<Socket>(streamCount);
        try
        {
            for (int i = 0; i < streamCount; i++)
            {
                var socket = new Socket(address.AddressFamily,
                    options.Udp ? SocketType.Dgram : SocketType.Stream,
                    options.Udp ? ProtocolType.Udp : ProtocolType.Tcp);
                clients.Add(socket);
                if (options.Udp)
                {
                    await IperfUdp.ConnectAsync(socket, new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                }
                else
                {
                    await socket.ConnectAsync(address, endpoint.Port, token).ConfigureAwait(false);
                    using var stream = new NetworkStream(socket);
                    await stream.WriteAsync(cookie, token).ConfigureAwait(false);
                }
            }

            await ExpectAsync(control, State.Start, token).ConfigureAwait(false);
            await ExpectAsync(control, State.Running, token).ConfigureAwait(false);
            var local = await MeasureAsync(control, clients, options, token).ConfigureAwait(false);

            await WriteResultsAsync(control, local, !options.Reverse, token).ConfigureAwait(false);

            using var remoteJson = await ReadJsonAsync(control, token).ConfigureAwait(false);
            var result = ReadResult(remoteJson.RootElement, local, options);
            await ExpectAsync(control, State.DisplayResults, token).ConfigureAwait(false);
            await WriteStateAsync(control, State.Done, token).ConfigureAwait(false);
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

    private static async Task<IperfMeasurement[]> MeasureAsync(NetworkStream control, List<Socket> clients,
        IperfOptions options, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
        var start = Stopwatch.GetTimestamp();
        var duration = Task.Delay(TimeSpan.FromSeconds(options.DurationSeconds), token);
        var transfers = clients.Select((client, i) =>
            options.Udp
                ? IperfUdp.TransferAsync(client, options.Reverse, start, options.UdpDatagramSize,
                    options.UdpBitsPerSecond, true, options.Reverse ? receive.Token : transfer.Token)
                : TransferAsync(client, IsReverse(options, i), start, DefaultBlockSize,
                    IsReverse(options, i) ? receive.Token : transfer.Token)).ToArray();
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
            transfer.Cancel();

            await WriteStateAsync(control, State.End, token).ConfigureAwait(false);
            await ExpectAsync(control, State.ExchangeResults, token).ConfigureAwait(false);
            if (options.Udp)
                receive.Cancel();
            // Stock iPerf3 closes its data sockets at TEST_END. Drain queued reverse payload to EOF.
            await Task.WhenAll(transfers).ConfigureAwait(false);
        }
        finally
        {
            transfer.Cancel();
            receive.Cancel();
            // Observe all transfers before disposing their sockets.
            await Task.WhenAll(transfers).ConfigureAwait(false);
        }

        return await Task.WhenAll(transfers).ConfigureAwait(false);
    }

    private static IperfResult ReadResult(JsonElement json, IperfMeasurement[] local, IperfOptions options)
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
                    !remote.TryAdd(id, new IperfMeasurement(bytes, TimeSpan.FromSeconds(seconds))
                    {
                        Udp = options.Udp ? ReadUdpStatistics(stream) : null
                    }))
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

            bool reverse = IsReverse(options, i);
            streams.Add(reverse
                ? new IperfStreamResult(id, peer, local[i]) { Reverse = true }
                : new IperfStreamResult(id, local[i], peer));
        }

        return new IperfResult(options.Reverse, Aggregate(streams.Select(s => s.Sender)),
            Aggregate(streams.Select(s => s.Receiver)), streams.AsReadOnly())
        { Bidirectional = options.Bidirectional };
    }

    private static IperfUdpStatistics ReadUdpStatistics(JsonElement stream)
    {
        long packets = stream.GetProperty("packets").GetInt64();
        long lost = stream.GetProperty("errors").GetInt64();
        double jitter = stream.GetProperty("jitter").GetDouble();
        if (packets < 0 || lost < 0 || lost > packets || !double.IsFinite(jitter) || jitter < 0 || jitter > 7200)
            throw new IOException("The iPerf3 server returned invalid UDP counters.");

        return new IperfUdpStatistics(packets, lost, TimeSpan.FromSeconds(jitter));
    }

    private static bool IsReverse(IperfOptions options, int index) =>
        options.Reverse || (options.Bidirectional && index >= options.ParallelStreams);

    private static IperfMeasurement Aggregate(IEnumerable<IperfMeasurement> measurements)
    {
        IperfUdpStatistics? udp = null;
        long bytes = 0;
        var duration = TimeSpan.Zero;
        foreach (var measurement in measurements)
        {
            if (measurement.Bytes > long.MaxValue - bytes)
                throw new IOException("The iPerf3 stream byte counts exceed the supported range.");
            bytes += measurement.Bytes;
            udp ??= measurement.Udp;
            if (measurement.Duration > duration)
                duration = measurement.Duration;
        }

        return new IperfMeasurement(bytes, duration) { Udp = udp };
    }

}
