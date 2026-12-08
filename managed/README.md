# SharpIperf

SharpIperf is a managed .NET 8 TCP throughput client for stock iPerf3 servers. It opens the control and data sockets directly from C# and uses the iPerf3 wire protocol. It requires no native library or external executable at runtime.

The client supports timed TCP tests, upload and reverse download, parallel streams, IPv4 and IPv6, and cancellation. The server address can be a hostname or an IP literal. The default port is 5201. Scope is client-side TCP with an unauthenticated iPerf3 server. UDP, iPerf2, simultaneous bidirectional tests, authenticated sessions, and a managed listener are outside this version.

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

The smoke test checks both TCP directions with one and four streams, result consistency, cancellation, and a follow-up session. Use `::1` as the bind address and client host to repeat over IPv6.
