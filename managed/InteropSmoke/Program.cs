using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpIperf;

if (args.Length == 2 && args[0] == "--native-tcp")
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var endpoint = new IPEndPoint(IPAddress.Loopback, int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture));
    var listener = IperfServer.ListenAsync(endpoint, deadline.Token);
    try
    {
        foreach (bool reverse in new[] { false, true })
        {
            var result = await IperfClient.RunAsync(new IperfOptions(endpoint.Address.ToString())
            { Port = endpoint.Port, DurationSeconds = 1, Reverse = reverse, ParallelStreams = 2 }, deadline.Token);
            if (result.Sender.Bytes <= 0 || result.Receiver.Bytes <= 0 ||
                (OperatingSystem.IsWindows() && result.Streams.Any(s => !s.Sender.TcpRetransmittedBytes.HasValue)))
                throw new InvalidOperationException("The TCP transfer or native sender counter was unavailable.");
        }
        Console.WriteLine("Native TCP sender measurements passed.");
    }
    finally
    {
        deadline.Cancel();
        await listener;
    }
    return;
}

if (args.Length >= 3 && args[0] is "--sctp-client" or "--sctp-listener")
{
    var address = IPAddress.Parse(args[1]);
    int sctpPort = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
    if (args[0] == "--sctp-client" && args.Length == 3)
        await TestSctpClientAsync(address, sctpPort);
    else if (args[0] == "--sctp-listener" && args.Length == 4)
        await TestSctpListenerAsync(address, sctpPort, args[3]);
    else
        throw new ArgumentException("Supply a bind IP, port, and the stock executable for --sctp-listener.");
    return;
}

if (args.Length is < 2 or > 3 || !int.TryParse(args[1], out int port))
    throw new ArgumentException("Supply a hostname and port. To test the managed listener, supply a bind IP and the stock executable as the third argument.");

if (args.Length == 3)
{
    var address = IPAddress.Parse(args[0]);
    await TestManagedListenerAsync(address, port, args[2]);
    await TestAuthenticatedListenerAsync(address, port, args[2]);
    await AdmissionChecks.RunAsync(address, port);
    return;
}

string? publicKeyPath = Environment.GetEnvironmentVariable("SHARPI_PERF_AUTH_PUBLIC_KEY");
var options = new IperfOptions(args[0]) { Port = port, DurationSeconds = 1 };
if (publicKeyPath is not null)
{
    string publicKey = await File.ReadAllTextAsync(publicKeyPath);
    await ExpectAuthFailureAsync(options);
    await ExpectAuthFailureAsync(options with
    {
        Authentication = new IperfClientAuthentication("qa", "incorrect", publicKey)
    });
    options = options with { Authentication = new IperfClientAuthentication("qa", "local-fixture", publicKey) };
    Console.WriteLine("Stock listener rejected missing and incorrect credentials.");
}
foreach (bool reverse in new[] { false, true })
{
    foreach (int streamCount in new[] { 1, 4 })
    {
        var result = await IperfClient.RunAsync(options with { Reverse = reverse, ParallelStreams = streamCount });
        if (result.LocalCpu is not { Total: >= 0 } || result.RemoteCpu is not { Total: >= 0 } || result.Reverse != reverse || result.Streams.Count != streamCount ||
            result.Streams.Any(stream => stream.Sender.BitsPerSecond <= 0 || stream.Receiver.BitsPerSecond <= 0) ||
            result.Sender.Bytes != result.Streams.Sum(stream => stream.Sender.Bytes) ||
            result.Receiver.Bytes != result.Streams.Sum(stream => stream.Receiver.Bytes) ||
            result.Receiver.Bytes - result.Sender.Bytes > streamCount * 128L * 1024)
            throw new InvalidOperationException($"Inconsistent throughput totals for {streamCount} stream(s): sent {result.Sender.Bytes}, received {result.Receiver.Bytes}.");

        Console.WriteLine($"{(reverse ? "Reverse" : "Forward")}, {streamCount} stream(s): " +
            $"{result.Receiver.BitsPerSecond / 1e9:F3} Gbit/s received");
    }
}

var simultaneous = await IperfClient.RunAsync(options with { Bidirectional = true, ParallelStreams = 2 });
if (!simultaneous.Bidirectional || simultaneous.Streams.Count != 4 ||
    simultaneous.Streams.Count(stream => stream.Reverse) != 2 ||
    simultaneous.Streams.Any(stream => stream.Receiver.BitsPerSecond <= 0))
    throw new InvalidOperationException("The TCP bidirectional test did not report both directions.");
