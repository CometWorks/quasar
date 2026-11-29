using System.Globalization;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The one place tests ask for a real culture (de-DE, th-TH and so on). These tests need the host's culture data: a host
/// that runs with invariant globalization (for example a slim container image without ICU) gives every culture invariant
/// data, so a test would fail or pass for the wrong reason. The check stops it with a message that names the cause.
/// </summary>
internal static class QuasarTestCultures
{
    /// <summary>The culture with the given name, or a failure that says the host has no culture data.</summary>
    public static CultureInfo Get(string name)
    {
        var invariant = AppContext.TryGetSwitch("System.Globalization.Invariant", out var enabled) && enabled;
        Assert.False(invariant, $"The test needs the culture '{name}', but this host runs with invariant globalization (no ICU culture data). Install ICU or turn invariant mode off.");
        return CultureInfo.GetCultureInfo(name);
    }
}
