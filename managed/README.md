# SharpIperf

SharpIperf provides a .NET 8 client and listener for stock iPerf3. TCP and UDP use .NET sockets. Linux SCTP uses the system C library to open a kernel SCTP socket, then uses .NET for socket I/O. Applications can use the library without installing the iPerf3 executable or libiperf.

The client and listener support timed TCP and UDP tests over IPv4 and IPv6. TCP supports parallel streams, upload, reverse download, and simultaneous bidirectional testing. UDP supports parallel streams and simultaneous upload and download with a configurable rate per stream and datagram length. All transports support cancellation and optional RSA-OAEP credential authentication. The default port is 5201. iPerf2 is outside this library’s scope.

## Use from C#

Add a project reference to `managed/SharpIperf/SharpIperf.csproj`, then call the async API.

```csharp
using SharpIperf;

var upload = await IperfClient.RunAsync(new IperfOptions("iperf.example.net")
{
    DurationSeconds = 5,
    ParallelStreams = 4
}, cancellationToken);

Console.WriteLine($"{upload.Receiver.BitsPerSecond / 1e9:F2} Gbit/s received by the server");
```

Set `Reverse = true` for download. `Sender` and `Receiver` always identify the transmitting and receiving endpoints regardless of test direction. Use the receiver measurement to display delivered throughput.

### Bidirectional TCP and UDP

```csharp
var simultaneous = await IperfClient.RunAsync(new IperfOptions("iperf.example.net")
{
    Bidirectional = true,
    ParallelStreams = 2
}, cancellationToken);

foreach (var stream in simultaneous.Streams)
    Console.WriteLine($"{(stream.Reverse ? "Download" : "Upload")} {stream.Receiver.BitsPerSecond:N0} bit/s");

var udp = await IperfClient.RunAsync(new IperfOptions("iperf.example.net")
{
    Udp = true,
    Reverse = true,
    UdpBitsPerSecond = 2_000_000,
    UdpDatagramSize = 1200
}, cancellationToken);

Console.WriteLine(udp.Receiver.Udp);
```

`ParallelStreams` applies per direction for bidirectional tests. The top-level sender and receiver summaries aggregate across the whole test. Use `IperfStreamResult.Reverse` to distinguish directions. UDP uses TCP for control and the same numeric port over UDP for payload traffic. UDP results include packet counts, detected loss, and interarrival jitter.

## Host an iPerf3 listener

```csharp
using System.Net;
using SharpIperf;

await IperfServer.ListenAsync(new IPEndPoint(IPAddress.Loopback, 5201), cancellationToken);
```

```sh
iperf3 -c 127.0.0.1 -t 5
iperf3 -c 127.0.0.1 -t 5 -R
```

The listener serves one session at a time. Bind an explicit LAN address for remote clients or use `IPAddress.IPv6Loopback` for local IPv6 tests. The listener accepts timed tests with 1–128 TCP streams per direction and a maximum TCP block length of 1 MiB. Linux TCP senders report kernel retransmissions. Client results expose process CPU utilization for each peer through LocalCpu and RemoteCpu. Values cover the transfer period, including warm-up. A fully occupied logical CPU contributes 100 percent.

## Transfer controls and platform support

