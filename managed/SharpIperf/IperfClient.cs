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
    /// <summary>Gets the number of concurrent data streams per direction, from 1 to 128.</summary>
    public int ParallelStreams { get; init; } = 1;
    /// <summary>Gets whether the server sends data to the client.</summary>
    public bool Reverse { get; init; }
    /// <summary>Gets whether the client and server transmit simultaneously on separate streams.</summary>
    public bool Bidirectional { get; init; }
    /// <summary>Gets optional credentials and the public key for an authenticated iPerf3 listener.</summary>
    public IperfClientAuthentication? Authentication { get; init; }
    /// <summary>Gets whether the test uses UDP data traffic with a TCP control connection.</summary>
    public bool Udp { get; init; }
    /// <summary>Gets whether the test uses native SCTP data sockets with TCP for control.</summary>
    public bool Sctp { get; init; }
    /// <summary>Gets the SCTP block length in bytes. The default is 64 KiB.</summary>
    public int SctpBlockSize { get; init; } = IperfSctp.DefaultBlockSize;
    /// <summary>Gets UDP target bits per second per stream. The default is one megabit per second.</summary>
    public long UdpBitsPerSecond { get; init; } = IperfUdp.DefaultRate;
    /// <summary>Gets UDP payload length including the iPerf3 header. The default is 1200 bytes.</summary>
    public int UdpDatagramSize { get; init; } = IperfUdp.DatagramSize;
    /// <summary>Gets the exact payload target across streams for a TCP test when set.</summary>
    public long? TransferBytes { get; init; }
    /// <summary>Gets the target TCP bit rate per sending stream. Zero leaves TCP unpaced.</summary>
    public long TcpBitsPerSecond { get; init; }
    /// <summary>Gets the TCP transfer block length in bytes.</summary>
    public int TcpBlockSize { get; init; } = DefaultBlockSize;
    /// <summary>Gets the send socket buffer requested on the local data sockets. Zero uses the OS default.</summary>
    public int SendBufferSize { get; init; }
    /// <summary>Gets the receive socket buffer requested on the local data sockets. Zero uses the OS default.</summary>
    public int ReceiveBufferSize { get; init; }
    /// <summary>Gets the iPerf3 symmetric socket buffer request. Zero leaves peer buffers unchanged.</summary>
    public int SocketWindowBytes { get; init; }
    /// <summary>Gets whole seconds of TCP warm-up excluded from reporting.</summary>
    public int OmitSeconds { get; init; }
    /// <summary>Gets the local address used for the control and data connections.</summary>
    public IPAddress? LocalAddress { get; init; }
    /// <summary>Gets the Linux interface name used for the control and data connections.</summary>
    public string? LocalInterface { get; init; }
    /// <summary>Gets the maximum time allowed for negotiation and opening data sockets.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Gets an optional deadline for the entire session, including negotiation.</summary>
    public TimeSpan? SessionTimeout { get; init; }
    /// <summary>Gets the DSCP codepoint from 0 to 63 for data sockets.</summary>
    public int? Dscp { get; init; }
    /// <summary>Gets the TCP MSS requested on local Linux data sockets and from the peer.</summary>
    public int? TcpMaximumSegmentSize { get; init; }
    /// <summary>Gets whether full TCP blocks use a reusable file and Linux sendfile.</summary>
    public bool UseZeroCopy { get; init; }
    /// <summary>Gets the observer for periodic locally measured transfer intervals.</summary>
    public IProgress<IperfInterval>? Progress { get; init; }
    /// <summary>Gets the period between live interval reports.</summary>
    public TimeSpan ReportInterval { get; init; } = TimeSpan.FromSeconds(1);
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
    /// <summary>Gets TCP retransmissions when the sending endpoint supplied a counter.</summary>
    public long? TcpRetransmissions { get; init; }
    /// <summary>Gets Windows TCP sender retransmissions in bytes when available.</summary>
    public long? TcpRetransmittedBytes { get; init; }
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
    /// <summary>Gets process CPU utilization at the client during the transfer.</summary>
    public IperfCpuUsage? LocalCpu { get; init; }
    /// <summary>Gets the server-reported process CPU utilization when supplied.</summary>
    public IperfCpuUsage? RemoteCpu { get; init; }
    /// <summary>Gets whether both directions were measured simultaneously.</summary>
    public bool Bidirectional { get; init; }
}

/// <summary>Runs managed TCP, UDP, and SCTP throughput tests against iPerf3 servers.</summary>
public static class IperfClient
{
    /// <summary>Runs a throughput test and exchanges measurements with the server.</summary>
    /// <param name="options">The server endpoint and test settings.</param>
    /// <param name="cancellationToken">A token that cancels the session and closes its sockets.</param>
    /// <returns>The aggregate and per-stream results reported by both endpoints.</returns>
    /// <exception cref="IOException">The connection closed or the server rejected or violated the protocol.</exception>
    /// <exception cref="SocketException">A socket connection could not be established.</exception>
    /// <exception cref="TimeoutException">Connection setup or the configured session deadline expired.</exception>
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