Console.WriteLine("TCP bidirectional verified.");

foreach (bool reverse in new[] { false, true })
{
    var udp = await IperfClient.RunAsync(options with { Udp = true, Reverse = reverse, UdpBitsPerSecond = 2_000_000 });
    if (udp.Sender.Udp is not { Packets: > 0 } || udp.Receiver.Udp is not { Packets: > 0 } ||
        udp.Receiver.BitsPerSecond is < 1_000_000 or > 3_000_000)
        throw new InvalidOperationException("The managed UDP test returned unexpected packet counters or throughput.");
    Console.WriteLine($"UDP {(reverse ? "reverse" : "forward")} verified.");
}

var udpIntervals = new IntervalCollector();
var duplexUdp = await IperfClient.RunAsync(options with
{
    Udp = true,
    Bidirectional = true,
    ParallelStreams = 2,
    Progress = udpIntervals,
    ReportInterval = TimeSpan.FromMilliseconds(150)
});
if (duplexUdp.Streams.Count != 4 || duplexUdp.Streams.Any(s => s.Receiver.Udp is not { Packets: > 0 }) ||
    !udpIntervals.Samples.Any(s => s.Streams.Count == 4 && s.Streams.All(row => row.Measurement.Bytes > 0) &&
        s.Streams.Where(row => row.Receiving).Sum(row => row.Measurement.Bytes) == s.Download.Bytes))
    throw new InvalidOperationException("Missing per-stream bidirectional UDP results.");
Console.WriteLine("Parallel bidirectional UDP and per-stream intervals passed.");

static async Task ExpectAuthFailureAsync(IperfOptions options)
{
    try
    {
        await IperfClient.RunAsync(options);
    }
    catch (IOException exception) when (exception.Message.Contains("server error 142", StringComparison.Ordinal))
    {
        return;
    }
    throw new InvalidOperationException("Expected the stock listener to reject authentication.");
}

await TestTransferOptionsAsync(options);
await TestDeadlinesAsync();

using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
try
{
    await IperfClient.RunAsync(options with { DurationSeconds = 10 }, cancel.Token);
    throw new InvalidOperationException("The test completed despite cancellation.");
}
catch (OperationCanceledException) when (cancel.IsCancellationRequested)
{
    Console.WriteLine("Cancellation verified.");
}

// The stock server can briefly close and recreate its listen socket after an aborted session.
await Task.Delay(TimeSpan.FromMilliseconds(250));
var recovery = await IperfClient.RunAsync(options);
if (recovery.Receiver.BitsPerSecond <= 0)
    throw new InvalidOperationException("A follow-up test failed after cancellation.");

Console.WriteLine("Follow-up session verified.");


static async Task TestTransferOptionsAsync(IperfOptions options)
{
    const long target = 1_572_865;
    foreach (bool reverse in new[] { false, true })
    {
        var fixedSize = await IperfClient.RunAsync(options with
        {
            TransferBytes = target,
            ParallelStreams = 3,
            Reverse = reverse,
            UseZeroCopy = OperatingSystem.IsLinux(),
            TcpBlockSize = 16384
        });
        long localBytes = reverse ? fixedSize.Receiver.Bytes : fixedSize.Sender.Bytes;
        if (localBytes != target || fixedSize.Receiver.Bytes <= 0)
            throw new InvalidOperationException($"Fixed-size TCP transferred unexpected counts: {fixedSize}.");
        Console.WriteLine($"Fixed-size TCP {(reverse ? "reverse" : "forward")} verified.");
    }

    var intervals = new IntervalCollector();
    var paced = await IperfClient.RunAsync(options with
    {
        Reverse = true,
        TcpBitsPerSecond = 8_000_000,
        OmitSeconds = 1,
        TcpBlockSize = 16384,
        SocketWindowBytes = 65536,
        SendBufferSize = 32768,
        ReceiveBufferSize = 65536,
        LocalAddress = IPAddress.Parse(options.Host),
        LocalInterface = OperatingSystem.IsLinux() ? "lo" : null,
        Dscp = OperatingSystem.IsLinux() ? 8 : null,
        TcpMaximumSegmentSize = OperatingSystem.IsLinux() ? 1200 : null,
        Progress = intervals,
        ReportInterval = TimeSpan.FromMilliseconds(200)
    });
    if (paced.Receiver.Duration.TotalSeconds is < 0.8 or > 1.4 ||
        paced.Receiver.BitsPerSecond is < 5_000_000 or > 11_000_000 ||
        !intervals.Samples.TryPeek(out var first) || first.Elapsed < TimeSpan.FromMilliseconds(150) ||
        !intervals.Samples.Any(sample => sample.Download.Bytes > 0) ||
        (OperatingSystem.IsLinux() && !paced.Sender.TcpRetransmissions.HasValue))
        throw new InvalidOperationException($"Paced TCP with warm-up and interval reporting returned {paced}.");

    Console.WriteLine("Pacing, warm-up omission, local bind, buffer/window, block size, and interval reports verified.");
}