| Capability | Managed API and scope |
| --- | --- |
| Live intervals | Set `Progress` and `ReportInterval` on `IperfOptions` or `IperfListenerOptions`. Each callback reports local upload/download deltas. Its Streams collection gives the wire ID, local direction and byte count for each stream over that same period. With TCP warm-up enabled, the first reporting period begins after warm-up ends. For a UI, supply a `Progress<IperfInterval>` created on its synchronization context. |
| Fixed-size TCP | Set `TransferBytes` for the aggregate byte target across parallel TCP streams in one direction. This replaces the timed stopping condition. The sender and receiver still report independently. Stock peers use `-n`. |
| Bandwidth limiting | Set `TcpBitsPerSecond` per sending stream or `UdpBitsPerSecond` for UDP. The managed sender paces traffic in userspace. |
| TCP retransmissions | `IperfMeasurement.TcpRetransmissions` is populated for Linux managed senders and stock peers that report the value. Windows managed TCP senders expose TCP_INFO_v0.BytesRetrans as TcpRetransmittedBytes. Managed peers exchange the byte value as an optional JSON field. Counters are null when unavailable. |
| Buffers and window | `SendBufferSize` and `ReceiveBufferSize` tune local data sockets. `SocketWindowBytes` sends the stock symmetric `-w` request and supplies the local defaults for both buffers. The OS negotiates the advertised TCP window and can clamp or scale requests. |
| Block and datagram sizes | Use `TcpBlockSize` up to 1 MiB or `UdpDatagramSize`. The UDP size includes the iPerf3 header. |
| Warm-up omission | Set `OmitSeconds` for a timed TCP test. The transfer runs during warm-up and the measured interval excludes it. Stock peers use `-O`. |
| Local binding | Set `LocalAddress` for client control and data sockets, or bind the listener to an explicit endpoint. `LocalInterface` binds by name on Linux, subject to OS permission. |
| Timeouts | Set `ConnectTimeout` and `SessionTimeout`. For fixed-size listener tests, an explicit session deadline covers negotiation, transfer, and result exchange. Without that deadline, `FixedSizeTimeout` limits the data-transfer phase. |
| DSCP and traffic class | Set the six-bit `Dscp` codepoint. The IPv4 option uses the platform socket API. IPv4 and IPv6 were verified on Linux. |
| TCP MSS | Set `TcpMaximumSegmentSize` to request Linux `TCP_MAXSEG` on the local socket and send the iPerf3 MSS option to the peer. |
| Zero-copy TCP | Set `UseZeroCopy` on Linux, or use `-Z` with a stock client. Managed senders reuse a bounded temporary file for full blocks via `Socket.SendFileAsync`. A short final block uses the pooled managed buffer. Regular TCP transfers also reuse pooled buffers. |
| SCTP | Set `Sctp = true` on Linux with SCTP enabled in the kernel. Use `SctpBlockSize` to configure SCTP block length. |

Fixed-size and warm-up omission currently apply to TCP. Aggregate UDP results sum packet and loss counts and report the largest per-stream jitter.

## SCTP on Linux

SCTP uses a TCP control connection and native SCTP data sockets on the same numeric port. Both peers need kernel SCTP support. Stock iPerf3 also needs a build that lists SCTP in its `iperf3 -v` output. Follow the host's module policy to enable SCTP if necessary.

```csharp
var sctp = await IperfClient.RunAsync(new IperfOptions("127.0.0.1")
{
    Sctp = true,
    SctpBlockSize = 32 * 1024,
    Bidirectional = true,
    ParallelStreams = 2
}, cancellationToken);
```

The managed listener accepts SCTP on an SCTP-enabled Linux host through the existing listener API. SCTP supports timed forward, reverse, and simultaneous bidirectional tests with parallel associations. The managed API uses one SCTP association per data stream and does not expose multihoming.

Run the SCTP smoke tests on a Linux host or VM with native SCTP enabled:

```sh
iperf3 -s -B 127.0.0.1 -p 5201
# In a second terminal
dotnet run --project managed/InteropSmoke -c Release -- --sctp-client 127.0.0.1 5201
dotnet run --project managed/InteropSmoke -c Release -- --sctp-listener 127.0.0.1 5202 iperf3
```

Repeat with `::1` for IPv6. Both pairings passed with stock iPerf3 3.20 and Debian Linux kernel `6.12.117+deb13-amd64` in a VM.

## Authentication

Use an RSA key pair and an authorized-user table. Each username maps to the hex-encoded SHA-256 of the UTF-8 string `{username}password` in the same format used by stock iPerf3’s authorized-users CSV.

```csharp
var policy = new IperfServerAuthentication(privateKeyPem, authorizedUserHashes);
await IperfServer.ListenAsync(new IPEndPoint(IPAddress.Loopback, 5201), policy, cancellationToken);
```

For a managed client, set `Authentication = new IperfClientAuthentication(username, password, publicKeyPem)` in the options. For a stock client, use `--username` and `--rsa-public-key-path`. For a stock server, use `--rsa-private-key-path` and `--authorized-users-path`. Use a stock binary built with OpenSSL authentication support.

