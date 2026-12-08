using System.Security.Cryptography;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using static SharpIperf.IperfProtocol;

namespace SharpIperf;

/// <summary>Hosts TCP, UDP, and SCTP throughput tests for iPerf3 clients.</summary>
public static class IperfServer
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Listens for timed iPerf3 tests and serves one session at a time.</summary>
    /// <param name="endpoint">The local address and port to bind. Use port 5201 for the iPerf3 default.</param>
    /// <param name="cancellationToken">Stops the listener and closes active connections.</param>
    /// <returns>A task that completes when the listener stops.</returns>
    /// <exception cref="SocketException">The endpoint could not be bound or the listener failed.</exception>
    /// <remarks>Use a loopback endpoint for local tests. An address reachable from other machines allows
    /// clients on that network to run throughput tests without authentication.</remarks>
    public static Task ListenAsync(IPEndPoint endpoint, CancellationToken cancellationToken = default) =>
        ListenConfiguredAsync(endpoint, new IperfListenerOptions(), cancellationToken);

    /// <summary>Listens for authenticated timed iPerf3 tests.</summary>
    /// <param name="endpoint">The local address and port to bind.</param>
    /// <param name="authentication">The private key and authorized user hashes.</param>
    /// <param name="cancellationToken">Stops the listener and closes active connections.</param>
    /// <returns>A task that completes when the listener stops.</returns>
    public static Task ListenAsync(IPEndPoint endpoint, IperfServerAuthentication authentication,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authentication);
        return ListenConfiguredAsync(endpoint, new IperfListenerOptions { Authentication = authentication }, cancellationToken);
    }

    /// <summary>Listens using configurable per-session limits, authentication, and interval reporting.</summary>
    /// <param name="endpoint">The local address and port to bind.</param>
    /// <param name="options">The listener settings.</param>
    /// <param name="cancellationToken">Stops the listener and closes active sockets.</param>
    /// <returns>A task that completes when the listener stops.</returns>
    public static async Task ListenConfiguredAsync(IPEndPoint endpoint, IperfListenerOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(options);
        if (options.ConnectTimeout <= TimeSpan.Zero || options.ConnectTimeout > TimeSpan.FromHours(1) ||
            options.FixedSizeTimeout <= TimeSpan.Zero || options.FixedSizeTimeout > TimeSpan.FromHours(24) ||
            (options.SessionTimeout is { } session && (session <= TimeSpan.Zero || session > TimeSpan.FromHours(24))) ||
            options.ReportInterval < TimeSpan.FromMilliseconds(50) || options.ReportInterval > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid timeout or report interval.");
        if (options.LocalInterface is { } name && (name.Length == 0 || name.Contains('\0')))
            throw new ArgumentException("Specify a nonempty interface name without null characters.", nameof(options));
        var admission = new IperfAdmission(options);
        var authentication = options.Authentication;
        using var privateKey = authentication is null ? null : RSA.Create();
        privateKey?.ImportFromPem(authentication!.PrivateKeyPem);
        var listener = new TcpListener(endpoint);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            IperfSocketOptions.Bind(listener.Server, null, options.LocalInterface);
            listener.Start();
            while (!cancellationToken.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!admission.Allows(((IPEndPoint)client.Client.RemoteEndPoint!).Address))
                        continue;
                    await ServeSessionAsync(listener, client, options, admission, privateKey, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or PlatformNotSupportedException)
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

    private static async Task ServeSessionAsync(TcpListener listener, TcpClient client,
        IperfListenerOptions options, IperfAdmission admission, RSA? privateKey, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (options.SessionTimeout is { } sessionTimeout)
            deadline.CancelAfter(sessionTimeout);
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        phase.CancelAfter(options.ConnectTimeout);
        client.NoDelay = true;
        var peer = (IPEndPoint)client.Client.RemoteEndPoint!;
        using var control = client.GetStream();
        var cookie = new byte[CookieSize];
        await control.ReadExactlyAsync(cookie, phase.Token).ConfigureAwait(false);
        if (cookie[^1] != 0)
            return;

        await WriteStateAsync(control, State.Parameters, phase.Token).ConfigureAwait(false);
        using var json = await ReadJsonAsync(control, phase.Token).ConfigureAwait(false);
        if (options.Authentication is { } authentication && !admission.Authorize(peer.Address, json.RootElement, authentication, privateKey!))
        {
            await WriteServerErrorAsync(control, 142, phase.Token).ConfigureAwait(false);
            return;
        }

        var settings = ReadSettings(json.RootElement);
        if (settings is null)
        {
            await WriteServerErrorAsync(control, 13, phase.Token).ConfigureAwait(false);
            return;
        }

        int streamCount = settings.Streams * (settings.Bidirectional ? 2 : 1);
        if (streamCount > options.MaxDataStreams || settings.DurationSeconds + settings.OmitSeconds > options.MaxTestSeconds ||
            settings.Bytes > options.MaxFixedBytes || settings.BlockSize > options.MaxBlockSize || settings.Window > options.MaxSocketWindow)
        {
            await WriteServerErrorAsync(control, 13, phase.Token).ConfigureAwait(false);
            return;
        }
        using var sctpListener = settings.Sctp ? OpenSctpListener(client, settings, options) : null;
        if (settings.Sctp && sctpListener is null)
        {
            await WriteServerErrorAsync(control, 18, phase.Token).ConfigureAwait(false);
            return;
        }

        var data = new List<Socket>(streamCount);
        var peers = new List<IPEndPoint>();
        bool overrideMss = false;
        try
        {
            if (settings.Udp)
            {
                var local = (IPEndPoint)client.Client.LocalEndPoint!;
                var socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                data.Add(socket);
                IperfSocketOptions.Bind(socket, null, options.LocalInterface);
                IperfSocketOptions.Configure(socket, settings.Window, settings.Window, settings.TypeOfService);
                socket.Bind(local);
                await WriteStateAsync(control, State.CreateStreams, phase.Token).ConfigureAwait(false);
                while (peers.Count < streamCount)
                    peers.Add(await IperfUdp.AcceptAsync(socket, peer.Address, peers, phase.Token).ConfigureAwait(false));
            }
            else
            {
                if (settings.Mss > 0)
                {
                    IperfSocketOptions.SetMss(listener.Server, settings.Mss);
                    overrideMss = true;
                }
                await WriteStateAsync(control, State.CreateStreams, phase.Token).ConfigureAwait(false);
                while (data.Count < streamCount)
                {
                    var stream = await AcceptStreamAsync(sctpListener ?? listener.Server, peer.Address, cookie, settings.NoDelay, settings.Sctp, phase.Token)
                        .ConfigureAwait(false);
                    data.Add(stream);
                    IperfSocketOptions.Configure(stream, settings.Window, settings.Window, settings.TypeOfService);
                }
            }

            if (settings.Bytes > 0)
                phase.CancelAfter(options.SessionTimeout.HasValue ? Timeout.InfiniteTimeSpan : options.FixedSizeTimeout);
            else
                phase.CancelAfter(TimeSpan.FromSeconds(settings.DurationSeconds + settings.OmitSeconds) + HandshakeTimeout);
            using var payload = settings.ZeroCopy && (settings.Reverse || settings.Bidirectional)
                ? await IperfFilePayload.CreateAsync(settings.BlockSize, phase.Token).ConfigureAwait(false) : null;
            await WriteStateAsync(control, State.Start, phase.Token).ConfigureAwait(false);
            await WriteStateAsync(control, State.Running, phase.Token).ConfigureAwait(false);
            var cpuStart = CpuSnapshot.Capture();
            var measurements = await MeasureAsync(control, data, peers, settings, options, payload, phase.Token).ConfigureAwait(false);
            var cpu = cpuStart.Finish();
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
            await WriteResultsAsync(control, measurements, settings.Reverse || settings.Bidirectional, cpu, phase.Token).ConfigureAwait(false);
            await WriteStateAsync(control, State.DisplayResults, phase.Token).ConfigureAwait(false);
            await ExpectAsync(control, State.Done, phase.Token).ConfigureAwait(false);
        }
        finally
        {
            if (overrideMss)
                IperfSocketOptions.SetMss(listener.Server, 0);
            foreach (var stream in data)
                stream.Dispose();
        }
    }

    private static Socket? OpenSctpListener(TcpClient control, TestSettings settings, IperfListenerOptions options)
    {
        try
        {
            var local = (IPEndPoint)control.Client.LocalEndPoint!;
            return IperfSctp.Listen(local, options.LocalInterface, settings.Window);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ProtocolNotSupported or
            SocketError.SocketNotSupported or SocketError.OperationNotSupported)
        {
            return null;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static async Task<Socket> AcceptStreamAsync(Socket listener, IPAddress address, byte[] cookie,
        bool noDelay, bool sctp, CancellationToken token)
    {
        while (true)
        {
            var stream = await listener.AcceptAsync(token).ConfigureAwait(false);
            try
            {
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                var endpoint = (IPEndPoint)stream.RemoteEndPoint!;
                var candidate = new byte[CookieSize];
                using var network = new NetworkStream(stream);
                if (endpoint.Address.Equals(address))
                {
                    await network.ReadExactlyAsync(candidate, readDeadline.Token).ConfigureAwait(false);
                    if (candidate.AsSpan().SequenceEqual(cookie))
                    {
                        if (sctp)
                        {
                            if (noDelay)
                                IperfSctp.SetNoDelay(stream);
                        }
                        else
                        {
                            stream.NoDelay = noDelay;
                        }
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

    private static async Task<IperfMeasurement[]?> MeasureAsync(NetworkStream control, List<Socket> data, List<IPEndPoint> peers,
        TestSettings settings, IperfListenerOptions options, IperfFilePayload? payload, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        long start = Stopwatch.GetTimestamp();
        var warmup = TimeSpan.FromSeconds(settings.OmitSeconds);
        var counters = Enumerable.Range(0, settings.Udp ? peers.Count : data.Count).Select(_ => new TransferCounter()).ToArray();
        var reporting = TransferCounter.ReportAsync(options.Progress, options.ReportInterval, warmup, start,
            counters, i => !settings.Sends(i), transfer.Token);
        var measurements = settings.Udp
            ? IperfUdp.MeasureListenerAsync(data[0], peers, settings.Sends, start, settings.BlockSize, settings.Rate,
                settings.Counters64, counters, transfer.Token)
            : Task.WhenAll(data.Select((stream, i) => TransferAsync(stream, !settings.Sends(i), start, settings.BlockSize,
                transfer.Token, settings.Rate, settings.Sends(i) && settings.Bytes > 0 ? ShareBytes(settings.Bytes, i, data.Count) : null,
                warmup, counters[i], payload, trackTcp: !settings.Sctp)));
        State state;
        try
        {
            state = await ReadStateAsync(control, token).ConfigureAwait(false);
        }
        finally
        {
            transfer.Cancel();
            await Task.WhenAll(reporting, measurements).ConfigureAwait(false);
        }

        if (state == State.ClientTerminated)
            return null;
        if (state != State.End)
            throw new IOException($"Expected iPerf3 state {State.End}, received {state}.");

        // Cancel pending I/O first, then send FIN on reverse streams before the result exchange.
        for (int i = 0; i < data.Count; i++)
            if (!settings.Udp && settings.Sends(i))
                data[i].Shutdown(SocketShutdown.Send);

        return await measurements.ConfigureAwait(false);
    }

    private static TestSettings? ReadSettings(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            return null;
        bool udp = Enabled(json, "udp");
        bool sctp = Enabled(json, "sctp");
        bool tcp = Enabled(json, "tcp");
        if ((udp ? 1 : 0) + (sctp ? 1 : 0) + (tcp ? 1 : 0) != 1 ||
            Enabled(json, "mptcp") ||
            Nonzero(json, "blockcount") ||
            Nonzero(json, "flowlabel") || Nonzero(json, "get_server_output") ||
            json.TryGetProperty("server_affinity", out _) || json.TryGetProperty("congestion", out _))
            return null;

        bool reverse = Enabled(json, "reverse");
        bool bidirectional = Enabled(json, "bidirectional");
        if ((reverse && bidirectional) || Nonzero(json, "fqrate"))
            return null;

        int duration = ReadInt(json, "time", 10);
        int streams = ReadInt(json, "parallel", 1);
        int blockSize = ReadInt(json, "len", sctp ? IperfSctp.DefaultBlockSize : udp ? IperfUdp.DatagramSize : DefaultBlockSize);
        int omit = ReadInt(json, "omit", 0);
        int window = ReadInt(json, "window", 0);
        int mss = ReadInt(json, "MSS", 0);
        int tos = ReadInt(json, "TOS", 0);
        long bytes = ReadLong(json, "num", 0);
        bool zeroCopy = Nonzero(json, "zerocopy");
        bool counters64 = Nonzero(json, "udp_counters_64bit");
        long rate = ReadLong(json, "bandwidth", udp ? IperfUdp.DefaultRate : 0);
        if (duration is < 0 or > 3600 || (duration == 0 && bytes == 0) ||
            streams is < 1 or > 128 || blockSize <= 0 ||
            blockSize > (udp ? 65507 : IperfSocketOptions.MaxTcpBlockSize) ||
            omit is < 0 or > 60 || window is < 0 or > IperfSocketOptions.MaxBufferSize ||
            mss is < 0 or > 65535 || (mss > 0 && !OperatingSystem.IsLinux()) || tos is < 0 or > 255 ||
            bytes is < 0 or > IperfSocketOptions.MaxExactJsonInteger || rate is < 0 or > IperfSocketOptions.MaxExactJsonInteger ||
            (bytes > 0 && (bidirectional || omit > 0)) ||
            (sctp && (bytes > 0 || mss > 0 || zeroCopy)) ||
            (zeroCopy && (udp || ((reverse || bidirectional) && !OperatingSystem.IsLinux()))) ||
            (udp && (blockSize < (counters64 ? 16 : 12) ||
                rate == 0 || rate > IperfUdp.MaxRate || omit > 0 || bytes > 0 || mss > 0)))
            return null;

        return new TestSettings(duration, streams, blockSize, reverse, bidirectional, Enabled(json, "nodelay"),
            udp, counters64, rate, bytes, omit, window, mss, tos == 0 ? null : tos, zeroCopy, sctp);
    }

    private static int ReadInt(JsonElement json, string key, int fallback) =>
        !json.TryGetProperty(key, out var value) ? fallback :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : -1;

    private static long ReadLong(JsonElement json, string key, long fallback) =>
        !json.TryGetProperty(key, out var value) ? fallback :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : -1;

    private static bool Enabled(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool Nonzero(JsonElement json, string key) => ReadInt(json, key, 0) != 0;

    private sealed record TestSettings(int DurationSeconds, int Streams, int BlockSize, bool Reverse, bool Bidirectional, bool NoDelay,
        bool Udp, bool Counters64, long Rate, long Bytes, int OmitSeconds, int Window, int Mss, int? TypeOfService, bool ZeroCopy, bool Sctp)
    {
        internal bool Sends(int index) => Reverse || (Bidirectional && index >= Streams);
    }
}