        if (options.Sctp)
        {
            if (options.Udp || options.TransferBytes.HasValue || options.TcpMaximumSegmentSize.HasValue ||
                options.UseZeroCopy || options.TcpBitsPerSecond != 0)
                throw new ArgumentException("SCTP uses timed tests and separate transport settings.", nameof(options));
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("SCTP data sockets require an SCTP-enabled Linux kernel.");
            ArgumentOutOfRangeException.ThrowIfLessThan(options.SctpBlockSize, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.SctpBlockSize, IperfSocketOptions.MaxTcpBlockSize);
        }

        if (options.Udp)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(options.UdpDatagramSize, 16);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.UdpDatagramSize, 65507);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.UdpBitsPerSecond, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.UdpBitsPerSecond, IperfUdp.MaxRate);
        }

        ValidateTransferOptions(options);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.SessionTimeout ?? TimeSpan.FromSeconds(options.DurationSeconds + options.OmitSeconds + 30));
        try
        {
            return await RunSessionAsync(options, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The iPerf3 session exceeded its time limit.", exception);
        }
    }

    private static void ValidateTransferOptions(IperfOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TcpBlockSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.TcpBlockSize, IperfSocketOptions.MaxTcpBlockSize);
        ArgumentOutOfRangeException.ThrowIfNegative(options.TcpBitsPerSecond);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.TcpBitsPerSecond, IperfSocketOptions.MaxExactJsonInteger);
        ArgumentOutOfRangeException.ThrowIfNegative(options.OmitSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.OmitSeconds, 60);
        if (options.SendBufferSize is < 0 or > IperfSocketOptions.MaxBufferSize ||
            options.ReceiveBufferSize is < 0 or > IperfSocketOptions.MaxBufferSize ||
            options.SocketWindowBytes is < 0 or > IperfSocketOptions.MaxBufferSize)
            throw new ArgumentOutOfRangeException(nameof(options), "Socket buffer requests must be between zero and 16 MiB.");
        if (options.Dscp is < 0 or > 63 || options.TcpMaximumSegmentSize is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "DSCP or TCP MSS is outside its valid range.");
        if (options.ConnectTimeout <= TimeSpan.Zero || options.ConnectTimeout > TimeSpan.FromHours(1) ||
            (options.SessionTimeout is { } session && (session <= TimeSpan.Zero || session > TimeSpan.FromHours(24))) ||
            options.ReportInterval < TimeSpan.FromMilliseconds(50) || options.ReportInterval > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid timeout or report interval.");
        if (options.LocalInterface is { } name && (name.Length == 0 || name.Contains('\0')))
            throw new ArgumentException("Specify a nonempty interface name without null characters.", nameof(options));
        if (options.TransferBytes is { } size && (size is <= 0 or > IperfSocketOptions.MaxExactJsonInteger ||
            options.Bidirectional || options.OmitSeconds != 0))
            throw new ArgumentException("Fixed-size tests require one direction and no warm-up.", nameof(options));
        if (options.Udp && (options.TransferBytes.HasValue || options.OmitSeconds != 0 ||
            options.TcpMaximumSegmentSize.HasValue || options.TcpBitsPerSecond != 0 || options.UseZeroCopy))
            throw new ArgumentException("Fixed size, warm-up, TCP MSS, TCP limiting, and zero-copy are TCP options.", nameof(options));
        if (options.UseZeroCopy && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Zero-copy TCP sending is currently supported on Linux.");
    }

    private static async Task<IperfResult> RunSessionAsync(IperfOptions options, CancellationToken token)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(options.ConnectTimeout);
        try
        {
            return await RunSessionCoreAsync(options, setup, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested && setup.IsCancellationRequested)
        {
            throw new TimeoutException("The iPerf3 connection setup timed out.", exception);
        }
    }

    private static async Task<IperfResult> RunSessionCoreAsync(IperfOptions options, CancellationTokenSource setup, CancellationToken token)
    {
        var connectToken = setup.Token;
        using var payload = options.UseZeroCopy && !options.Reverse
            ? await IperfFilePayload.CreateAsync(options.TcpBlockSize, connectToken).ConfigureAwait(false) : null;
        // The control socket and each data socket share a 37-byte, null-terminated cookie.
        var cookie = Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D") + "\0");
        using var controlClient = await ConnectControlAsync(options, cookie, connectToken).ConfigureAwait(false);
        // Keep every data socket on the address selected by the control connection.
        var endpoint = (IPEndPoint)controlClient.Client.RemoteEndPoint!;
        var address = endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address;
        using var control = controlClient.GetStream();

        int blockSize = options.Sctp ? options.SctpBlockSize : options.Udp ? options.UdpDatagramSize : options.TcpBlockSize;
        var parameters = new Dictionary<string, object>
        {
            [options.Sctp ? "sctp" : options.Udp ? "udp" : "tcp"] = true,
            ["time"] = options.TransferBytes.HasValue ? 0 : options.DurationSeconds,
            ["parallel"] = options.ParallelStreams,
            ["len"] = blockSize
        };
        // iPerf3 enables reverse mode when the key is present.
        if (options.Reverse)
            parameters["reverse"] = true;

        if (options.Udp)
        {
            parameters["bandwidth"] = options.UdpBitsPerSecond;
            parameters["udp_counters_64bit"] = 1;
        }

        if (options.TransferBytes is { } bytes)
            parameters["num"] = bytes;
        if (options.OmitSeconds > 0)
            parameters["omit"] = options.OmitSeconds;
        if (options.SocketWindowBytes > 0)
            parameters["window"] = options.SocketWindowBytes;
        if (options.TcpMaximumSegmentSize is { } segmentSize)
            parameters["MSS"] = segmentSize;
        if (options.Dscp is { } dscp)
            parameters["TOS"] = dscp << 2;
        if (!options.Udp && options.TcpBitsPerSecond > 0)
            parameters["bandwidth"] = options.TcpBitsPerSecond;

        if (options.UseZeroCopy)
            parameters["zerocopy"] = 1;
        if (options.Bidirectional)
            parameters["bidirectional"] = true;
        if (options.Authentication is { } auth)
            parameters["authtoken"] = IperfAuthentication.CreateToken(auth);

        await WriteJsonAsync(control, parameters, connectToken).ConfigureAwait(false);
        await ExpectAsync(control, State.CreateStreams, connectToken).ConfigureAwait(false);

        int streamCount = options.ParallelStreams * (options.Bidirectional ? 2 : 1);
        var clients = new List<Socket>(streamCount);
        try
        {
            for (int i = 0; i < streamCount; i++)
            {
                var socket = options.Sctp ? IperfSctp.CreateSocket(address.AddressFamily) : new Socket(address.AddressFamily,
                    options.Udp ? SocketType.Dgram : SocketType.Stream,
                    options.Udp ? ProtocolType.Udp : ProtocolType.Tcp);
                clients.Add(socket);
                IperfSocketOptions.Bind(socket, options.LocalAddress, options.LocalInterface);
                IperfSocketOptions.Configure(socket,
                    options.SendBufferSize > 0 ? options.SendBufferSize : options.SocketWindowBytes,
                    options.ReceiveBufferSize > 0 ? options.ReceiveBufferSize : options.SocketWindowBytes,
                    options.Dscp << 2);
                if (options.TcpMaximumSegmentSize is { } mss)
                    IperfSocketOptions.SetMss(socket, mss);
                if (options.Udp)
                {
                    await IperfUdp.ConnectAsync(socket, new IPEndPoint(address, endpoint.Port), connectToken).ConfigureAwait(false);
                }
                else
                {
                    await socket.ConnectAsync(address, endpoint.Port, connectToken).ConfigureAwait(false);
                    using var stream = new NetworkStream(socket);
                    await stream.WriteAsync(cookie, connectToken).ConfigureAwait(false);
                }
            }

            await ExpectAsync(control, State.Start, connectToken).ConfigureAwait(false);
            await ExpectAsync(control, State.Running, connectToken).ConfigureAwait(false);
            setup.CancelAfter(Timeout.InfiniteTimeSpan);
            var cpuStart = CpuSnapshot.Capture();
            var local = await MeasureAsync(control, clients, options, blockSize, payload, token).ConfigureAwait(false);

            var cpu = cpuStart.Finish();
            await WriteResultsAsync(control, local, !options.Reverse, cpu, token).ConfigureAwait(false);

            using var remoteJson = await ReadJsonAsync(control, token).ConfigureAwait(false);
            var result = ReadResult(remoteJson.RootElement, local, options) with { LocalCpu = cpu, RemoteCpu = IperfCpuUsage.Read(remoteJson.RootElement) };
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

    private static async Task<TcpClient> ConnectControlAsync(IperfOptions options, byte[] cookie, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            var client = options.LocalAddress is { } address ? new TcpClient(address.AddressFamily) : new TcpClient();
            try
            {
                IperfSocketOptions.Bind(client.Client, options.LocalAddress, options.LocalInterface);
                await client.ConnectAsync(options.Host, options.Port, token).ConfigureAwait(false);
                client.NoDelay = true;
                var control = client.GetStream();
                await control.WriteAsync(cookie, token).ConfigureAwait(false);
                await ExpectAsync(control, State.Parameters, token).ConfigureAwait(false);
                return client;
            }
            catch (Exception exception) when (attempt < 3 && IsInitialDisconnect(exception))
            {
                // Stock iPerf3 can reset even an accepted socket while rebinding after the previous test.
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

    private static bool IsInitialDisconnect(Exception exception)
    {
        var socketError = exception as SocketException ?? exception.InnerException as SocketException;
        return exception is EndOfStreamException ||
            socketError?.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset;
    }

    private static async Task<IperfMeasurement[]> MeasureAsync(NetworkStream control, List<Socket> clients,
        IperfOptions options, int blockSize, IperfFilePayload? payload, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
        var start = Stopwatch.GetTimestamp();
        var warmup = TimeSpan.FromSeconds(options.OmitSeconds);
        var duration = Task.Delay(options.TransferBytes.HasValue ? Timeout.InfiniteTimeSpan :
            TimeSpan.FromSeconds(options.DurationSeconds) + warmup, transfer.Token);
        var counters = clients.Select(_ => new TransferCounter()).ToArray();
        using var reports = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reporting = TransferCounter.ReportAsync(options.Progress, options.ReportInterval, warmup, start,
            counters, i => IsReverse(options, i), reports.Token);
        var receiveTarget = options.Reverse && options.TransferBytes is long bytes ? new ReceiveTarget(bytes, receive) : null;
        var transfers = clients.Select((client, i) =>
            options.Udp
                ? IperfUdp.TransferAsync(client, IsReverse(options, i), start, options.UdpDatagramSize,
                    options.UdpBitsPerSecond, true, IsReverse(options, i) ? receive.Token : transfer.Token, counters[i])
                : TransferAsync(client, IsReverse(options, i), start, blockSize,
                    IsReverse(options, i) ? receive.Token : transfer.Token, options.TcpBitsPerSecond,
                    receiveTarget is null ? ShareBytes(options.TransferBytes, i, clients.Count) : null, warmup, counters[i], payload, trackTcp: !options.Sctp, receiveTarget: receiveTarget)).ToArray();
        try
        {
            if (options.TransferBytes is { } target)
            {
                var results = await Task.WhenAll(transfers).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (results.Sum(result => result.Bytes) != target)
                    throw new IOException("A fixed-size transfer ended before its byte target.");
            }
            else
            {
                var ended = await Task.WhenAny(transfers.Cast<Task>().Append(duration)).ConfigureAwait(false);
                await ended.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (ended != duration)
                    throw new IOException("An iPerf3 data connection closed before the test ended.");
            }

            transfer.Cancel();
            // Let pending sends finish before TEST_END asks the server to close its sockets.
            await Task.WhenAll(transfers.Where((_, i) => !IsReverse(options, i))).ConfigureAwait(false);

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
            reports.Cancel();
            // Observe transfers and reports before disposing the session resources.
            await Task.WhenAll(reporting, Task.WhenAll(transfers)).ConfigureAwait(false);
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
                        TcpRetransmittedBytes = !options.Udp && !options.Sctp && stream.TryGetProperty("tcp_retransmitted_bytes", out var octets) &&
                            octets.ValueKind == JsonValueKind.Number && octets.TryGetInt64(out var value) && value >= 0 ? value : null,
                        Udp = options.Udp ? ReadUdpStatistics(stream) : null,
                        TcpRetransmissions = !options.Udp && !options.Sctp && stream.TryGetProperty("retransmits", out var retransmits) &&
                            retransmits.TryGetInt64(out var count) && count >= 0 ? count : null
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
        long? retransmissions = null;
        long? retransmittedBytes = null;
        var duration = TimeSpan.Zero;
        foreach (var measurement in measurements)
        {
            if (measurement.Bytes > long.MaxValue - bytes)
                throw new IOException("The iPerf3 stream byte counts exceed the supported range.");
            bytes += measurement.Bytes;
            if (measurement.Udp is { } stats)
                udp = udp is null ? stats : new IperfUdpStatistics(checked(udp.Packets + stats.Packets),
                    checked(udp.LostPackets + stats.LostPackets), udp.Jitter > stats.Jitter ? udp.Jitter : stats.Jitter);
            if (measurement.TcpRetransmissions is { } count)
                retransmissions = checked((retransmissions ?? 0) + count);
            if (measurement.TcpRetransmittedBytes is { } octets)
                retransmittedBytes = checked((retransmittedBytes ?? 0) + octets);
            if (measurement.Duration > duration)
                duration = measurement.Duration;
        }

        return new IperfMeasurement(bytes, duration) { Udp = udp, TcpRetransmissions = retransmissions, TcpRetransmittedBytes = retransmittedBytes };
    }

}
