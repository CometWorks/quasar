using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Quasar.Ui.Testing;

/// <summary>
/// A bUnit context set up for components that use the Quasar native controls. It lets the controls call
/// the browser without a script behind them, tells them they run in an interactive renderer, and provides
/// recording stand-ins for the dialog and toast services, so a plugin's component renders in a test with
/// no further setup.
/// </summary>
/// <example>
/// <code language="csharp">
/// await using var context = new QuasarUiTestContext();
/// var cut = context.Render&lt;MyPluginPage&gt;();
/// await cut.Find("button").ClickAsync();
/// Assert.Single(context.Toasts.Snapshot);
/// </code>
/// </example>
public sealed class QuasarUiTestContext : BunitContext
{
    /// <summary>Creates the context.</summary>
    public QuasarUiTestContext()
        : this(static _ => { })
    {
    }

    /// <summary>
    /// Creates the context after letting the test register its own services, such as a fake
    /// <see cref="TimeProvider"/> or the plugin's own service. The services are registered before the context builds its
    /// own, because bUnit accepts no new service once the context has asked for one.
    /// </summary>
    /// <param name="configureServices">Registers the test's services. It is called once, before the context's own
    /// stand-ins for the toast and dialog services are added: those two are always the context's
    /// <see cref="Toasts"/> and <see cref="Dialogs"/>. A <see cref="TimeProvider"/> registered here is the clock the
    /// recording services and the controls use.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configureServices"/> is null.</exception>
    /// <example>
    /// <code language="csharp">
    /// var time = new FakeTimeProvider();
    /// await using var context = new QuasarUiTestContext(services => services.AddSingleton&lt;TimeProvider&gt;(time));
    /// </code>
    /// </example>
    public QuasarUiTestContext(Action<IServiceCollection> configureServices)
    {
        ArgumentNullException.ThrowIfNull(configureServices);

        // The test's services come first, so a stand-in below is never replaced by an earlier registration of the same service.
        configureServices(Services);

        // Services first: bUnit refuses new ones once anything has been asked for, and JSInterop and the renderer ask.
        // The recording services read the test's TimeProvider from these services when they record, as the host's
        // services read the app's.
        Toasts = new QuasarRecordingToastService(() => QuasarUiTestClock.Find(Services));
        Dialogs = new QuasarRecordingDialogService(() => QuasarUiTestClock.Find(Services));
        Services.AddSingleton<IQuasarToastService>(Toasts);
        Services.AddSingleton<IQuasarDialogService>(Dialogs);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
    }

    /// <summary>The toasts the component under test raised.</summary>
    public QuasarRecordingToastService Toasts { get; }

    /// <summary>The dialogs the component under test opened.</summary>
    public QuasarRecordingDialogService Dialogs { get; }
}