static async Task TestDeadlinesAsync()
{
    var silent = new TcpListener(IPAddress.Loopback, 0);
    silent.Start();
    try
    {
        int port = ((IPEndPoint)silent.LocalEndpoint).Port;
        foreach (bool setup in new[] { true, false })
        {
            var options = new IperfOptions("127.0.0.1")
            {
                Port = port,
                ConnectTimeout = setup ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(2),
                SessionTimeout = setup ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(200)
            };
            try
            {
                await IperfClient.RunAsync(options);
                throw new InvalidOperationException("The silent peer should have timed out.");
            }
            catch (TimeoutException exception) when (exception.Message.Contains(setup ? "setup" : "session", StringComparison.Ordinal))
            {
                Console.WriteLine($"{(setup ? "Setup" : "Session")} timeout verified.");
            }
        }
    }
    finally
    {
        silent.Stop();
    }
}

static async Task TestManagedListenerAsync(IPAddress address, int port, string executable)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var intervals = new IntervalCollector();
    var server = IperfServer.ListenConfiguredAsync(new IPEndPoint(address, port), new IperfListenerOptions
    {
        AllowedNetworks = [new System.Net.IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)],
        MaxDataStreams = 4,
        MaxTestSeconds = 3,
        MaxBlockSize = 128 * 1024,
        MaxSocketWindow = 128 * 1024,
        MaxFixedBytes = 2 * 1024 * 1024,
        Progress = intervals,
        SessionTimeout = TimeSpan.FromSeconds(20),
        FixedSizeTimeout = TimeSpan.FromMilliseconds(1),
        ReportInterval = TimeSpan.FromMilliseconds(200)
    }, deadline.Token);
    try
    {
        if (server.IsCompleted)
            await server;

        // Verify a rejected test leaves the listener available for the next valid client.
        using var rejected = await RunStockClientAsync(executable, address, port, ["-u", "-O", "1"], expectSuccess: false, deadline.Token);
        if (!rejected.RootElement.TryGetProperty("error", out _))
            throw new InvalidOperationException("Stock iPerf3 did not report a protocol error for unsupported UDP warm-up.");

        foreach (string[] request in new string[][] { ["-P", "5"], ["--bidir", "-P", "3"], ["-O", "3"],
            ["-l", "256K"], ["-w", "256K"], ["-n", "3M"] })
        {
            using var overLimit = await RunStockClientAsync(executable, address, port, request, false, deadline.Token);
            if (!overLimit.RootElement.TryGetProperty("error", out _))
                throw new InvalidOperationException("The server accepted an over-limit request.");
        }
        foreach (bool reverse in new[] { false, true })
        {
            foreach (int streamCount in new[] { 1, 4 })
            {
                var options = new List<string> { "-P", streamCount.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                if (reverse)
                    options.Add("-R");

                using var json = await RunStockClientAsync(executable, address, port, options, expectSuccess: true, deadline.Token);
                var end = json.RootElement.GetProperty("end");
                var sender = end.GetProperty("sum_sent");
                var receiver = end.GetProperty("sum_received");
                // Cancellation can interrupt one in-flight socket write per stream before the sender counts it.
                long finalWriteAllowance = streamCount * 128L * 1024;
                if (end.GetProperty("streams").GetArrayLength() != streamCount ||
                    sender.GetProperty("bits_per_second").GetDouble() <= 0 ||
                    receiver.GetProperty("bits_per_second").GetDouble() <= 0 ||
                    receiver.GetProperty("bytes").GetInt64() - sender.GetProperty("bytes").GetInt64() > finalWriteAllowance)
                    throw new InvalidOperationException($"Stock iPerf3 reported inconsistent throughput results. Sender {sender}, receiver {receiver}.");

                Console.WriteLine($"Stock client to managed listener, {(reverse ? "reverse" : "forward")}, " +
                    $"{streamCount} stream(s): {receiver.GetProperty("bits_per_second").GetDouble() / 1e9:F3} Gbit/s received");
            }
        }

        foreach (bool reverse in new[] { false, true })
        {
            var options = new List<string> { "-n", "1572864", "-P", "3" };
            if (reverse)
                options.Add("-R");
            if (OperatingSystem.IsLinux())
                options.Add("-Z");
            using var fixedSize = await RunStockClientAsync(executable, address, port, options,
                expectSuccess: true, deadline.Token);
            var end = fixedSize.RootElement.GetProperty("end");
            long bytes = end.GetProperty("sum_received").GetProperty("bytes").GetInt64();
            if (bytes <= 0 || (reverse && bytes != 1_572_864))
                throw new InvalidOperationException($"The stock fixed-size test reported {bytes} bytes.");
        }

        var tunedOptions = new List<string> { "-R", "-b", "8M", "-O", "1", "-l", "16K", "-w", "64K" };
        if (OperatingSystem.IsLinux())
            tunedOptions.AddRange(["--dscp", "8", "-M", "1200"]);
        using var tuned = await RunStockClientAsync(executable, address, port, tunedOptions, true, deadline.Token);
        var tunedEnd = tuned.RootElement.GetProperty("end");
        var tunedReceiver = tunedEnd.GetProperty("sum_received");
        if (tunedReceiver.GetProperty("bits_per_second").GetDouble() is < 5_000_000 or > 11_000_000 ||
            !intervals.Samples.Any(sample => sample.Upload.Bytes > 0))
            throw new InvalidOperationException($"The stock tuned run returned {tunedReceiver}.");
        Console.WriteLine("Stock fixed-size and tuned TCP tests verified.");

        using var bidir = await RunStockClientAsync(executable, address, port, ["--bidir", "-P", "2"],
            expectSuccess: true, deadline.Token);
        var summaries = bidir.RootElement.GetProperty("end");
        if (summaries.GetProperty("sum_received").GetProperty("bits_per_second").GetDouble() <= 0 ||
            summaries.GetProperty("sum_received_bidir_reverse").GetProperty("bits_per_second").GetDouble() <= 0)
            throw new InvalidOperationException("Stock iPerf3 did not report both TCP directions.");
        Console.WriteLine("Stock client TCP bidirectional verified.");
        if (OperatingSystem.IsLinux())
        {
            using var parallelUdp = await RunStockClientAsync(executable, address, port, ["-u", "-b", "2M", "--bidir", "-P", "2"], true, deadline.Token);
            var end = parallelUdp.RootElement.GetProperty("end");
            if (end.GetProperty("sum_received").GetProperty("bytes").GetInt64() <= 0 ||
                end.GetProperty("sum_received_bidir_reverse").GetProperty("bytes").GetInt64() <= 0)
                throw new InvalidOperationException("Missing bidirectional UDP data.");
        }

        foreach (bool reverse in new[] { false, true })
        {
            string[] options = reverse ? ["-u", "-b", "2M", "-R"] : ["-u", "-b", "2M"];
            using var udp = await RunStockClientAsync(executable, address, port, options, expectSuccess: true, deadline.Token);
            var udpResult = udp.RootElement.GetProperty("end").GetProperty("sum_received");
            if (udpResult.GetProperty("packets").GetInt64() <= 0 ||
                udpResult.GetProperty("bits_per_second").GetDouble() is < 1_000_000 or > 3_000_000)
                throw new InvalidOperationException($"Stock UDP counters or throughput were inconsistent. {udpResult}");
            Console.WriteLine($"Stock client UDP {(reverse ? "reverse" : "forward")} verified.");
        }
    }
    finally
    {
        deadline.Cancel();
        await server;
    }
}

