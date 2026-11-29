using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Quasar.Ui.Testing;

/// <summary>
/// The clock the recording services read: the <see cref="TimeProvider"/> the test context's services give (a fallback
/// service provider added with <see cref="BunitServiceProvider.AddFallbackServiceProvider"/> counts), as the host's
/// services read the app's, or <see cref="TimeProvider.System"/> when they give none.
/// </summary>
internal static class QuasarUiTestClock
{
    /// <summary>The test's clock, looked up each time it is read, so a fake clock added later through a fallback provider counts (bUnit refuses new registrations once the context is built).</summary>
    internal static TimeProvider Find(BunitServiceProvider services) =>
        services.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>
    /// A version 7 id stamped with <paramref name="at"/>. Such an id cannot hold a time before 1970, which a test clock
    /// may be set to, so that time gives it the earliest one it can.
    /// </summary>
    internal static Guid NewId(DateTimeOffset at) =>
        Guid.CreateVersion7(at < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : at);
}
