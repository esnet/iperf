using SharpIperf;

if (args.Length != 2 || !int.TryParse(args[1], out int port))
    throw new ArgumentException("Supply the hostname and port of a running stock iPerf3 server.");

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
