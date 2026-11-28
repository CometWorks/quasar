namespace Quasar.Tests.Ui;

/// <summary>
/// The longest a test waits on a gate it releases itself. A gate that is never released then fails the test with a
/// <see cref="TimeoutException"/> instead of hanging the whole run.
/// </summary>
internal static class QuasarTestWait
{
    /// <summary>The upper bound for awaiting a test gate or a task held open by one.</summary>
    internal static readonly TimeSpan Gate = TimeSpan.FromSeconds(30);
}
