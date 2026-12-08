using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace SharpIperf;

internal static class IperfProtocol
{
    internal const int DefaultBlockSize = 128 * 1024;
    internal const int CookieSize = 37;
    private const int MaxJsonSize = 1024 * 1024;

    internal enum State : byte
    {
        Start = 1,
        Running = 2,
        End = 4,
        Parameters = 9,
        CreateStreams = 10,
        ServerTerminated = 11,
        ClientTerminated = 12,
        ExchangeResults = 13,
        DisplayResults = 14,
        Done = 16,
        AccessDenied = 255,
        ServerError = 254
    }

    internal static async Task<State> ReadStateAsync(NetworkStream control, CancellationToken token)
    {
        var state = new byte[1];
        await control.ReadExactlyAsync(state, token).ConfigureAwait(false);
        return (State)state[0];
    }

    internal static ValueTask WriteStateAsync(NetworkStream control, State state, CancellationToken token) =>
        control.WriteAsync(new byte[] { (byte)state }, token);

    internal static ValueTask WriteServerErrorAsync(NetworkStream control, int errorCode, CancellationToken token)
    {
        // The upstream client reads two network-order integers after SERVER_ERROR.
        var error = new byte[9];
        error[0] = (byte)State.ServerError;
        BinaryPrimitives.WriteInt32BigEndian(error.AsSpan(1), errorCode);
        return control.WriteAsync(error, token);
    }

    internal static Task WriteResultsAsync(NetworkStream control, IperfMeasurement[] measurements, bool sender, IperfCpuUsage cpu,
        CancellationToken token) =>
        WriteJsonAsync(control, new
        {
            cpu_util_total = cpu.Total,
            cpu_util_user = cpu.User,
            cpu_util_system = cpu.System,
            sender_has_retransmits = sender ? (measurements.Any(m => m.TcpRetransmissions.HasValue) ? 1 : 0) : -1,
            streams = measurements.Select((measurement, i) => new
            {
                id = StreamId(i),
                bytes = measurement.Bytes,
                retransmits = measurement.TcpRetransmissions ?? -1,
                tcp_retransmitted_bytes = measurement.TcpRetransmittedBytes,
                jitter = measurement.Udp?.Jitter.TotalSeconds ?? 0,
                errors = measurement.Udp?.LostPackets ?? 0,
                packets = measurement.Udp?.Packets ?? 0,
                start_time = 0,
                end_time = measurement.Duration.TotalSeconds
            })
        }, token);

    internal static async Task<IperfMeasurement> TransferAsync(Socket socket, bool receive, long start, int blockSize,
        CancellationToken token, long rate = 0, long? byteLimit = null, TimeSpan warmup = default,
        TransferCounter? counter = null, IperfFilePayload? filePayload = null, bool trackTcp = true, ReceiveTarget? receiveTarget = null)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        // Retain one pooled buffer per stream and reuse it for the entire test.
        byte[] rented = ArrayPool<byte>.Shared.Rent(blockSize);
        var buffer = rented.AsMemory(0, blockSize);
        // Bound the initial burst for a low configured rate to roughly one tenth of a second.
        int chunkSize = !receive && rate > 0 ? (int)Math.Min(blockSize, Math.Max(1, rate / 80)) : blockSize;
        long total = 0;
        long measured = 0;
        uint? baseline = !trackTcp || receive || warmup > TimeSpan.Zero ? null : IperfSocketOptions.Retransmits(socket);
        bool omitBaselinePending = trackTcp && !receive && warmup > TimeSpan.Zero;
        try
        {
            if (!receive)
                Random.Shared.NextBytes(buffer.Span);
            while (!token.IsCancellationRequested && (!byteLimit.HasValue || total < byteLimit.Value))
            {
                if (!receive)
                    await IperfSocketOptions.PaceAsync(total, rate, start, token).ConfigureAwait(false);

                int size = byteLimit is { } limit ? (int)Math.Min(chunkSize, limit - total) : chunkSize;
                var slice = buffer[..size];
                int count;
                if (!receive && filePayload is not null && size == blockSize)
                {
                    // A full block can be sent directly from the reusable file. A short final block uses the buffer.
                    await socket.SendFileAsync(filePayload.Path, token).ConfigureAwait(false);
                    count = size;
                }
                else
                {
                    count = receive
                        ? await socket.ReceiveAsync(slice, SocketFlags.None, token).ConfigureAwait(false)
                        : await socket.SendAsync(slice, SocketFlags.None, token).ConfigureAwait(false);
                }
                if (count == 0)
                    break;

                if (receiveTarget is not null)
                    count = receiveTarget.Credit(count);
                total += count;
                if (Stopwatch.GetElapsedTime(start) >= warmup)
                {
                    if (omitBaselinePending)
                    {
                        baseline = IperfSocketOptions.Retransmits(socket);
                        omitBaselinePending = false;
                    }
                    measured += count;
                    counter?.Update(measured);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        uint? final = baseline.HasValue ? IperfSocketOptions.Retransmits(socket) : null;
        return new IperfMeasurement(measured, elapsed > warmup ? elapsed - warmup : TimeSpan.Zero)
        {
            TcpRetransmissions = OperatingSystem.IsLinux() && final >= baseline ? final - baseline : null,
            TcpRetransmittedBytes = OperatingSystem.IsWindows() && final >= baseline ? final - baseline : null
        };
    }

    // A reverse stock sender can divide its payload unevenly among the connections.
    internal sealed class ReceiveTarget(long target, CancellationTokenSource completed)
    {
        private long remaining = target;

        internal int Credit(int count)
        {
            lock (this)
            {
                int credited = (int)Math.Min(count, remaining);
                remaining -= credited;
                if (credited > 0 && remaining == 0)
                    completed.Cancel();
                return credited;
            }
        }
    }

    internal static long? ShareBytes(long? total, int index, int streams) =>
        total is { } bytes ? bytes / streams + (index < bytes % streams ? 1 : 0) : null;

    // Stock iPerf3 assigns IDs 1, 3, 4, ... in connection order.
    internal static int StreamId(int index) => index == 0 ? 1 : index + 2;

    internal static async Task ExpectAsync(NetworkStream control, State expected, CancellationToken token)
    {
        var actual = await ReadStateAsync(control, token).ConfigureAwait(false);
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

    internal static async Task WriteJsonAsync<T>(NetworkStream control, T value, CancellationToken token)
    {
        // Control JSON is framed with a four-byte unsigned length in network byte order.
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
        await control.WriteAsync(length, token).ConfigureAwait(false);
        await control.WriteAsync(payload, token).ConfigureAwait(false);
    }

    internal static async Task<JsonDocument> ReadJsonAsync(NetworkStream control, CancellationToken token)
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
