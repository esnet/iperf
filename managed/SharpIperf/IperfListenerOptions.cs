using System.Net;

namespace SharpIperf;

/// <summary>Settings applied to managed iPerf3 listener sessions.</summary>
public sealed record IperfListenerOptions
{
    /// <summary>Gets optional credentials required by the listener.</summary>
    public IperfServerAuthentication? Authentication { get; init; }
    /// <summary>Gets the time allowed to negotiate and open data sockets.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Gets an optional deadline for each entire session, including negotiation and result exchange.</summary>
    public TimeSpan? SessionTimeout { get; init; }
    /// <summary>Gets the default time allowed to transfer a fixed-size test when no session deadline is supplied.</summary>
    public TimeSpan FixedSizeTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Gets the Linux interface name for listener sockets.</summary>
    public string? LocalInterface { get; init; }
    /// <summary>Gets the observer for periodic measurements from the listener's point of view.</summary>
    public IProgress<IperfInterval>? Progress { get; init; }
    /// <summary>Gets the period between live interval reports.</summary>
    public TimeSpan ReportInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Gets allowed client networks. Null permits all addresses. An empty list denies all.</summary>
    public IReadOnlyList<IPNetwork>? AllowedNetworks { get; init; }
    /// <summary>Gets the maximum total number of data streams per session, including both directions.</summary>
    public int MaxDataStreams { get; init; } = 256;
    /// <summary>Gets the maximum negotiated timed duration including warm-up, in seconds.</summary>
    public int MaxTestSeconds { get; init; } = 3660;
    /// <summary>Gets the maximum negotiated transfer block size in bytes.</summary>
    public int MaxBlockSize { get; init; } = IperfSocketOptions.MaxTcpBlockSize;
    /// <summary>Gets the largest client-requested socket buffer size in bytes.</summary>
    public int MaxSocketWindow { get; init; } = IperfSocketOptions.MaxBufferSize;
    /// <summary>Gets the largest fixed-size byte target accepted per session.</summary>
    public long MaxFixedBytes { get; init; } = IperfSocketOptions.MaxExactJsonInteger;
    /// <summary>Gets the maximum failed authentications per IP in a time window.</summary>
    public int MaxFailedAttempts { get; init; } = 5;
    /// <summary>Gets the fixed time window starting with the first failed authentication.</summary>
    public TimeSpan AttemptWindow { get; init; } = TimeSpan.FromMinutes(1);
}
