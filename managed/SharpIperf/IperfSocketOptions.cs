using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SharpIperf;

internal static class IperfSocketOptions
{
    internal const int MaxTcpBlockSize = 1024 * 1024;
    internal const int MaxBufferSize = 16 * 1024 * 1024;
    internal const long MaxExactJsonInteger = 9_007_199_254_740_991;

    internal static void Configure(Socket socket, int sendBuffer, int receiveBuffer, int? typeOfService)
    {
        if (sendBuffer > 0)
            socket.SendBufferSize = sendBuffer;
        if (receiveBuffer > 0)
            socket.ReceiveBufferSize = receiveBuffer;
        if (typeOfService is not { } trafficClass)
            return;

        if (socket.AddressFamily == AddressFamily.InterNetwork)
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, trafficClass);
        }
        else
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Setting IPv6 traffic class is currently supported on Linux.");
            socket.SetRawSocketOption(41, 67, BitConverter.GetBytes(trafficClass)); // IPPROTO_IPV6, IPV6_TCLASS
        }
    }

    internal static void Bind(Socket socket, IPAddress? localAddress, string? localInterface)
    {
        if (localInterface is not null)
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Binding by interface name is currently supported on Linux.");
            socket.SetRawSocketOption(1, 25, System.Text.Encoding.UTF8.GetBytes(localInterface + "\0")); // SOL_SOCKET, SO_BINDTODEVICE
        }
        if (localAddress is not null)
            socket.Bind(new IPEndPoint(localAddress, 0));
    }

    internal static void SetMss(Socket socket, int mss)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("TCP MSS configuration is currently supported on Linux.");
        socket.SetRawSocketOption(6, 2, BitConverter.GetBytes(mss)); // IPPROTO_TCP, TCP_MAXSEG
    }

    internal static uint? Retransmits(Socket socket)
    {
        if (OperatingSystem.IsWindows())
        {
            // SIO_TCP_INFO with version zero returns TCP_INFO_v0. BytesRetrans is a ULONG.
            var info = new byte[128];
            try
            {
                int length = socket.IOControl(unchecked((int)0xD8000027), new byte[4], info);
                return length >= 72 ? BitConverter.ToUInt32(info, 68) : null;
            }
            catch (SocketException)
            {
                return null;
            }
        }
        if (!OperatingSystem.IsLinux())
            return null;

        // The Linux tcp_info ABI stores tcpi_total_retrans at byte offset 100.
        Span<byte> data = stackalloc byte[256];
        try
        {
            return socket.GetRawSocketOption(6, 11, data) >= 104 ? BitConverter.ToUInt32(data[100..104]) : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    internal static async ValueTask PaceAsync(long bytes, long rate, long start, CancellationToken token)
    {
        if (rate == 0)
            return;

        double remaining = bytes * 8d / rate - Stopwatch.GetElapsedTime(start).TotalSeconds;
        if (remaining > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, remaining * 1000)), token).ConfigureAwait(false);
    }
}
