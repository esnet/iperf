# SharpIperf

SharpIperf is a managed .NET 8 TCP and UDP throughput client and listener that interoperate with stock iPerf3. It opens the control and data sockets directly from C# and uses the iPerf3 wire protocol. It requires no native library or external executable at runtime.

The client and listener support timed TCP and UDP tests over IPv4 and IPv6. TCP supports parallel streams, upload, reverse download, and simultaneous bidirectional testing. UDP supports one stream in either direction with a configurable target rate and datagram length. Both transports support cancellation and optional RSA-OAEP credential authentication. The default port is 5201. iPerf2 is outside this library’s scope.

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

`ParallelStreams` applies per direction for bidirectional TCP. The top-level sender and receiver summaries aggregate across the whole test. Use `IperfStreamResult.Reverse` to distinguish directions. UDP uses TCP for control and the same numeric port over UDP for payload traffic. UDP results include packet counts, detected loss, and interarrival jitter.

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

The listener serves one session at a time. Bind an explicit LAN address for remote clients or use `IPAddress.IPv6Loopback` for local IPv6 tests. The listener accepts timed tests with 1–128 TCP streams per direction and a maximum TCP block length of 128 KiB. Use stock iPerf3 defaults for socket tuning. The listener does not provide server CPU or TCP retransmit statistics.

## Authentication

Use an RSA key pair and an authorized-user table. Each username maps to the hex-encoded SHA-256 of the UTF-8 string `{username}password` in the same format used by stock iPerf3’s authorized-users CSV.

```csharp
var policy = new IperfServerAuthentication(privateKeyPem, authorizedUserHashes);
await IperfServer.ListenAsync(new IPEndPoint(IPAddress.Loopback, 5201), policy, cancellationToken);
```

For a managed client, set `Authentication = new IperfClientAuthentication(username, password, publicKeyPem)` in the options. For a stock client, use `--username` and `--rsa-public-key-path`. For a stock server, use `--rsa-private-key-path` and `--authorized-users-path`. Use a stock binary built with OpenSSL authentication support.

The implementation uses the stock RSA-OAEP mode. It encrypts the credential token and checks the listener-side timestamp within 10 seconds. Throughput payloads and other control traffic remain unencrypted.

## Build and cross-target

```sh
dotnet build managed/SharpIperf -c Release
dotnet build managed/SharpIperf -c Release -r win-arm64 --self-contained false
```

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

The smoke test checks both TCP directions with one and four streams, simultaneous TCP transfer, both UDP directions, result consistency, cancellation, and a follow-up session. Use `::1` as the bind address and client host to repeat over IPv6.


To exercise the managed listener with stock clients, pass the iPerf3 executable as the third argument. The test starts and stops the listener and verifies TCP, bidirectional TCP, UDP, and authentication. It generates temporary RSA keys for the authenticated listener test.

```sh
dotnet run --project managed/InteropSmoke -c Release -- 127.0.0.1 5201 iperf3
dotnet run --project managed/InteropSmoke -c Release -- ::1 5201 iperf3
```


To also verify a managed client against an authenticated stock listener, configure the stock authorized-users CSV with fixture user `qa` and a hash for `{qa}local-fixture`. Pass the fixture public key path in `SHARPI_PERF_AUTH_PUBLIC_KEY` when running the two-argument smoke test. Use this fixture only on loopback.
