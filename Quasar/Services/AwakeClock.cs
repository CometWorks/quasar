using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Quasar.Services;

/// <summary>
/// How long this machine has been awake since it booted. Time spent in sleep or hibernation is
/// left out, so a health check that measures with it doesn't take a sleeping host for a silent
/// server. Only differences between two readings on the same boot mean anything.
/// </summary>
/// <remarks>
/// Each platform needs its own source: on Linux Stopwatch reads CLOCK_MONOTONIC, which stops in
/// suspend, but on Windows both Stopwatch and, before .NET 11, Environment.TickCount64 keep
/// counting.
/// </remarks>
internal static class AwakeClock
{
    public static TimeSpan Now
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return Stopwatch.GetElapsedTime(0);

            // 100 ns units, the same as TimeSpan ticks. Fails only for a null pointer.
            QueryUnbiasedInterruptTime(out var ticks);
            return TimeSpan.FromTicks((long)ticks);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
