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
}
