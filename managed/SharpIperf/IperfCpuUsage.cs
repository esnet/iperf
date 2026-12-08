using System.Diagnostics;
using System.Text.Json;

namespace SharpIperf;

/// <summary>Process CPU utilization over the transfer period, expressed as percentages of one logical CPU.</summary>
/// <param name="Total">Combined user and system CPU utilization.</param>
/// <param name="User">User-mode CPU utilization.</param>
/// <param name="System">Kernel-mode CPU utilization.</param>
public sealed record IperfCpuUsage(double Total, double User, double System)
{
    internal static IperfCpuUsage? Read(JsonElement json)
    {
        static double? Get(JsonElement json, string name) =>
            json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double result) && double.IsFinite(result) && result >= 0 ? result : null;

        return Get(json, "cpu_util_total") is double total && Get(json, "cpu_util_user") is double user &&
            Get(json, "cpu_util_system") is double system ? new(total, user, system) : null;
    }
}

internal readonly record struct CpuSnapshot(long Start, TimeSpan User, TimeSpan System)
{
    internal static CpuSnapshot Capture()
    {
        using var process = Process.GetCurrentProcess();
        return new(Stopwatch.GetTimestamp(), process.UserProcessorTime, process.PrivilegedProcessorTime);
    }

    internal IperfCpuUsage Finish()
    {
        var end = Capture();
        double scale = 100 / Stopwatch.GetElapsedTime(Start, end.Start).TotalSeconds;
        double user = (end.User - User).TotalSeconds * scale;
        double system = (end.System - System).TotalSeconds * scale;
        return new(user + system, user, system);
    }
}