static async Task TestAuthenticatedListenerAsync(IPAddress address, int port, string executable)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var rsa = RSA.Create(2048);
    string publicKey = Path.GetTempFileName();
    await File.WriteAllTextAsync(publicKey, rsa.ExportSubjectPublicKeyInfoPem(), deadline.Token);
    var users = new Dictionary<string, string>
    {
        ["qa"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("{qa}local-fixture")))
    };
    var policy = new IperfServerAuthentication(rsa.ExportPkcs8PrivateKeyPem(), users);
    var server = IperfServer.ListenAsync(new IPEndPoint(address, port), policy, deadline.Token);
    try
    {
        if (server.IsCompleted)
            await server;

        string[] auth = ["--username", "qa", "--rsa-public-key-path", publicKey];
        using var missing = await RunStockClientAsync(executable, address, port, [], false, deadline.Token);
        using var rejected = await RunStockClientAsync(executable, address, port, auth, false, deadline.Token, "incorrect");
        using var accepted = await RunStockClientAsync(executable, address, port, auth, true, deadline.Token, "local-fixture");
        if (accepted.RootElement.GetProperty("end").GetProperty("sum_received").GetProperty("bytes").GetInt64() <= 0)
            throw new InvalidOperationException("The authenticated stock client transferred no data.");
        Console.WriteLine("Managed listener authentication accepted valid credentials and rejected missing or wrong credentials.");
    }
    finally
    {
        deadline.Cancel();
        await server;
        File.Delete(publicKey);
    }
}


