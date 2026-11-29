using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests added by the round C1 test fixes (agent FXU): the UI test context takes the test's own services in its
/// constructor, so a plugin test can register a fake clock or its plugin service.
/// </summary>
public sealed class QuasarC1FixFXUTests
{
    private static readonly DateTimeOffset Start = new(2031, 5, 17, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task AServiceRegisteredInTheConstructorIsResolvedByTheTestAndByAComponent()
    {
        var greeter = new Greeter("hello from the test");
        await using var context = new QuasarUiTestContext(services => services.AddSingleton(greeter));

        Assert.Same(greeter, context.Services.GetRequiredService<Greeter>());
        using var cut = context.Render<GreeterView>();
        Assert.Equal("hello from the test", cut.Markup);
    }

    [Fact]
    public async Task ATimeProviderRegisteredInTheConstructorIsTheClockTheKitUses()
    {
        var time = new FakeTimeProvider(Start);
        await using var context = new QuasarUiTestContext(services => services.AddSingleton<TimeProvider>(time));

        var toastId = context.Toasts.Add("Saved");
        Assert.Equal(Start, Assert.Single(context.Toasts.Snapshot).CreatedAt);
        Assert.Equal(Start.ToUnixTimeMilliseconds(), IdMilliseconds(toastId));

        // The controls read the same clock: an immediate text field commits after its pause on the fake clock, not the real one.
        var values = new List<string>();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, values.Add)));
        await cut.Find("input").InputAsync("abc");
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Empty(values);

        time.Advance(TimeSpan.FromMilliseconds(300));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(["abc"], values);
    }

    [Fact]
    public async Task TheContextKeepsItsOwnToastAndDialogServicesWhateverTheTestRegistered()
    {
        await using var context = new QuasarUiTestContext(services => services
            .AddSingleton<IQuasarToastService>(new QuasarRecordingToastService())
            .AddSingleton<IQuasarDialogService>(new QuasarRecordingDialogService()));

        Assert.Same(context.Toasts, context.Services.GetRequiredService<IQuasarToastService>());
        Assert.Same(context.Dialogs, context.Services.GetRequiredService<IQuasarDialogService>());
    }

    [Fact]
    public async Task TheParameterlessConstructorStillSetsTheContextUp()
    {
        await using var context = new QuasarUiTestContext();

        Assert.Same(context.Toasts, context.Services.GetRequiredService<IQuasarToastService>());
        using var cut = context.Render<QuasarTextField>();
        Assert.NotNull(cut.Find("input"));
    }

    [Fact]
    public async Task ANullServicesCallbackThrows()
    {
        var thrown = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            await using var context = new QuasarUiTestContext(null!);
        });
        Assert.Equal("configureServices", thrown.ParamName);
    }

    private static long IdMilliseconds(Guid id)
    {
        var bytes = id.ToByteArray(bigEndian: true);
        return ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24) | ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5];
    }

    private sealed record Greeter(string Text);

    private sealed class GreeterView : ComponentBase
    {
        [Inject] private Greeter Greeter { get; set; } = default!;

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, Greeter.Text);
    }
}
