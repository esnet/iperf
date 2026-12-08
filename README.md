# SharpIperf

SharpIperf is Asylum Software’s fork of [ESnet iPerf3](https://github.com/esnet/iperf). The managed .NET 8 library under [`managed/SharpIperf`](managed/SharpIperf) implements iPerf3 TCP, UDP, and native Linux SCTP testing in C#. It includes both a client for stock iPerf3 servers and a listener for stock iPerf3 clients. The library runs in-process. Linux SCTP uses the system C library to open its kernel data sockets. Applications can use SharpIperf without installing libiperf or the stock executable.

## Quick start

Build the library with the .NET 8 SDK, then add a project reference to [SharpIperf.csproj](managed/SharpIperf/SharpIperf.csproj).

```sh
dotnet build managed/SharpIperf -c Release
```

| Run a test | C# API | Stock iPerf3 peer |
| --- | --- | --- |
| Connect to a server | `IperfClient.RunAsync(new IperfOptions("127.0.0.1"), cancellationToken)` | `iperf3 -s -B 127.0.0.1` |
| Host a listener | `IperfServer.ListenAsync(new IPEndPoint(IPAddress.Loopback, 5201), cancellationToken)` | `iperf3 -c 127.0.0.1 -t 5` |

Set `Reverse = true` on the managed client options or pass `-R` to a stock client for download. Use `Bidirectional = true` or `--bidir` for simultaneous TCP or UDP upload and download. Use `Udp = true` or `-u` for UDP. The listener accepts one session at a time and supports optional RSA-OAEP credential authentication. TCP and UDP support parallel streams in each direction. Both transports work over IPv4 and IPv6.

The library also offers per-stream live intervals, process CPU utilization, multi-stream fixed-size TCP tests, pacing, configurable socket buffers and block sizes, TCP warm-up omission, local binding, and connection and session deadlines. Listener settings include CIDR allowlists, per-session resource limits, credential replay detection and failed-attempt limits. Windows managed senders expose retransmitted bytes where Winsock provides them. Linux adds TCP retransmit counters, interface-name binding, IPv6 traffic class, MSS, and a file-backed zero-copy send path. See the [managed library guide](managed/README.md) for platform details, examples, and QA commands. SCTP uses native Linux data sockets when the kernel has SCTP enabled. Set `Sctp = true` or pass `--sctp` to a stock client.

## Verification

| Check | Verified coverage |
| --- | --- |
| Stock iPerf3 3.20 interoperability | Linux IPv4 and IPv6 loopback. Stock client against managed listener and managed client against stock server. TCP upload and reverse download with one and four streams, simultaneous TCP in both directions, and UDP upload, reverse download and parallel bidirectional transfers. Authentication accepted valid credentials and rejected missing and incorrect credentials. An SCTP-enabled Debian VM passed all 12 SCTP cases, covering forward, reverse, and parallel bidirectional tests over IPv4 and IPv6 in both pairings. Advanced QA also covered fixed-size TCP, pacing, warm-up, intervals, socket tuning, Linux zero-copy transfers, and deadlines. |
| Release builds | Windows, Linux, macOS, and FreeBSD targets on x64 and Arm64. Runtime interoperability was exercised on Linux. |
| Code quality | Roslyn analyzer and formatting checks, warnings treated as errors, and XML documentation for the public library API. |

To build a versioned NuGet package, run `dotnet pack managed/SharpIperf -c Release -o artifacts`. See the [managed guide](managed/README.md) for installation from a local feed and platform-specific counter units.

For managed-library issues, include the host OS, .NET version, stock iPerf3 version, test direction, stream count, and a reproduction command in the [SharpIperf issue tracker](https://github.com/AsylumSoftware/Sharp-iperf/issues). The repository [license and upstream notices](LICENSE) are included with the fork.

---

## Upstream iPerf3 documentation

![iperf3 logo](images/iperf3-logos-0413_6.png "iperf3 logo")

iperf3:  A TCP, UDP, and SCTP network bandwidth measurement tool
================================================================

Summary
-------

iperf is a tool for active measurement of the maximum achievable
bandwidth on IP networks.  It supports tuning of various parameters
related to timing, protocols, and buffers.  For each test it reports
the measured throughput / bitrate, loss, and other parameters.

This version, sometimes referred to as iperf3, is a redesign of an
original version developed at NLANR/DAST.  iperf3 is a new
implementation from scratch, with the goal of a smaller, simpler code
base, and a library version of the functionality that can be used in
other programs. iperf3 also has a number of features found in other tools
such as nuttcp and netperf, but were missing from the original iperf.
These include, for example, a zero-copy mode and optional JSON output.
Note that iperf3 is *not* backwards compatible with the original iperf.

One of the primary uses for iperf3 is as a component of the perfSONAR
network measurement system (https://www.perfsonar.net/). It is also
useful as a standalone tool, and is used as such by ESnet and other
R&E networks. It has also been found useful in the general networking
community and has even found its way into various commercial products.

Primary development for iperf3 takes place on Ubuntu Linux, FreeBSD,
and macOS.  At this time, these are the only officially supported
platforms, however there have been some reports of success with
OpenBSD, NetBSD, Android, Solaris, and other Linux distributions.

iperf3 is principally developed by ESnet / Lawrence Berkeley National
Laboratory.  It is released under a three-clause BSD license.

For more information see: https://software.es.net/iperf

Source code and issue tracker: https://github.com/esnet/iperf

Discussion forums: https://github.com/esnet/iperf/discussions

Reporting security vulnerabilities: iperf@es.net

Frequently Asked Questions: https://software.es.net/iperf/faq.html

Obtaining iperf3
----------------

Downloads of iperf3 are available at:

    https://downloads.es.net/pub/iperf/

To check out the most recent code, clone the git repository at:

    https://github.com/esnet/iperf.git

Building iperf3
---------------

### Prerequisites: ###

None.

### Building ###

    ./configure; make; make install

(Note: If configure fails, try running `./bootstrap.sh` first)

Invoking iperf3
---------------

iperf3 includes a manual page listing all of the command-line options.
The manual page is the most up-to-date reference to the various flags and parameters.

For sample command line usage, see:

https://fasterdata.es.net/performance-testing/network-troubleshooting-tools/iperf/

Using the default options, iperf is meant to show typical well
designed application performance.  "Typical well designed application"
means avoiding artificial enhancements that work only for testing
(such as splice()'ing the data to /dev/null).  iperf does also have
flags for "extreme best case" optimizations, but they must be
explicitly activated.

These flags include:

    -Z, --zerocopy            use a 'zero copy' sendfile() method of sending data
    -A, --affinity n/n,m      set CPU affinity

Bug and Security Reports
------------------------

Before submitting a bug report, please make sure you're running the
latest version of the code, and confirm that your issue has not
already been fixed.  Then submit to the iperf3 issue tracker on
GitHub:

https://github.com/esnet/iperf/issues

In your issue submission, please indicate the version of iperf3 and
what platform you're trying to run on (provide the platform
information even if you're not using a supported platform, we
*might* be able to help anyway).  Exact command-line arguments will
help us recreate your problem.  If you're getting error messages,
please include them verbatim if possible, but remember to sanitize any
sensitive information.

If you have a question about usage or about the code, please do *not*
submit an issue.  Please use one of the mailing lists for that.

If you suspect there is a potential security issue, please contact the
developers at:

iperf@es.net

Relation to iperf 2.x
---------------------

Although iperf2 and iperf3 both measure network performance,
they are not compatible with each other.
The projects (as of early 2026) are in active, but separate, development.
The continuing iperf2 development
project can be found at https://sourceforge.net/projects/iperf2/.

Known Issues
------------

A set of known issues is maintained on the iperf3 Web pages:

https://software.es.net/iperf/dev.html#known-issues

Links
-----

This section lists links to user-contributed Web pages regarding
iperf3.  ESnet and Lawrence Berkeley National Laboratory bear no
responsibility for the content of these pages.

* Installation instructions for Debian Linux (by Cameron Camp
  <cameron@ivdatacenter.com>):

  http://cheatsheet.logicalwebhost.com/iperf-network-testing/

Copyright
---------

iperf, Copyright (c) 2014-2026, The Regents of the University of
California, through Lawrence Berkeley National Laboratory (subject
to receipt of any required approvals from the U.S. Dept. of
Energy).  All rights reserved.

If you have questions about your rights to use or distribute this
software, please contact Berkeley Lab's Technology Transfer
Department at TTD@lbl.gov.

NOTICE.  This software is owned by the U.S. Department of Energy.
As such, the U.S. Government has been granted for itself and others
acting on its behalf a paid-up, nonexclusive, irrevocable,
worldwide license in the Software to reproduce, prepare derivative
works, and perform publicly and display publicly.  Beginning five
(5) years after the date permission to assert copyright is obtained
from the U.S. Department of Energy, and subject to any subsequent
five (5) year renewals, the U.S. Government is granted for itself
and others acting on its behalf a paid-up, nonexclusive,
irrevocable, worldwide license in the Software to reproduce,
prepare derivative works, distribute copies to the public, perform
publicly and display publicly, and to permit others to do so.

This code is distributed under a BSD style license, see the LICENSE
file for complete information.