static async Task TestSctpClientAsync(IPAddress address, int port)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var options = new IperfOptions(address.ToString())
    {
        Port = port,
        Sctp = true,
        DurationSeconds = 1,
        SctpBlockSize = 32768
    };

    foreach (var (reverse, both, streams) in new[] { (false, false, 1), (true, false, 1), (false, true, 2) })
    {
        var result = await IperfClient.RunAsync(options with
        {
            Reverse = reverse,
            Bidirectional = both,
            ParallelStreams = streams
        }, deadline.Token);
        if (result.Streams.Count != streams * (both ? 2 : 1) ||
            result.Streams.Count(stream => stream.Reverse) != (reverse || both ? streams : 0) ||
            result.Streams.Any(stream => stream.Sender.Bytes <= 0 || stream.Receiver.Bytes <= 0 ||
                stream.Sender.TcpRetransmissions.HasValue || stream.Receiver.TcpRetransmissions.HasValue))
            throw new InvalidOperationException($"Inconsistent managed SCTP results: {result}.");

        Console.WriteLine($"Managed SCTP client to stock listener {address}: " +
            $"{(both ? "parallel bidirectional" : reverse ? "reverse" : "forward")} passed.");
    }
}

static async Task TestSctpListenerAsync(IPAddress address, int port, string executable)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var server = IperfServer.ListenAsync(new IPEndPoint(address, port), deadline.Token);
    try
    {
        if (server.IsCompleted)
            await server;
        foreach (var (reverse, both, streams) in new[] { (false, false, 1), (true, false, 1), (false, true, 2) })
        {
            var options = new List<string> { "--sctp", "-l", "32K", "-P",
                streams.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (reverse)
                options.Add("-R");
            if (both)
                options.Add("--bidir");
            using var json = await RunStockClientAsync(executable, address, port, options, true, deadline.Token);
            var end = json.RootElement.GetProperty("end");
            if (end.GetProperty("streams").GetArrayLength() != streams * (both ? 2 : 1) ||
                end.GetProperty("sum_sent").GetProperty("bytes").GetInt64() <= 0 ||
                end.GetProperty("sum_received").GetProperty("bytes").GetInt64() <= 0 ||
                (both && (end.GetProperty("sum_sent_bidir_reverse").GetProperty("bytes").GetInt64() <= 0 ||
                    end.GetProperty("sum_received_bidir_reverse").GetProperty("bytes").GetInt64() <= 0)))
                throw new InvalidOperationException($"Inconsistent stock SCTP results: {end}.");

            Console.WriteLine($"Stock SCTP client to managed listener {address}: " +
                $"{(both ? "parallel bidirectional" : reverse ? "reverse" : "forward")} passed.");
        }
    }
    finally
    {
        deadline.Cancel();
        await server;
    }
}

static async Task<JsonDocument> RunStockClientAsync(string executable, IPAddress address, int port,
    IEnumerable<string> options, bool expectSuccess, CancellationToken token, string? password = null)
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    var arguments = new[] { "-c", address.ToString(), "-p",
        port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-J" };
    var mode = options.Contains("-n") ? Array.Empty<string>() : new[] { "-t", "1" };
    foreach (string argument in arguments.Concat(mode).Concat(options))
        start.ArgumentList.Add(argument);

    if (password is not null)
        start.Environment["IPERF3_PASSWORD"] = password;

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start stock iPerf3.");
    var output = process.StandardOutput.ReadToEndAsync(token);
    var errors = process.StandardError.ReadToEndAsync(token);
    try
    {
        await process.WaitForExitAsync(token);
    }
    catch (OperationCanceledException)
    {
        if (!process.HasExited)
            process.Kill();
        await process.WaitForExitAsync();
        throw;
    }

    string stdout = await output;
    string stderr = await errors;
    if ((process.ExitCode == 0) != expectSuccess)
        throw new InvalidOperationException($"Unexpected stock iPerf3 exit code {process.ExitCode}. {stderr}\n{stdout}");

    return JsonDocument.Parse(stdout);
}


sealed class IntervalCollector : IProgress<IperfInterval>
{
    public ConcurrentQueue<IperfInterval> Samples { get; } = new();

    public void Report(IperfInterval value) => Samples.Enqueue(value);
}
