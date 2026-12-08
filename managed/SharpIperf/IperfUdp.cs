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

    internal static async Task<IPEndPoint> AcceptAsync(Socket socket, IPAddress controlAddress, ICollection<IPEndPoint> peers, CancellationToken token)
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

            await socket.SendToAsync(ConnectReply, SocketFlags.None, peer, token).ConfigureAwait(false);
            if (!peers.Contains(peer))
                return peer;
        }
    }

    internal static async Task<IperfMeasurement> TransferAsync(Socket socket, bool receive, long start, int blockSize,
        long rate, bool counters64, CancellationToken token, TransferCounter? counter = null, IPEndPoint? destination = null)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        // The 32-bit and 64-bit wire headers carry seconds, microseconds, and the packet sequence.
        var buffer = new byte[receive ? 65536 : blockSize];
        if (!receive)
            Random.Shared.NextBytes(buffer);

        long bytes = 0;
        long packets = 0;
        var receiver = receive ? new Receiver(start, counters64) : null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (receive)
                {
                    int count = await socket.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                    receiver!.Record(buffer, count);
                    bytes = receiver.Bytes;
                }
                else
                {
                    await IperfSocketOptions.PaceAsync(bytes, rate, start, token).ConfigureAwait(false);

                    long ticks = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
                    BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)(ticks / TimeSpan.TicksPerSecond));
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4), (uint)(ticks % TimeSpan.TicksPerSecond / 10));
                    if (counters64)
                        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(8), packets + 1);
                    else
                        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8), (uint)(packets + 1));

                    bytes += destination is null ? await socket.SendAsync(buffer, SocketFlags.None, token).ConfigureAwait(false) :
                        await socket.SendToAsync(buffer, SocketFlags.None, destination, token).ConfigureAwait(false);
                    packets++;
                }
                counter?.Update(bytes);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return new IperfMeasurement(bytes, Stopwatch.GetElapsedTime(start))
        {
            Udp = receiver?.Statistics ?? new IperfUdpStatistics(packets, 0, TimeSpan.Zero)
        };
    }

    // A shared UDP socket routes datagrams by source endpoint on every supported operating system.
    internal static async Task<IperfMeasurement[]> MeasureListenerAsync(Socket socket, IReadOnlyList<IPEndPoint> peers,
        Func<int, bool> sends, long start, int blockSize, long rate, bool counters64,
        TransferCounter[] counters, CancellationToken token)
    {
        var receivers = new Dictionary<IPEndPoint, (Receiver State, int Index)>();
        var senders = new Dictionary<int, Task<IperfMeasurement>>();
        for (int i = 0; i < peers.Count; i++)
        {
            if (sends(i))
                senders.Add(i, TransferAsync(socket, false, start, blockSize, rate, counters64, token, counters[i], peers[i]));
            else
                receivers.Add(peers[i], (new Receiver(start, counters64), i));
        }

        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        try
        {
            while (receivers.Count > 0 && !token.IsCancellationRequested)
            {
                var packet = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false);
                if (receivers.TryGetValue((IPEndPoint)packet.RemoteEndPoint, out var receiver))
                {
                    receiver.State.Record(buffer, packet.ReceivedBytes);
                    counters[receiver.Index].Update(receiver.State.Bytes);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(senders.Values).ConfigureAwait(false);
        }

        var results = new IperfMeasurement[peers.Count];
        var elapsed = Stopwatch.GetElapsedTime(start);
        foreach (var (state, index) in receivers.Values)
            results[index] = new IperfMeasurement(state.Bytes, elapsed) { Udp = state.Statistics };
        foreach (var (index, sender) in senders)
            results[index] = await sender.ConfigureAwait(false);
        return results;
    }

    private sealed class Receiver(long start, bool counters64)
    {
        private readonly long[] recentSequences = new long[4096];
        private long packets;
        private long errors;
        private double jitter;
        private double? previousTransit;

        internal long Bytes { get; private set; }
        internal IperfUdpStatistics Statistics => new(packets, errors, TimeSpan.FromSeconds(jitter));

        internal void Record(byte[] buffer, int count)
        {
            if (count < (counters64 ? 16 : 12))
                return;

            long sequence = counters64 ? BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(8)) :
                BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
            uint microseconds = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4));
            if (sequence <= 0 || microseconds >= 1_000_000)
                return;

            Bytes += count;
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
    }
}
