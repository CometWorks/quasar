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
    {
        // Services first: bUnit refuses new ones once anything has been asked for, and JSInterop and the renderer ask.
        Toasts = new RecordingToastService();
        Dialogs = new RecordingDialogService();
        Services.AddSingleton<IQuasarToastService>(Toasts);
        Services.AddSingleton<IQuasarDialogService>(Dialogs);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
    }

    /// <summary>The toasts the component under test raised.</summary>
    public RecordingToastService Toasts { get; }

    /// <summary>The dialogs the component under test opened.</summary>
    public RecordingDialogService Dialogs { get; }
}
