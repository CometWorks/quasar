using Bunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Quasar.Tests.Ui.QuasarUiTestDefaults", "Quasar.Tests")]

namespace Quasar.Tests.Ui;

/// <summary>
/// bUnit's wait default is one second for every <c language="text">WaitForAssertion</c> and <c language="text">WaitForState</c>.
/// A test run that shares a busy machine, such as the analyser gate's container with the whole suite running, can take
/// longer than that to finish a debounced search or a timer, so the tests wait up to ten seconds. A passing test still
/// ends the moment its assertion holds. xunit creates this test framework once, before it finds or runs any test of the
/// assembly, so the default is set for every test.
/// </summary>
public sealed class QuasarUiTestDefaults : XunitTestFramework
{
    /// <summary>The wait every bUnit test of this assembly uses.</summary>
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Called by xunit with its diagnostic message sink.</summary>
    public QuasarUiTestDefaults(IMessageSink messageSink)
        : base(messageSink)
    {
        BunitContext.DefaultWaitTimeout = WaitTimeout;
    }
}
