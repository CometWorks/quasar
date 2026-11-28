namespace Quasar.Tests.Ui;

/// <summary>
/// Polls for a condition that changes without a render, such as a debounced
/// callback that only raises an event. bUnit's wait helpers re-check on renders. The default wait is the same ten seconds as
/// bUnit's in this project (<see cref="QuasarUiTestDefaults"/>), so a busy test machine does not fail a passing test; a
/// passing test still ends the moment the condition holds.
/// </summary>
internal static class Eventually
{
    public static async Task UntilAsync(Func<bool> condition, string message, int timeoutMilliseconds = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new Xunit.Sdk.XunitException("Timed out waiting for: " + message);

            await Task.Delay(20);
        }
    }
}
