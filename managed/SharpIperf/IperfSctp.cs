using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace SharpIperf;

internal static class IperfSctp
{
    internal const int DefaultBlockSize = 64 * 1024;
    private const int IpProtocolSctp = 132;
    private const int SctpNoDelay = 3;
    private const int AfInet = 2;
    private const int AfInet6 = 10;
    private const int SockStream = 1;
    private const int SockCloseOnExec = 0x80000;

    [DllImport("libc", EntryPoint = "socket", SetLastError = true)]
    private static extern int OpenSocket(int domain, int type, int protocol);

    internal static Socket CreateSocket(AddressFamily addressFamily)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("SCTP data sockets require an SCTP-enabled Linux kernel.");

        int domain = addressFamily switch
        {
            AddressFamily.InterNetwork => AfInet,
            AddressFamily.InterNetworkV6 => AfInet6,
            _ => throw new ArgumentOutOfRangeException(nameof(addressFamily))
        };
        // .NET 8's socket constructor does not accept IPPROTO_SCTP. Adopt the Linux
        // descriptor so socket I/O and lifetime still use the managed Socket APIs.
        int descriptor = OpenSocket(domain, SockStream | SockCloseOnExec, IpProtocolSctp);
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            var cause = new Win32Exception(error);
            // Linux EPROTONOSUPPORT, ESOCKTNOSUPPORT, EOPNOTSUPP, and EAFNOSUPPORT.
            if (error is 93 or 94 or 95 or 97)
                throw new PlatformNotSupportedException("The Linux kernel cannot open an SCTP socket for this address family.", cause);

            throw new IOException("Could not open a Linux SCTP socket.", cause);
        }

        var handle = new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            return new Socket(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static Socket Listen(IPEndPoint endpoint, string? localInterface, int window)
    {
        var socket = CreateSocket(endpoint.AddressFamily);
        try
        {
            IperfSocketOptions.Bind(socket, null, localInterface);
            IperfSocketOptions.Configure(socket, window, window, null);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(endpoint);
            socket.Listen(256);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static void SetNoDelay(Socket socket) =>
        socket.SetRawSocketOption(IpProtocolSctp, SctpNoDelay, BitConverter.GetBytes(1));
}
