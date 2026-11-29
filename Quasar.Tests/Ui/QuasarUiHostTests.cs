using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.JSInterop;
using Quasar.Client.Ui;
using Quasar.Components.Shared;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarUiHostTests
{
    [Fact]
    public async Task DialogHostRendersNativeDialogAndCallsShow()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var reference = await dialogs.ShowAsync<HostTestDialog>("Host dialog");
        await cut.WaitForAssertionAsync(() =>
        {
            var dialog = cut.Find("dialog");
            Assert.Equal("Host dialog", dialog.GetAttribute("aria-label"));
            Assert.Contains("quasar-dialog", dialog.ClassList);
            Assert.Contains("<p>Host dialog content</p>", cut.Markup);
        });

        // The host asks the script to show the dialog after the render that drew it, so the call is waited for too.
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.show"));

        reference.Close(QuasarDialogResult.Ok("done"));
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.close"));

        // The JS runtime bridge raises the native close event from the close
        // invocation, so the host removes the dialog without a manual callback.
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("dialog")));
        var result = await Bounded(reference.Result);
        Assert.False(result.Canceled);
        Assert.Equal("done", result.Data);
    }

    [Fact]
    public async Task DialogHostAppliesOptions()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        // The call starts on the renderer's dispatcher and its task is kept, so a failure is shown by the wait below.
        Task<IQuasarDialogReference>? shown = null;
        await cut.InvokeAsync(() =>
        {
            shown = dialogs.ShowAsync<HostTestDialog>("Custom",
                options: new QuasarDialogOptions
                {
                    Class = "custom-dialog",
                    Style = "--quasar-dialog-radius: 12px;",
                    MaxWidth = QuasarDialogWidth.Large,
                    FullWidth = true,
                });
        });

        await cut.WaitForAssertionAsync(() =>
        {
            // A call that threw shows its own error here, not a wait that ran out.
            Assert.False(shown!.IsFaulted, shown.Exception?.ToString());
            var dialog = cut.Find("dialog");
            Assert.Contains("custom-dialog", dialog.ClassList);
            Assert.Contains("quasar-dialog-width-lg", dialog.ClassList);
            Assert.Contains("quasar-dialog-full-width", dialog.ClassList);
            Assert.Contains("--quasar-dialog-radius", dialog.GetAttribute("style"));
        });
    }

    [Fact]
    public async Task ToastHostRendersSeverityRolesAndDismisses()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarToastHost>();
        var toasts = context.Services.GetRequiredService<IQuasarToastService>();

        toasts.Add("A success", QuasarSeverity.Success, options => options.Duration = TimeSpan.FromMinutes(1));
        toasts.Add("A failure", QuasarSeverity.Error, options => options.Duration = TimeSpan.FromMinutes(1));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(2, cut.FindAll(".quasar-toast").Count);
            Assert.Single(cut.FindAll("[role='status']"));
            Assert.Single(cut.FindAll("[role='alert']"));
            var text = string.Join(" | ", cut.FindAll(".quasar-toast").Select(element => element.TextContent));
            Assert.Contains("A success", text);
            Assert.Contains("A failure", text);
        });

        var items = cut.FindComponents<QuasarToastItem>();
        Assert.Equal(0, items[0].Instance.Order);
        Assert.Equal(-1, items[1].Instance.Order);

        // DOM order is oldest first; the failure toast is the second one.
        await cut.FindAll("button[aria-label='Dismiss notification']")[1].ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Single(cut.FindAll(".quasar-toast"));
            Assert.Contains("A success", cut.Markup);
        });
    }

    [Fact]
    public async Task NativeDismissWithoutCloseRequestCancelsResult()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var reference = await dialogs.ShowAsync<HostTestDialog>("Dismissed");
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("dialog")));

        await cut.InvokeAsync(() =>
            cut.FindComponent<QuasarDialogInstanceHost>().Instance.OnNativeClosedAsync("dismissed"));

        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("dialog")));
        Assert.True((await Bounded(reference.Result)).Canceled);
    }

    [Fact]
    public async Task FailedShowCompletesDialogAsCanceled()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();
        context.JSInterop.SetupVoid("quasarUi.dialogs.show", _ => true).SetException(new JSException("boom"));

        var reference = await dialogs.ShowAsync<HostTestDialog>("Broken");

        // "No dialog" also holds before the dialog is drawn, so the result is awaited first: it completes only when the
        // host drew the dialog, tried to show it and gave up. Then the dialog must be gone.
        Assert.True((await Bounded(reference.Result)).Canceled);
        Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.show");
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("dialog")));
    }

    [Fact]
    public async Task DialogHostForwardsOptionsToJavaScript()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        _ = await cut.InvokeAsync(() => dialogs.ShowAsync<HostTestDialog>("Options",
            options: new QuasarDialogOptions
            {
                Modal = false,
                Draggable = false,
                Resizable = false,
                CloseOnEscapeKey = false,
                BackdropClick = false,
                LockScroll = false,
                DefaultFocus = QuasarDialogFocus.Dialog,
            }));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("dialog")));

        // The show call is made after the render that drew the dialog, so it is waited for before it is read.
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.show"));
        var show = context.JSInterop.Invocations.Last(invocation => invocation.Identifier == "quasarUi.dialogs.show");
        var payload = show.Arguments[1]!;
        var type = payload.GetType();

        Assert.Equal(false, type.GetProperty("modal")!.GetValue(payload));
        Assert.Equal(false, type.GetProperty("draggable")!.GetValue(payload));
        Assert.Equal(false, type.GetProperty("resizable")!.GetValue(payload));
        Assert.Equal(false, type.GetProperty("closeOnEscapeKey")!.GetValue(payload));
        Assert.Equal(false, type.GetProperty("backdropClick")!.GetValue(payload));
        Assert.Equal(false, type.GetProperty("lockScroll")!.GetValue(payload));
        Assert.Equal(true, type.GetProperty("focusDialog")!.GetValue(payload));
    }

    [Fact]
    public async Task DialogClosedDuringInitializationIsRemoved()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var reference = await dialogs.ShowAsync<SelfClosingDialog>("Self-closing");

        // The result first: "no dialog" also holds before the dialog is drawn. The host is mounted, so the result
        // completes only after the dialog was drawn and its own close went through the host.
        Assert.True((await Bounded(reference.Result)).Canceled);
        Assert.Equal(1, SelfClosingDialog.Initialized(reference.Id));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("dialog")));
    }

    [Fact]
    public async Task ToastHostRendersAtMostMaxVisibleToasts()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.Replace(ServiceDescriptor.Singleton(new QuasarToastHostOptions
        {
            MaxVisibleToasts = 1,
            NewestOnTop = false,
        }));

        using var cut = context.Render<QuasarToastHost>();
        var toasts = context.Services.GetRequiredService<IQuasarToastService>();
        toasts.Add("One", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromMinutes(1));
        toasts.Add("Two", QuasarSeverity.Normal, options => options.Duration = TimeSpan.FromMinutes(1));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Single(cut.FindAll(".quasar-toast"));
            Assert.Contains("Two", cut.Markup);
        });
    }

    [Fact]
    public async Task ToastIconOverrideIsNotTrustedMarkup()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarToastHost>();
        var toasts = context.Services.GetRequiredService<IQuasarToastService>();

        toasts.Add("Icon", QuasarSeverity.Normal, options =>
        {
            options.Duration = TimeSpan.FromMinutes(1);
            options.Icon = "</svg><img src=x onerror=alert(1)>";
        });

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-toast")));
        Assert.DoesNotContain("<img", cut.Markup, StringComparison.Ordinal);

        // The hostile text is drawn as text in the fallback icon span: no image element, no event attribute, and the icon
        // is kept (it is not dropped).
        Assert.Empty(cut.FindAll("img"));
        Assert.Empty(cut.FindAll("[onerror]"));
        Assert.Equal("</svg><img src=x onerror=alert(1)>", cut.Find("span.quasar-toast-icon").TextContent);
    }

    [Fact]
    public async Task ToastActionLabelWithoutCallbackDoesNotRender()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarToastHost>();
        var toasts = context.Services.GetRequiredService<IQuasarToastService>();

        toasts.Add("No callback", QuasarSeverity.Normal, options =>
        {
            options.Duration = TimeSpan.FromMinutes(1);
            options.ActionText = "Do something";
        });

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-toast")));
        Assert.Empty(cut.FindAll(".quasar-toast-action"));
    }

    [Fact]
    public async Task DialogHostRendersModelessDragHandle()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        await cut.InvokeAsync(() => dialogs.ShowAsync<HostTestDialog>("Modeless",
            options: new QuasarDialogOptions { Modal = false }));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("quasar-dialog-modeless", cut.Find("dialog").ClassList);
            Assert.NotNull(cut.Find(".quasar-dialog-drag-handle"));
        });
    }

    [Fact]
    public async Task OpeningAnotherDialogDoesNotReapplyParametersToOpenDialogs()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var first = await dialogs.ShowAsync<ParameterCountingDialog>("First",
            new QuasarDialogParameters<ParameterCountingDialog>
            {
                { dialog => dialog.Label, "first" },
            });
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("dialog")));
        var firstContent = cut.FindComponent<ParameterCountingDialog>();
        Assert.Equal(1, firstContent.Instance.ParameterSetCount);
        Assert.Equal("first", firstContent.Instance.Label);

        var second = await dialogs.ShowAsync<ParameterCountingDialog>("Second",
            new QuasarDialogParameters<ParameterCountingDialog>
            {
                { dialog => dialog.Label, "second" },
            });
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("dialog").Count));

        // The first dialog must not receive its parameter dictionary again just
        // because a sibling dialog joined the stack.
        Assert.Equal(1, firstContent.Instance.ParameterSetCount);
        Assert.Equal("first", firstContent.Instance.Label);

        // Its own state changes still render.
        await cut.InvokeAsync(() => firstContent.Instance.Increment());
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("first: 1", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(1, firstContent.Instance.ParameterSetCount);

        second.Cancel();
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("dialog")));
        Assert.Equal(1, firstContent.Instance.ParameterSetCount);

        first.Cancel();
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("dialog")));
    }

    [Theory]
    [InlineData("Delete", true)]
    [InlineData("Keep", false)]
    [InlineData("Cancel", null)]
    public async Task MessageBoxRendersChoicesAndMapsResult(string buttonText, bool? expected)
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var task = dialogs.ShowMessageBoxAsync("Delete backup?", "Permanently delete it?", "Delete", "Keep", "Cancel");
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Permanently delete it?", cut.Markup, StringComparison.Ordinal);
            Assert.Equal("Delete backup?", cut.Find("dialog").GetAttribute("aria-label"));
            Assert.Equal("Delete backup?", cut.Find("h2.quasar-dialog-title").TextContent);
        });

        await cut.FindAll("button").Single(button => button.TextContent.Trim() == buttonText).ClickAsync();
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.close"));
        Assert.Equal(expected, await Bounded(task));
    }

    [Fact]
    public async Task MessageBoxEncodesTitleMessageAndLabels()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var shown = dialogs.ShowMessageBoxAsync(
            "<img src=x onerror=alert(1)>",
            "<script>alert(1)</script>",
            "<b>Yes</b>",
            "<i>No</i>",
            "<u>Cancel</u>");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.False(shown.IsFaulted, shown.Exception?.ToString());
            Assert.Empty(cut.FindAll("img"));
            Assert.Empty(cut.FindAll("script"));
            Assert.Empty(cut.FindAll("b"));
            Assert.Equal("<img src=x onerror=alert(1)>", cut.Find("dialog").GetAttribute("aria-label"));
            Assert.Equal("<img src=x onerror=alert(1)>", cut.Find("h2.quasar-dialog-title").TextContent);
            var description = cut.Find("p[data-quasar-dialog-description]");
            Assert.Equal("<script>alert(1)</script>", description.TextContent);
            Assert.Contains("quasar-dialog-message", description.ClassList, StringComparer.Ordinal);
            Assert.Contains(cut.FindAll("button"), button => button.TextContent.Trim() == "<b>Yes</b>");
        });
    }

    [Fact]
    public async Task MessageBoxHidesOptionalNoButton()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var task = dialogs.ShowMessageBoxAsync("Question", "Choose", "OK", cancelText: "Cancel");
        await cut.WaitForAssertionAsync(() =>
        {
            var labels = cut.FindAll("button")
                .Select(button => button.TextContent.Trim())
                .Where(label => label.Length > 0)
                .ToArray();
            Assert.Equal(["Cancel", "OK"], labels);
        });

        await cut.FindAll("button").Single(button => button.TextContent.Trim() == "Cancel").ClickAsync();
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.close"));
        Assert.Null(await Bounded(task));
    }

    [Fact]
    public async Task MessageBoxHeaderCloseCancels()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var task = dialogs.ShowMessageBoxAsync("Question", "Choose");
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("Choose", cut.Markup, StringComparison.Ordinal));

        await cut.Find("button[aria-label='Close dialog']").ClickAsync();
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.close"));
        Assert.Null(await Bounded(task));
    }

    [Fact]
    public async Task TheCornerCloseButtonCancelsTheDialog()
    {
        await using var context = CreateContext();
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var reference = await dialogs.ShowAsync<HostTestDialog>("Host dialog", options: new QuasarDialogOptions { CloseButton = true, CloseLabel = "Zu" });
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("button.quasar-dialog-corner-close")));
        var button = cut.Find("button.quasar-dialog-corner-close");

        // The click handler must be a real event handler, not an attribute that only looks like one.
        Assert.False(button.HasAttribute("@onclick"));
        Assert.Equal("Zu", button.GetAttribute("aria-label"));

        await button.ClickAsync();
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.dialogs.close"));
        Assert.True((await Bounded(reference.Result)).Canceled);
    }

    [Fact]
    public async Task DisposingTheHostCancelsAnOpenMessageBox()
    {
        await using var context = CreateContext();
        var wrapper = context.Render<DialogHostWrapper>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var task = dialogs.ShowMessageBoxAsync("Question", "Choose");
        await wrapper.WaitForAssertionAsync(() =>
            Assert.Contains("Choose", wrapper.Markup, StringComparison.Ordinal));

        wrapper.Render(parameters => parameters.Add(p => p.ShowHost, false));

        Assert.Null(await Bounded(task));
    }

    public sealed class DialogHostWrapper : ComponentBase
    {
        [Parameter] public bool ShowHost { get; set; } = true;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (!ShowHost)
                return;

            builder.OpenComponent<QuasarDialogHost>(0);
            builder.CloseComponent();
        }
    }

    // A dialog result that never comes fails the test after the suite's usual wait instead of hanging the run.
    private static Task<T> Bounded<T>(Task<T> task) => task.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None);

    private static QuasarBunitContext CreateContext()
    {
        var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging();
        context.Services.AddQuasarUi();
        return context;
    }

    public sealed class HostTestDialog : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddContent(1, "Host dialog content");
            builder.CloseElement();
        }
    }

    public sealed class SelfClosingDialog : ComponentBase
    {
        // Keyed by dialog id, so tests running at the same time do not see each other's counts.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> InitializedById = new();

        [CascadingParameter] private IQuasarDialogInstance Dialog { get; set; } = default!;

        /// <summary>How often a dialog with this id was drawn and initialised.</summary>
        public static int Initialized(Guid id) => InitializedById.GetValueOrDefault(id);

        protected override void OnInitialized()
        {
            InitializedById.AddOrUpdate(Dialog.Id, 1, static (_, count) => count + 1);
            Dialog.Cancel();
        }
    }

    public sealed class ParameterCountingDialog : ComponentBase
    {
        [Parameter] public string Label { get; set; } = string.Empty;

        [CascadingParameter] private IQuasarDialogInstance Dialog { get; set; } = default!;

        public int ParameterSetCount { get; private set; }

        private int _count;

        protected override void OnParametersSet() => ParameterSetCount++;

        public void Increment()
        {
            _count++;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddContent(1, FormattableString.Invariant($"{Label}: {_count} ({Dialog.Id})"));
            builder.CloseElement();
        }
    }
}
