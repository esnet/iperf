using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SharpIperf;

internal static class IperfUdp
{
    internal const int DatagramSize = 1200;
    internal const int DefaultRate = 1_000_000;
    internal const long MaxRate = 10_000_000_000;
    // Upstream sends these four bytes in native order on little- and big-endian hosts.
    private static readonly byte[] ConnectMessage = "9876"u8.ToArray();
    private static readonly byte[] ConnectReply = "6789"u8.ToArray();

    internal static async Task ConnectAsync(Socket socket, IPEndPoint endpoint, CancellationToken token)
    {
        await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
        await socket.SendAsync(ConnectMessage, SocketFlags.None, token).ConfigureAwait(false);
        var reply = new byte[4];
        int size = await socket.ReceiveAsync(reply, SocketFlags.None, token).ConfigureAwait(false);
        if (size != 4 || (!reply.AsSpan().SequenceEqual(ConnectReply) &&
            BinaryPrimitives.ReadInt32LittleEndian(reply) != 987654321 &&
            BinaryPrimitives.ReadInt32BigEndian(reply) != 987654321))
            throw new IOException("Invalid iPerf3 UDP connection reply.");
    }

    internal static async Task AcceptAsync(Socket socket, IPAddress controlAddress, CancellationToken token)
    {
        var buffer = new byte[8];
        EndPoint any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6
            ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (true)
        {
            var incoming = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false);
            var peer = (IPEndPoint)incoming.RemoteEndPoint;
            if (!peer.Address.Equals(controlAddress) || incoming.ReceivedBytes != 4)
                continue;

            if (!buffer.AsSpan(0, 4).SequenceEqual(ConnectMessage) &&
                BinaryPrimitives.ReadInt32LittleEndian(buffer) != 123456789 &&
                BinaryPrimitives.ReadInt32BigEndian(buffer) != 123456789)
                continue;

            await socket.ConnectAsync(peer, token).ConfigureAwait(false);
            await socket.SendAsync(ConnectReply, SocketFlags.None, token).ConfigureAwait(false);
            return;
        }
    }

    internal static async Task<IperfMeasurement> TransferAsync(Socket socket, bool receive, long start, int blockSize,
        long rate, bool counters64, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        // The 32-bit and 64-bit wire headers carry seconds, microseconds, and the packet sequence.
        int headerSize = counters64 ? 16 : 12;
        var buffer = new byte[receive ? 65536 : blockSize];
        if (!receive)
            Random.Shared.NextBytes(buffer);

        long bytes = 0;
        long packets = 0;
        long errors = 0;
        double jitter = 0;
        double? previousTransit = null;
        var recentSequences = new long[4096];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (receive)
                {
                    int count = await socket.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                    if (count < headerSize)
                        continue;

                    long sequence = counters64 ? BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(8)) :
                        BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
                    uint microseconds = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4));
                    if (sequence <= 0 || microseconds >= 1_000_000)
                        continue;

                    bytes += count;
                    int slot = (int)(sequence % recentSequences.Length);
                    if (sequence > packets)
                    {
                        errors += sequence - packets - 1;
                        packets = sequence;
                        recentSequences[slot] = sequence;
                    }
                    else if (packets - sequence < recentSequences.Length && recentSequences[slot] != sequence)
                    {
                        if (errors > 0)
                            errors--;
                        recentSequences[slot] = sequence;
                    }

                    double sent = BinaryPrimitives.ReadUInt32BigEndian(buffer) + microseconds / 1e6;
                    double transit = Stopwatch.GetElapsedTime(start).TotalSeconds - sent;
                    if (previousTransit.HasValue)
                        jitter += (Math.Abs(transit - previousTransit.Value) - jitter) / 16;
                    previousTransit = transit;
                }
                else
                {
                    double scheduled = bytes * 8d / rate;
                    double remaining = scheduled - Stopwatch.GetElapsedTime(start).TotalSeconds;
                    if (remaining > 0)
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, remaining * 1000)), token).ConfigureAwait(false);

                    long ticks = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
                    BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)(ticks / TimeSpan.TicksPerSecond));
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4), (uint)(ticks % TimeSpan.TicksPerSecond / 10));
                    if (counters64)
                        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(8), packets + 1);
                    else
                        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8), (uint)(packets + 1));

                    bytes += await socket.SendAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                    packets++;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return new IperfMeasurement(bytes, Stopwatch.GetElapsedTime(start))
        {
            Udp = new IperfUdpStatistics(packets, errors, TimeSpan.FromSeconds(jitter))
        };
    }
}