The implementation uses the stock RSA-OAEP mode. It encrypts the credential token and checks the listener-side timestamp within 10 seconds. Throughput payloads and other control traffic remain unencrypted.

### Listener admission

Pass an `IperfListenerOptions` instance to `ListenConfiguredAsync`. For example, a LAN listener can use the following policy.

```csharp
var limits = new IperfListenerOptions
{
    AllowedNetworks = [System.Net.IPNetwork.Parse("192.168.2.0/24")],
    MaxDataStreams = 8,
    MaxTestSeconds = 60,
    MaxBlockSize = 128 * 1024,
    MaxSocketWindow = 256 * 1024,
    MaxFixedBytes = 64 * 1024 * 1024,
    SessionTimeout = TimeSpan.FromMinutes(2),
    Authentication = policy
};
```

A null allowlist accepts any client IP. An empty list denies all. Data connections must match the control peer's IP. Stream limits count both directions. Duration includes warm-up, and the socket-window limit applies to explicit client requests. The defaults allow 256 total streams, 3,660 seconds including warm-up, 1 MiB blocks, 16 MiB requested windows and fixed transfers up to 2^53 − 1 bytes.

Each authenticated listener remembers accepted credential tokens for 21 seconds and rejects reuse. The default limit is five failed authentications per source IP in a one-minute window. Configure these with `MaxFailedAttempts` and `AttemptWindow`. Admission state is in memory for that listener's lifetime. Restarting clears it. Both the replay and failure caches are bounded at 4,096 entries and reject new admissions when at capacity.

## Build and cross-target

```sh
dotnet build managed/SharpIperf -c Release
dotnet build managed/SharpIperf -c Release -r win-arm64 --self-contained false
```

Create a local NuGet package with `dotnet pack managed/SharpIperf -c Release -o artifacts`. The default package version is `0.1.0-preview.1`. To set the release version, pass `-p:PackageVersion=<version>`. Install from that directory with `dotnet add package SharpIperf --version 0.1.0-preview.1 --source /path/to/artifacts`.

The default build emits portable managed IL. Use `-r` or `-p:RuntimeIdentifier=<rid>` for a framework-dependent build targeting a particular runtime.

| Platform | x64 RID | Arm64 RID |
| --- | --- | --- |
| Windows | `win-x64` | `win-arm64` |
| Linux | `linux-x64` | `linux-arm64` |
| macOS | `osx-x64` | `osx-arm64` |
| FreeBSD | `freebsd-x64` | `freebsd-arm64` |

FreeBSD requires a compatible community .NET runtime. Other Unix platforms require a compatible .NET runtime and platform validation. Select the target and self-contained packaging options on the consuming application when publishing.

## Test against stock iPerf3

Start a stock server with `iperf3 -s -B 127.0.0.1 -p 5201`, then run:

```sh
dotnet run --project managed/InteropSmoke -c Release -- 127.0.0.1 5201
```

The smoke test checks both TCP directions with one and four streams, simultaneous TCP transfer, both UDP directions, fixed-size TCP, paced TCP with omitted warm-up, live callback delivery, TCP tuning, deadlines, cancellation, and a follow-up session. Linux fixed-size cases exercise the sendfile path. Use `::1` as the bind address and client host to repeat over IPv6.


To exercise the managed listener with stock clients, pass the iPerf3 executable as the third argument. The test starts and stops the listener and verifies TCP, bidirectional TCP, UDP, and authentication. It generates temporary RSA keys for the authenticated listener test.

```sh
dotnet run --project managed/InteropSmoke -c Release -- 127.0.0.1 5201 iperf3
dotnet run --project managed/InteropSmoke -c Release -- ::1 5201 iperf3
```


To also verify a managed client against an authenticated stock listener, configure the stock authorized-users CSV with fixture user `qa` and a hash for `{qa}local-fixture`. Pass the fixture public key path in `SHARPI_PERF_AUTH_PUBLIC_KEY` when running the two-argument smoke test. Use this fixture only on loopback.
