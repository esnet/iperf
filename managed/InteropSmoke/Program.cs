using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SharpIperf;

if (args.Length is < 2 or > 3 || !int.TryParse(args[1], out int port))
    throw new ArgumentException("Supply a hostname and port. To test the managed listener, supply a bind IP and the stock executable as the third argument.");

if (args.Length == 3)
{
    await TestManagedListenerAsync(IPAddress.Parse(args[0]), port, args[2]);
    return;
}

var options = new IperfOptions(args[0]) { Port = port, DurationSeconds = 1 };
foreach (bool reverse in new[] { false, true })
{
    foreach (int streamCount in new[] { 1, 4 })
    {
        var result = await IperfClient.RunAsync(options with { Reverse = reverse, ParallelStreams = streamCount });
        if (result.Reverse != reverse || result.Streams.Count != streamCount ||
            result.Streams.Any(stream => stream.Sender.BitsPerSecond <= 0 || stream.Receiver.BitsPerSecond <= 0) ||
            result.Sender.Bytes != result.Streams.Sum(stream => stream.Sender.Bytes) ||
            result.Receiver.Bytes != result.Streams.Sum(stream => stream.Receiver.Bytes) ||
            result.Receiver.Bytes > result.Sender.Bytes)
            throw new InvalidOperationException("The peer returned inconsistent throughput results.");

        Console.WriteLine($"{(reverse ? "Reverse" : "Forward")}, {streamCount} stream(s): " +
            $"{result.Receiver.BitsPerSecond / 1e9:F3} Gbit/s received");
    }
}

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


static async Task TestManagedListenerAsync(IPAddress address, int port, string executable)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var server = IperfServer.ListenAsync(new IPEndPoint(address, port), deadline.Token);
    try
    {
        if (server.IsCompleted)
            await server;

        // Verify a rejected test leaves the listener available for the next valid client.
        using var rejected = await RunStockClientAsync(executable, address, port, ["-u"], expectSuccess: false, deadline.Token);
        if (!rejected.RootElement.TryGetProperty("error", out _))
            throw new InvalidOperationException("Stock iPerf3 did not report a protocol error for UDP.");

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
    }
    finally
    {
        deadline.Cancel();
        await server;
    }
}

static async Task<JsonDocument> RunStockClientAsync(string executable, IPAddress address, int port,
    IEnumerable<string> options, bool expectSuccess, CancellationToken token)
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    var arguments = new[] { "-c", address.ToString(), "-p",
        port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-t", "1", "-J" };
    foreach (string argument in arguments.Concat(options))
        start.ArgumentList.Add(argument);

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
