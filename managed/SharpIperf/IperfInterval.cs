using System.Diagnostics;

namespace SharpIperf;

/// <summary>Locally observed traffic during a reporting interval.</summary>
/// <param name="Elapsed">Time elapsed since the measured portion of the test began.</param>
/// <param name="Upload">Locally sent payload for the interval.</param>
/// <param name="Download">Locally received payload for the interval.</param>
public sealed record IperfInterval(TimeSpan Elapsed, IperfMeasurement Upload, IperfMeasurement Download)
{
    /// <summary>Gets local interval deltas in wire stream order.</summary>
    public IReadOnlyList<IperfIntervalStream> Streams { get; init; } = [];
}

/// <summary>A single local data stream during a reporting interval.</summary>
/// <param name="Id">The wire stream identifier.</param>
/// <param name="Receiving">Whether the local endpoint is receiving.</param>
/// <param name="Measurement">Bytes and duration during this interval.</param>
public sealed record IperfIntervalStream(int Id, bool Receiving, IperfMeasurement Measurement);

internal sealed class TransferCounter
{
    private long bytes;

    internal long Bytes => Interlocked.Read(ref bytes);

    internal void Update(long value) => Interlocked.Exchange(ref bytes, value);

    internal static async Task ReportAsync(IProgress<IperfInterval>? progress, TimeSpan period, TimeSpan warmup,
        long start, TransferCounter[] counters, Func<int, bool> receives, CancellationToken token)
    {
        if (progress is null)
            return;

        try
        {
            if (warmup > TimeSpan.Zero)
                await Task.Delay(warmup, token).ConfigureAwait(false);

            using var timer = new PeriodicTimer(period);
            var previous = TimeSpan.Zero;
            var last = new long[counters.Length];
            long previousUpload = 0;
            long previousDownload = 0;
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var elapsed = Stopwatch.GetElapsedTime(start) - warmup;
                long upload = 0;
                long download = 0;
                var streams = new IperfIntervalStream[counters.Length];
                for (int index = 0; index < counters.Length; index++)
                {
                    long current = counters[index].Bytes;
                    bool receiving = receives(index);
                    streams[index] = new IperfIntervalStream(IperfProtocol.StreamId(index), receiving,
                        new IperfMeasurement(current - last[index], elapsed - previous));
                    last[index] = current;
                    if (receiving)
                        download += current;
                    else
                        upload += current;
                }
                progress.Report(new IperfInterval(elapsed, new IperfMeasurement(upload - previousUpload, elapsed - previous),
                    new IperfMeasurement(download - previousDownload, elapsed - previous))
                { Streams = Array.AsReadOnly(streams) });
                previousUpload = upload;
                previousDownload = download;
                previous = elapsed;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
